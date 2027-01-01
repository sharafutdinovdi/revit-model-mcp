from __future__ import annotations

import asyncio
import contextvars
import functools
import inspect
import json
import logging
import os
import re
import sys
import time
import uuid
from contextlib import contextmanager
from dataclasses import dataclass, replace
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Protocol, get_type_hints

from mcp.server.mcpserver import Context

from revit_model_mcp import CHANNEL
from revit_model_mcp.errors import (
    OUTCOME_UNKNOWN,
    POLICY_BLOCKED,
    READ_ONLY,
    READ_ONLY_MESSAGE,
    refusal,
    with_error_code,
)
from revit_model_mcp.universal_jobs import aggregate_payload, query_payload

LOGGER = logging.getLogger(__name__)
DEFAULT_HOST = "local"
DEFAULT_TIMEOUT_SECONDS = 120
DEFAULT_PICKUP_TIMEOUT_SECONDS = 300
STATUS_CHECK_SECONDS = 2
JOB_RECORD_SECONDS = 86400
IMAGE_COMMANDS = frozenset({"export-view", "capture-elements"})
ACTIVATION_TASK = os.environ.get("REVIT_MCP_ACTIVATE_TASK", "")
CHANNEL_DIRECTORY = "RevitModelMcp"
CLIENT_ID = uuid.uuid4().hex
_client_name: contextvars.ContextVar[str] = contextvars.ContextVar(
    "revit_client_name", default="unknown"
)
_client_id: contextvars.ContextVar[str] = contextvars.ContextVar(
    "revit_client_id", default=CLIENT_ID
)


_LONE_SURROGATE_HINT = re.compile(r"\\u[dD][89a-fA-F]")
# Every escape is consumed as a whole, so an escaped backslash before "ud800" stays text.
_ESCAPES = re.compile(
    r"\\(?:u[dD][89abAB][0-9a-fA-F]{2}\\u[dD][c-fC-F][0-9a-fA-F]{2}"
    r"|(?P<lone>u[dD][89a-fA-F][0-9a-fA-F]{2})|.)",
    re.DOTALL,
)


def load_answer(content: str | bytes) -> Any:
    """Decode JSON written by the add-in. Half of a UTF-16 pair becomes U+FFFD.

    Revit text can contain such a half, and the MCP connection cannot send it as UTF-8.
    """
    if isinstance(content, bytes):
        content = content.decode("utf-8-sig")
    if _LONE_SURROGATE_HINT.search(content):
        content = _ESCAPES.sub(
            lambda escape: "\\ufffd" if escape["lone"] else escape[0],
            content,
        )
    return json.loads(content)


def current_client_id() -> str:
    return _client_id.get()


def _dialog_wait_message(dialog: dict[str, Any]) -> str:
    detail = (
        " / ".join(
            value
            for key in ("dialogId", "message")
            if isinstance(value := dialog.get(key), str) and value
        )
        or "unknown"
    )
    return f"waiting for dialog {detail}"


def _request_journal_directory() -> Path:
    if sys.platform == "win32":
        root = Path(os.environ.get("LOCALAPPDATA", Path.home() / "AppData" / "Local"))
    elif sys.platform == "darwin":
        root = Path.home() / "Library" / "Caches"
    else:
        root = Path(os.environ.get("XDG_CACHE_HOME", Path.home() / ".cache"))
    return root / "revit-model-mcp" / "requests"


def _persist_request_id(job: Job, instance: dict[str, Any]) -> Path:
    directory = _request_journal_directory()
    directory.mkdir(parents=True, exist_ok=True, mode=0o700)
    cutoff = time.time() - 24 * 60 * 60
    records = []
    for record in directory.glob("*.json"):
        try:
            records.append((record.stat().st_mtime, record))
        except FileNotFoundError:
            continue
    for index, (modified, record) in enumerate(sorted(records, reverse=True)):
        if index >= 99 or modified < cutoff:
            record.unlink(missing_ok=True)
    path = directory / f"{uuid.UUID(job.payload['jobId']).hex}.json"
    descriptor = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(descriptor, "w", encoding="utf-8") as stream:
        json.dump(
            {
                "jobId": job.payload["jobId"],
                "command": job.command,
                "targetDocument": job.payload.get("targetDocument"),
                "processId": instance.get("processId"),
                "submittedUtc": datetime.now(timezone.utc).isoformat(),
            },
            stream,
        )
        stream.flush()
        os.fsync(stream.fileno())
    return path


class ProgressReporter:
    """Monotonic request progress with one sender and one latest-value slot.

    Notification callbacks never run on the result delivery path.
    """

    def __init__(self, ctx: Context | None = None):
        self.ctx = ctx
        self._lock = asyncio.Lock()
        self.finished = False
        self.progress = 0.0
        self.last_sent = float("-inf")
        self.total: float | None = None
        self.state: str | None = None
        self.started: float | None = None
        self.last_tick = 0.0
        self.partial: str | None = None
        self._pending: tuple[float, float | None, str] | None = None
        self._sender: asyncio.Task[None] | None = None

    async def update(self, progress: float, total: float | None, message: str):
        async with self._lock:
            if self.ctx is None or self.finished:
                return
            final = message in {"Done", "Still running, poll revit_jobs"}
            self.progress = max(self.progress, progress)
            if total is not None or self.total is not None:
                self.total = max(self.total or 0, total or 0, self.progress)
            if final:
                self.progress = self.total = max(self.progress, self.total or 1)
            self.finished = final
            self._pending = (self.progress, self.total, message)
            if self._sender is None or self._sender.done():
                self._sender = asyncio.create_task(self._send())

    async def _send(self):
        from revit_model_mcp.actions import redact_model_paths

        while self._pending is not None:
            delay = 0.5 - (asyncio.get_running_loop().time() - self.last_sent)
            if not self.finished and delay > 0:
                await asyncio.sleep(delay)
            progress, total, message = self._pending
            self._pending = None
            self.last_sent = asyncio.get_running_loop().time()
            try:
                await self.ctx.report_progress(
                    progress, total, redact_model_paths({"message": message})["message"]
                )
            except asyncio.CancelledError:
                return
            except Exception:
                LOGGER.debug("Could not send MCP progress notification.")

    async def observe(self, response: dict[str, Any]):
        if self.ctx is None or self.finished:
            return
        data = response.get("data")
        data = data if isinstance(data, dict) else {}
        state = response.get("state", data.get("state"))
        dialog = response.get("dialog", data.get("dialog"))
        if state == "waiting_dialog" and isinstance(dialog, dict):
            state = _dialog_wait_message(dialog)
        if state and state != self.state:
            messages = {
                "queued": f"Queued in Revit (position {response.get('position', data.get('position', 1))})",
                "waiting_revit": "Waiting for the Revit API context",
                "running": "Running in Revit",
            }
            if isinstance(state, str) and state.startswith("waiting for dialog "):
                messages[state] = state
            if state in messages:
                await self.update(0, None, messages[state])
                self.state = state
                if state != "running":
                    self.started = None
                if state == "running":
                    self.started = asyncio.get_running_loop().time()
                    self.last_tick = self.started
        progress = response.get("progress") or data.get("progress") or data
        if not isinstance(progress, dict):
            return
        fingerprint = json.dumps(progress, sort_keys=True)
        if fingerprint == self.partial:
            return
        if "currentIndex" in progress and "total" in progress:
            if self.started is None:
                self.started = self.last_tick = asyncio.get_running_loop().time()
            from revit_model_mcp.actions import redact_model_paths

            progress = redact_model_paths(progress)
            await self.update(
                progress["currentIndex"],
                progress["total"],
                f"Model {progress['currentIndex']} of {progress['total']}: {progress.get('currentPath', '')}",
            )
        elif isinstance(progress.get("steps"), dict):
            steps = progress["steps"]
            if "completed" in steps and "total" in steps:
                if self.started is None:
                    self.started = self.last_tick = asyncio.get_running_loop().time()
                await self.update(
                    steps["completed"],
                    steps["total"],
                    f"Step {steps['completed']} of {steps['total']}",
                )
        self.partial = fingerprint

    async def tick(self):
        async with self._lock:
            if self.ctx is None or self.finished:
                return
            now = asyncio.get_running_loop().time()
            if self.started is None or now - self.last_tick < 2:
                return
            self.last_tick = now
            progress = self.progress if self.total is not None else self.progress + 1
            total = self.total
        await self.update(progress, total, f"Running in Revit, {int(now - self.started)} s")

    async def wait(self, awaitable):
        if self.ctx is None:
            return await awaitable
        task = asyncio.ensure_future(awaitable)
        try:
            while not task.done():
                await asyncio.wait({task}, timeout=2)
                await self.tick()
            return await task
        finally:
            if not task.done():
                task.cancel()
                await asyncio.gather(task, return_exceptions=True)


_progress_reporter: contextvars.ContextVar[ProgressReporter | None] = contextvars.ContextVar(
    "revit_progress_reporter", default=None
)


def current_progress_reporter() -> ProgressReporter:
    return _progress_reporter.get() or ProgressReporter()


@contextmanager
def revit_client_identity(session):
    params = getattr(session, "client_params", None)
    name = getattr(getattr(params, "client_info", None), "name", None)
    token = _client_name.set(name or "unknown")
    # mcp builds a new ServerSession per request, and since protocol 2026-07-28 a new Connection too.
    # The outbound channel is the object that lives for the whole client connection.
    holder = getattr(session, "_connection", session)
    holder = getattr(holder, "outbound", holder)
    identifier = getattr(holder, "_rmm_client_id", None)
    if holder is not None and not isinstance(identifier, str):
        identifier = uuid.uuid4().hex
        holder._rmm_client_id = identifier
    scope = _client_id.set(identifier if isinstance(identifier, str) else CLIENT_ID)
    try:
        yield
    finally:
        _client_name.reset(token)
        _client_id.reset(scope)


def with_client_identity(function):
    signature = inspect.signature(function)
    hints = get_type_hints(function, include_extras=True)

    @functools.wraps(function)
    async def wrapped(*args, ctx: Context | None = None, **kwargs):
        try:
            session = ctx.session if ctx is not None else None
        except ValueError:
            session = None
        progress_token = _progress_reporter.set(ProgressReporter(ctx))
        try:
            with revit_client_identity(session):
                return await function(*args, **kwargs)
        finally:
            _progress_reporter.reset(progress_token)

    wrapped.__signature__ = signature.replace(
        parameters=[
            *(
                parameter.replace(annotation=hints.get(parameter.name, parameter.annotation))
                for parameter in signature.parameters.values()
            ),
            inspect.Parameter(
                "ctx", inspect.Parameter.KEYWORD_ONLY, default=None, annotation=Context
            ),
        ],
        return_annotation=hints.get("return", signature.return_annotation),
    )
    wrapped.__annotations__ = {**hints, "ctx": Context}
    return wrapped


PACK_COMMANDS = frozenset(
    {
        "pack-review",
        "pack-apply",
        "pack-describe",
        "pack-export",
        "pack-stage",
        "pack-fetch",
        "pack-run-prepare",
        "pack-run-queue",
    }
)

ACTION_COMMANDS = frozenset(
    {
        "undo-last",
        "batch-supervisor-start",
        "select",
        "show",
        "isolate",
        "override-graphics",
        "move",
        "rotate",
        "copy",
        "mirror",
        "change-type",
        "update-parameters",
        "place-family",
        "load-family",
        "place-families",
        "create-wall",
        "create-mep-run",
        "link-cad",
        "walls-from-cad",
        "create-view",
        "duplicate-view",
        "apply-view-template",
        "create-sheet",
        "place-views-on-sheet",
        "tag-elements",
        "create-schedule",
        "set-parameter",
        "delete",
        "batch",
        "process-models",
        "export-nwc",
        "export",
        "edit-families",
        "align-link-datums",
        "open-document",
        "activate-document",
        "activate-view",
        "close-views",
        "new-document",
        "close-document",
        "save-document",
        "sync-document",
        "set-view-visibility",
        "remove-links",
        "execute-code",
        "save-tool",
        "delete-tool",
        "run-tool",
        "pack-apply",
        "pack-export",
        "pack-run-queue",
    }
)


LONG_ACTION_COMMANDS = frozenset(
    {
        "process-models",
        "export",
        "export-nwc",
        "edit-families",
        "pack-review",
        "pack-apply",
        "pack-describe",
        "pack-export",
        "pack-run-prepare",
        "pack-run-queue",
    }
)


def configured_pickup_timeout_seconds() -> int:
    try:
        value = int(
            os.environ.get("REVIT_MCP_PICKUP_TIMEOUT_SECONDS", str(DEFAULT_PICKUP_TIMEOUT_SECONDS))
        )
    except ValueError as error:
        raise RevitChannelError(
            "REVIT_MCP_PICKUP_TIMEOUT_SECONDS must be a positive integer."
        ) from error
    if value <= 0:
        raise RevitChannelError("REVIT_MCP_PICKUP_TIMEOUT_SECONDS must be a positive integer.")
    return value


def tool_budget_seconds() -> float:
    try:
        value = float(os.environ.get("REVIT_MCP_TOOL_BUDGET_S", "40"))
    except ValueError as error:
        raise RevitChannelError("REVIT_MCP_TOOL_BUDGET_S must be between 10 and 200.") from error
    if not 10 <= value <= 200:
        raise RevitChannelError("REVIT_MCP_TOOL_BUDGET_S must be between 10 and 200.")
    return value


def running_job(
    job_id: str,
    response: dict[str, Any] | None = None,
    process_id: int | None = None,
    identity: dict[str, Any] | None = None,
    target_document: str | None = None,
    command: str | None = None,
) -> dict[str, Any]:
    data = (response or {}).get("data")
    progress = (
        {key: data[key] for key in ("currentIndex", "total", "currentPath") if key in data}
        if isinstance(data, dict)
        else None
    )
    if isinstance(data, dict):
        nested_progress = data.get("progress")
        if isinstance(nested_progress, dict) and isinstance(nested_progress.get("steps"), dict):
            progress = nested_progress
        elif isinstance(data.get("steps"), dict):
            progress = {"steps": data["steps"]}
    models = (
        [{"status": model["status"]} for model in data.get("models", []) if "status" in model]
        if isinstance(data, dict)
        else []
    )
    if progress is not None and models:
        progress["models"] = models
    waiting = {}
    source = response or {}
    if isinstance(data, dict) and data.get("state") == "waiting_dialog":
        source = data
    if source.get("state") == "waiting_dialog":
        waiting = {"state": "waiting_dialog", "dialog": source.get("dialog")}
    elif (
        source.get("state") or (data.get("state") if isinstance(data, dict) else data)
    ) == "waiting_approval":
        waiting = {"state": "waiting_approval"}
    dialog = waiting.get("dialog")
    waiting_message = (
        _dialog_wait_message(dialog) + ". "
        if isinstance(dialog, dict)
        else "Revit is waiting for native approval. "
        if waiting.get("state") == "waiting_approval"
        else ""
    )
    identity = identity or {}
    documents = [entry for entry in identity.get("documents", []) if isinstance(entry, dict)]
    active_document = next((entry for entry in documents if entry.get("isActive")), None)
    targets = (
        [
            item["documents"][0]
            for item in matching_instances(
                [{"documents": [entry]} for entry in documents], target_document
            )
        ]
        if target_document
        else ([active_document] if active_document else [])
    )
    if command in {"process-models", "open-document", "new-document"}:
        targets = []
    target = targets[0] if len(targets) == 1 else {}
    responder = {
        "processId": process_id,
        "revitVersion": identity.get("revitVersion"),
        "instanceId": identity.get("instanceId"),
        "documentId": target.get("documentId"),
        "documentName": target.get("title", ""),
        "documentPath": target.get("path", ""),
        "activeDocument": active_document,
    }
    reported = (response or {}).get("responder")
    if isinstance(reported, dict):
        if reported.get("processId") and reported.get("instanceId"):
            responder.update(reported)
        else:
            responder.update({key: value for key, value in reported.items() if value})
    is_action = command is None or Job(command, {}).is_action
    return {
        **waiting,
        "status": "running",
        "jobId": job_id,
        "progress": progress,
        "partial": models,
        **({"processId": process_id} if process_id is not None else {}),
        "revitVersion": identity.get("revitVersion"),
        "responder": responder,
        "message": waiting_message
        + ("The action may already have changed the model. " if is_action else "")
        + f"Poll revit_jobs with job_id='{job_id}'"
        + (f", process_id={process_id}" if process_id is not None else "")
        + " until it finishes; inspect the final result before retrying."
        + (
            " The final result can be a confirmation request (confirmToken); "
            "handle it like one returned by a direct call."
            if is_action or command in PACK_COMMANDS
            else ""
        ),
    }


def still_running_message(result: dict[str, Any]) -> str | None:
    """Why a caller that needs a finished response cannot use this one, or None when it can."""
    if result.get("status") != "running" or not result.get("jobId"):
        return None
    process_id = result.get("processId")
    return (
        f"The request is still running in Revit as jobId={result['jobId']}, so there is no data yet. "
        f"Check it with revit_jobs(job_id='{result['jobId']}'"
        + (f", process_id={process_id}" if process_id is not None else "")
        + "), then repeat this call."
    )


def validate_job_identity(response: dict[str, Any], identity: dict[str, Any]) -> None:
    responder = response.get("responder")
    if not isinstance(responder, dict):
        return
    for key in ("processId", "instanceId"):
        if identity.get(key) and responder.get(key) and identity[key] != responder[key]:
            raise RevitChannelError(
                "The job response belongs to a different Revit process generation."
            )


class RevitChannelError(RuntimeError):
    """User-facing Revit read channel error."""


class ImageUnavailableError(RevitChannelError):
    """The job finished, but this server can no longer get its image."""


class ReadOnlyRefusedError(RevitChannelError):
    """The transport refused a request because the workstation is read-only."""


class PolicyRefusedError(ReadOnlyRefusedError):
    """The add-in refused a request because of the machine policy; the text is the add-in's own."""


def refused_response(command: str, error: ReadOnlyRefusedError) -> dict[str, Any]:
    """The refusal for a transport refusal: organization policy text, else the user read-only gate."""
    if isinstance(error, PolicyRefusedError):
        return refusal(command, POLICY_BLOCKED, str(error))
    return refusal(
        command,
        READ_ONLY,
        str(error)
        if str(error).startswith("Read-only is on for this Windows user")
        else READ_ONLY_MESSAGE,
    )


class SubmissionRefusedError(RevitChannelError):
    before_send = True


class ResultExpiredError(RevitChannelError):
    pass


class TransportUnavailableError(RevitChannelError):
    before_send = False
    transport = "transport"

    def __str__(self) -> str:
        return (
            f"Revit is not reachable over {self.transport}: {super().__str__().rstrip('.')}. "
            "Check the workstation or tunnel connection."
        )


class SshUnavailableError(TransportUnavailableError):
    transport = "SSH"


class RevitNotRunningError(RevitChannelError):
    pass


class ActivationError(RevitChannelError):
    pass


class JobPickupTimeoutError(RevitChannelError):
    pass


class ResponseTimeoutError(RevitChannelError):
    pass


class PluginResponseError(RevitChannelError):
    pass


class ResponseParseError(RevitChannelError):
    pass


@dataclass(frozen=True)
class Job:
    command: str
    payload: dict[str, Any]
    output_path: str | None = None
    unmatched_active_selector: bool = False
    expected_instance: tuple[object, object] | None = None

    @property
    def is_action(self) -> bool:
        return (
            self.command in ACTION_COMMANDS
            or self.command == "set-read-only"
            or (self.command == "jobs" and bool(self.payload.get("requestCancellation")))
        )

    @classmethod
    def ping(cls) -> Job:
        return cls("ping", {"command": "ping"})

    @classmethod
    def jobs(cls) -> Job:
        return cls("jobs", {"command": "jobs"})

    @classmethod
    def document_info(cls) -> Job:
        return cls("document-info", {"command": "document-info"})

    @classmethod
    def list_views(cls, view_type: str | None = None, name_contains: str | None = None) -> Job:
        payload: dict[str, Any] = {"command": "list-views"}
        if normalized := _optional_text(view_type):
            payload["viewType"] = normalized
        if normalized := _optional_text(name_contains):
            payload["nameContains"] = normalized
        return cls("list-views", payload)

    @classmethod
    def view_summary(cls, view: str) -> Job:
        return cls(
            "view-summary",
            {"command": "view-summary", "view": _required_text(view, "view")},
        )

    @classmethod
    def view_info(cls, view: str) -> Job:
        return cls("view-info", {"command": "view-info", "view": _required_text(view, "view")})

    @classmethod
    def schedule_data(cls, schedule: str, max_rows: int = 500, offset: int = 0) -> Job:
        if max_rows < 1 or max_rows > 5000 or offset < 0:
            raise RevitChannelError("max_rows must be 1 to 5000 and offset must be non-negative.")
        return cls(
            "schedule-data",
            {
                "command": "schedule-data",
                "view": _required_text(schedule, "schedule"),
                "limit": max_rows,
                "offset": offset,
            },
        )

    @classmethod
    def export_view(cls, view: str, pixel_size: int = 1600, output_path: str | None = None) -> Job:
        if pixel_size < 32 or pixel_size > 4000:
            raise RevitChannelError(
                "pixel_size must be between 32 and 4000 (Revit rejects smaller images)."
            )
        payload = {
            "command": "export-view",
            "view": _required_text(view, "view"),
            "pixelSize": pixel_size,
            "zoomToFit": True,
        }
        return cls("export-view", payload, output_path)

    @classmethod
    def view_elements(
        cls,
        view: str,
        categories: list[str] | None = None,
        offset: int = 0,
        limit: int = 100,
    ) -> Job:
        if offset < 0:
            raise RevitChannelError("offset must not be negative.")
        if limit <= 0:
            raise RevitChannelError("limit must be greater than zero.")
        payload: dict[str, Any] = {
            "command": "view-elements",
            "view": _required_text(view, "view"),
            "offset": offset,
            "limit": limit,
        }
        normalized_categories = _unique_texts(categories or [])
        if normalized_categories:
            payload["categories"] = normalized_categories
        return cls("view-elements", payload)

    @classmethod
    def element_details(
        cls,
        element_id: int | None = None,
        link: str | int | None = None,
        unique_id: str | None = None,
    ) -> Job:
        if element_id is not None and (isinstance(element_id, bool) or element_id <= 0):
            raise RevitChannelError("element-details requires a positive element id.")
        if (element_id is not None) == (unique_id is not None):
            raise RevitChannelError("Supply exactly one element_id or unique_id.")
        payload: dict[str, Any] = {"command": "element-details"}
        if element_id is not None:
            payload["id"] = element_id
        if unique_id is not None:
            payload["uniqueId"] = _required_text(unique_id, "unique_id")
        if link is not None:
            payload["link"] = _required_text(str(link), "link")
        return cls("element-details", payload)

    @classmethod
    def view_warnings(cls, view: str) -> Job:
        return cls(
            "view-warnings",
            {"command": "view-warnings", "view": _required_text(view, "view")},
        )

    @classmethod
    def query_elements(
        cls,
        categories: list[str] | None = None,
        family: str | None = None,
        type_name: str | None = None,
        level: str | None = None,
        view: str | None = None,
        workset: str | None = None,
        phase: str | None = None,
        area_scheme: str | None = None,
        parameter_filters: list[dict[str, Any]] | None = None,
        fields: list[str] | None = None,
        offset: int = 0,
        limit: int = 100,
        sort_field: str = "id",
        sort_direction: str = "asc",
        include_geometry: bool = False,
        link: str | int | None = None,
        unique_id: str | None = None,
    ) -> Job:
        if link is not None and _optional_text(view) is not None:
            raise RevitChannelError(
                "view cannot be combined with link; host-view visibility in linked documents is not supported."
            )
        try:
            payload = query_payload(
                categories,
                family,
                type_name,
                level,
                view,
                workset,
                phase,
                area_scheme,
                parameter_filters,
                fields,
                offset,
                limit,
                sort_field,
                sort_direction,
                _optional_text,
                _unique_texts,
            )
        except ValueError as error:
            raise RevitChannelError(str(error)) from error
        if include_geometry:
            payload["includeGeometry"] = True
        if link is not None:
            payload["link"] = _required_text(str(link), "link")
        if unique_id is not None:
            payload["uniqueId"] = _required_text(unique_id, "unique_id")
        return cls("query-elements", payload)

    @classmethod
    def aggregate_elements(
        cls,
        group_by: list[str],
        numeric_field: str | None = None,
        categories: list[str] | None = None,
        family: str | None = None,
        type_name: str | None = None,
        level: str | None = None,
        view: str | None = None,
        workset: str | None = None,
        phase: str | None = None,
        area_scheme: str | None = None,
        parameter_filters: list[dict[str, Any]] | None = None,
    ) -> Job:
        try:
            payload = aggregate_payload(
                categories,
                family,
                type_name,
                level,
                view,
                workset,
                phase,
                area_scheme,
                parameter_filters,
                group_by,
                numeric_field,
                _optional_text,
                _unique_texts,
            )
        except ValueError as error:
            raise RevitChannelError(str(error)) from error
        return cls("aggregate-elements", payload)

    @classmethod
    def list_catalog(
        cls, section: str, name_contains: str | None = None, limit: int = 200, offset: int = 0
    ) -> Job:
        if offset < 0 or not 1 <= limit <= 2000:
            raise RevitChannelError(
                "offset must be nonnegative and limit must be between 1 and 2000."
            )
        if section.strip().lower() == "ownership" and _optional_text(name_contains):
            raise RevitChannelError("name_contains is not supported for ownership.")
        return cls(
            "list-catalog",
            {
                "command": "list-catalog",
                "section": _required_text(section, "section"),
                "nameContains": _optional_text(name_contains),
                "limit": limit,
                **({"offset": offset} if offset else {}),
            },
        )

    @classmethod
    def list_warnings(cls, warning_text: str | None = None, include_elements: bool = False) -> Job:
        payload: dict[str, Any] = {"command": "list-warnings", "includeElements": include_elements}
        if normalized := _optional_text(warning_text):
            payload["warningText"] = normalized
        return cls("list-warnings", payload)

    @classmethod
    def list_relations(
        cls, relation: str, source_id: int | None = None, source_name: str | None = None
    ) -> Job:
        payload: dict[str, Any] = {
            "command": "list-relations",
            "relation": _required_text(relation, "relation"),
        }
        if source_id is not None:
            if source_id <= 0:
                raise RevitChannelError("source_id must be positive.")
            payload["sourceId"] = source_id
        if normalized := _optional_text(source_name):
            payload["sourceName"] = normalized
        return cls("list-relations", payload)

    def to_json(self) -> str:
        return json.dumps(self.payload, ensure_ascii=False, separators=(",", ":"))

    def for_document(self, document: str | None) -> Job:
        normalized = _optional_text(document)
        if normalized is None:
            return self
        payload = dict(self.payload)
        payload["targetDocument"] = normalized
        return replace(self, payload=payload)

    def for_process(self, process_id: int | None) -> Job:
        if process_id is None:
            return self
        if type(process_id) is not int or process_id <= 0:
            raise RevitChannelError("process_id must be a strict positive integer.")
        return replace(self, payload={**self.payload, "targetProcessId": process_id})


@dataclass(frozen=True)
class JobPickupStatus:
    taken: bool
    activation_attempts: int
    trigger_present: bool
    elapsed_seconds: float


def _optional_text(value: str | None) -> str | None:
    normalized = value.strip() if value else ""
    return normalized or None


def _required_text(value: str, field: str) -> str:
    normalized = _optional_text(value)
    if normalized is None:
        raise RevitChannelError(f"Field {field} must not be empty.")
    return normalized


def _unique_texts(values: list[str]) -> list[str]:
    result: list[str] = []
    seen: set[str] = set()
    for value in values:
        normalized = _optional_text(value)
        key = normalized.casefold() if normalized else ""
        if normalized and key not in seen:
            seen.add(key)
            result.append(normalized)
    return result


def _ignore_case(text: str) -> str:
    """Folds case like OrdinalIgnoreCase in the add-in: one character at a time, so "ß" stays different from "ss"."""
    return "".join(upper if len(upper := char.upper()) == 1 else char for char in text)


def _document_match(instance: dict[str, Any], document: str) -> int:
    """2 for an exact document ID, path, title or file name, 1 for a part of a name, 0 for none."""
    needle = _ignore_case(document.strip())
    filename = str(instance.get("documentPath", "")).replace("\\", "/").rsplit("/", 1)[-1]
    candidates = [
        instance.get("documentTitle", instance.get("documentName", "")),
        filename,
    ]
    documents = instance.get("documents")
    if "/" in needle or "\\" in needle:
        paths = [instance.get("documentPath", "")]
        if isinstance(documents, list):
            paths.extend(entry.get("path", "") for entry in documents if isinstance(entry, dict))
        return 2 * any(
            needle.replace("\\", "/") == _ignore_case(str(path)).replace("\\", "/")
            for path in paths
        )
    if isinstance(documents, list):
        for entry in documents:
            if not isinstance(entry, dict):
                continue
            entry_path = str(entry.get("path", "")).replace("\\", "/").rsplit("/", 1)[-1]
            if needle.startswith("DOC:"):
                if needle == _ignore_case(str(entry.get("documentId", ""))):
                    return 2
                continue
            candidates.extend([entry.get("title", ""), entry_path])
    if needle.startswith("DOC:"):
        return 0
    names = [_ignore_case(str(value)) for value in candidates if value]
    if any(name.removesuffix(".RVT") == needle.removesuffix(".RVT") for name in names):
        return 2
    return int(any(needle in name for name in names))


def matches_document(instance: dict[str, Any], document: str) -> bool:
    return _document_match(instance, document) > 0


def matching_instances(instances: list[dict[str, Any]], document: str) -> list[dict[str, Any]]:
    """The instances with an exact match, or the partial matches when nothing matches exactly."""
    ranked = [(_document_match(instance, document), instance) for instance in instances]
    best = max((rank for rank, _ in ranked), default=0)
    return [instance for rank, instance in ranked if rank == best] if best else []


def is_active_document_selector(document: str | None) -> bool:
    return document is not None and document.strip().casefold() == "active"


def resolve_document_selector(instances: list[dict[str, Any]], document: str | None) -> str | None:
    if document is None or not is_active_document_selector(document):
        return document
    return document if any(matches_document(instance, document) for instance in instances) else None


def _describe_instance(instance: dict[str, Any]) -> str:
    documents = instance.get("documents")
    if isinstance(documents, list) and documents:
        names = ", ".join(
            str(doc.get("title") or "?")
            + (" [family]" if doc.get("isFamilyDocument") else "")
            + (" [active]" if doc.get("isActive") else "")
            for doc in documents
            if isinstance(doc, dict)
        )
    else:
        names = str(instance.get("documentTitle") or instance.get("documentName") or "no document")
    return f"pid {instance.get('processId')} ({names or 'no document'})"


def resolve_instance(
    instances: list[dict[str, Any]], document: str | None, *, action: bool = False
) -> dict[str, Any]:
    """Resolve reads by document text, but require exact targets for multi-process actions."""
    if len(instances) == 1:
        return instances[0]
    if len(instances) > 1 and action and not (document or "").strip().casefold().startswith("doc:"):
        raise RevitChannelError(
            "Several Revit instances are running. An action requires an exact document ID "
            "(doc:... from revit_documents) in document, or process_id, whichever this tool has. "
            "A title or file name is not enough. Running instances: "
            + "; ".join(_describe_instance(item) for item in instances)
        )
    if not document:
        if not instances:
            raise RevitChannelError(
                "No running Revit instance with the add-in was found. "
                "Start Revit with the add-in installed and see revit_list_instances."
            )
        details = "; ".join(_describe_instance(item) for item in instances)
        raise RevitChannelError(
            "Several Revit instances are running. Pass document (unique title or file name) "
            "or process_id, whichever this tool has; see revit_list_instances. "
            f"Running instances: {details}."
        )
    matches = matching_instances(instances, document)
    if not matches:
        raise RevitChannelError(
            f"No running Revit process has document '{document}' open. "
            "Use revit_list_instances. Open documents: "
            + "; ".join(_describe_instance(item) for item in instances)
        )
    if len(matches) != 1:
        raise RevitChannelError(
            "The document reference is ambiguous across Revit instances. Use the document ID "
            "from revit_documents, or process_id if this tool has it. "
            "Matching documents: " + "; ".join(_describe_instance(item) for item in matches)
        )
    return matches[0]


def select_instance(instances: list[dict[str, Any]], job: Job) -> tuple[dict[str, Any], Job]:
    requested_document = job.payload.get("targetDocument")
    document = resolve_document_selector(instances, requested_document)
    process_id = job.payload.get("targetProcessId")
    if process_id is not None:
        if type(process_id) is not int or process_id <= 0:
            raise RevitChannelError("process_id must be a strict positive integer.")
        matches = [item for item in instances if item.get("processId") == process_id]
        if len(matches) != 1:
            raise RevitChannelError("The explicitly selected Revit process is absent or ambiguous.")
        selected = matches[0]
    else:
        selected = resolve_instance(instances, document, action=job.is_action)
    if job.expected_instance is not None and job.expected_instance != (
        selected.get("instanceId"),
        selected.get("startedUtc"),
    ):
        raise RevitChannelError("The reviewed Revit process generation changed.")
    if (
        document
        and (process_id is not None or isinstance(selected.get("documents"), list))
        and not matches_document(selected, document)
    ):
        matches = matching_instances(instances, document)
        raise RevitChannelError(
            f"Document '{document}' is not open in Revit process {selected.get('processId')}. "
            f"Open documents in that process: {_describe_instance(selected)}. "
            "Matching documents: "
            + ("; ".join(_describe_instance(item) for item in matches) or "none")
            + ". Use revit_list_instances to choose a document or process."
        )
    payload = {**job.payload, "targetProcessId": selected["processId"]}
    if document is None:
        payload.pop("targetDocument", None)
    return selected, replace(
        job,
        payload=payload,
        unmatched_active_selector=job.unmatched_active_selector
        or (document is None and is_active_document_selector(requested_document)),
    )


def _clarify_required_document(job: Job, result: dict[str, Any]) -> None:
    if (
        not job.unmatched_active_selector
        or result.get("success") is not False
        or result.get("error") != "document is required."
    ):
        return
    message = (
        'This tool requires an exact document. "active" is accepted only when document may be '
        "omitted. Call revit_documents and pass the document ID."
    )
    if result.get("message") == result["error"]:
        result["message"] = message
    result["error"] = message


class RemoteHost(Protocol):
    async def fetch_job(self, job_id: str) -> dict[str, Any]: ...

    async def cancel_job(self, job_id: str) -> dict[str, Any]: ...

    async def select_job(self, job: Job) -> tuple[RemoteHost, Job]: ...

    async def prepare_job(self, name: str, content: str, command: str) -> set[str]: ...

    async def wait_until_trigger_is_gone(self, timeout_seconds: float) -> JobPickupStatus: ...

    async def wait_for_new_response(
        self,
        command: str,
        known_names: set[str],
        timeout_seconds: float,
        correlation_id: str | None = None,
    ) -> str | None: ...

    async def finish_job(
        self,
        response_name: str,
        cleanup_names: list[str],
        download_artifact: bool,
        output_path: str | None,
    ) -> tuple[str, str | None]: ...

    async def delete_files(self, names: list[str]) -> None: ...


if CHANNEL == "store":
    RELEASES_URL = "https://sharafutdinovdi.github.io/revit-model-mcp/install/"
    RELEASES_LABEL = "installation instructions"
else:
    from revit_model_mcp.updates import RELEASES_URL

    RELEASES_LABEL = "releases page"
ADDIN_VERSION = re.compile(
    r"(\d+(?:\.\d+)+)(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?"
    r"(?:\+[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?"
)


def check_addin_compatibility(command: str, instance: dict[str, Any]) -> None:
    from revit_model_mcp import package_version

    server_major = int(package_version().split(".")[0])
    reported = instance.get("addinVersion")
    version = reported if isinstance(reported, str) and reported else None
    parsed = ADDIN_VERSION.fullmatch(version) if version is not None else None
    if parsed is None or int(parsed.group(1).split(".")[0]) != server_major:
        installed = version or "no add-in version"
        addin_major = int(parsed.group(1).split(".")[0]) if parsed is not None else 0
        advice = (
            f"The add-in is newer: update this server to major version {addin_major} "
            "and restart the AI app."
            if addin_major > server_major
            else f"Install the matching add-in from the {RELEASES_LABEL}: {RELEASES_URL}."
        )
        raise RevitChannelError(
            f"This server needs a Model MCP add-in of major version {server_major}; "
            f"the Revit workstation has {installed}. {advice}"
        )
    commands = instance.get("commands")
    if not isinstance(commands, list) or command not in commands:
        raise RevitChannelError(
            f"The Model MCP add-in {version} does not support {command}. "
            f"Install the matching add-in from the {RELEASES_LABEL}: {RELEASES_URL}."
        )


class RevitChannel:
    def __init__(self, remote: RemoteHost) -> None:
        self.remote = remote
        self._lock = asyncio.Lock()
        self._selection_failure: Exception | None = None
        self._selection_generation = 0
        self._job_routes: dict[str, tuple[dict[str, Any], Job, float]] = {}
        self._job_images: dict[str, tuple[str, float]] = {}
        self._image_lock = asyncio.Lock()

    async def execute(
        self,
        job: Job,
        timeout_seconds: int = DEFAULT_TIMEOUT_SECONDS,
        pickup_timeout_seconds: int | None = None,
    ) -> dict[str, Any]:
        try:
            reporter = current_progress_reporter()
            result = await reporter.wait(
                self._execute(
                    job,
                    timeout_seconds,
                    pickup_timeout_seconds
                    if pickup_timeout_seconds is not None
                    else configured_pickup_timeout_seconds(),
                )
            )
            total = max(reporter.progress, reporter.total or 1)
            await reporter.update(
                total,
                total,
                "Still running, poll revit_jobs" if result.get("status") == "running" else "Done",
            )
            return result
        except ReadOnlyRefusedError as error:
            if job.command in ACTION_COMMANDS | PACK_COMMANDS or (
                job.command == "jobs" and job.payload.get("requestCancellation")
            ):
                return refused_response(job.command, error)
            raise

    async def _execute(
        self, job: Job, timeout_seconds: int, pickup_timeout_seconds: int
    ) -> dict[str, Any]:
        if job.command == "capture-elements":
            from revit_model_mcp.http_host import HttpHost

            if isinstance(self.remote, HttpHost):
                raise RevitChannelError("element snapshots need the local or SSH transport")
        if timeout_seconds <= 0:
            raise RevitChannelError("timeout_seconds must be greater than zero.")
        if pickup_timeout_seconds <= 0:
            raise RevitChannelError("pickup_timeout_seconds must be greater than zero.")

        if job.command == "jobs" and job.payload.get("fetchJobId"):
            job_id = job.payload["fetchJobId"]
            if not isinstance(job_id, str) or not re.fullmatch(r"[0-9a-fA-F]{32}", job_id):
                raise RevitChannelError("job_id must be a job id returned by a tool.")
            wait_seconds = job.payload.get("waitSeconds", 40)
            if not isinstance(wait_seconds, (int, float)) or not 0 <= wait_seconds <= 50:
                raise RevitChannelError("wait_seconds must be between 0 and 50.")
            route = self._job_routes.get(job_id)
            if route is not None:
                identity, original_job, _ = route
                requested_process = job.payload.get("targetProcessId")
                if requested_process not in (None, identity.get("processId")):
                    raise RevitChannelError("The job belongs to a different Revit process.")
                requested_document = job.payload.get("targetDocument")
                if (
                    requested_document
                    and not is_active_document_selector(requested_document)
                    and requested_document != original_job.payload.get("targetDocument")
                ):
                    raise RevitChannelError("The job belongs to a different target document.")
                job = job.for_process(identity.get("processId"))
            try:
                remote, job = await asyncio.wait_for(self.remote.select_job(job), timeout_seconds)
            except TimeoutError as error:
                raise RevitChannelError(
                    "Host discovery timed out; this request was not submitted."
                ) from error
            if route is not None:
                requested_document = job.payload.get("targetDocument")
                if is_active_document_selector(requested_document) and requested_document != (
                    original_job.payload.get("targetDocument")
                ):
                    raise RevitChannelError("The job belongs to a different target document.")
                current = getattr(remote, "instance_info", {})
                if any(
                    identity.get(key) != current.get(key)
                    for key in ("processId", "instanceId", "startedUtc")
                ):
                    raise RevitChannelError(
                        "The original Revit process generation is no longer available."
                    )
            if job.payload.get("requestCancellation"):
                from revit_model_mcp.ssh_host import RemoteCommandError

                try:
                    response = await remote.cancel_job(job_id)
                except ReadOnlyRefusedError as error:
                    response = refused_response(job.command, error)
                except RemoteCommandError as error:
                    # File-channel cancellation reports the gate through PowerShell stderr.
                    if READ_ONLY_MESSAGE in str(
                        error
                    ) or "Read-only is on for this Windows user" in str(error):
                        response = refused_response(job.command, ReadOnlyRefusedError(str(error)))
                    else:
                        raise
                for key in ("processId", "revitVersion"):
                    if key in getattr(remote, "instance_info", {}):
                        response.setdefault(key, remote.instance_info[key])
                return response
            deadline = asyncio.get_running_loop().time() + wait_seconds
            while True:
                response = await remote.fetch_job(job_id)
                validate_job_identity(response, getattr(remote, "instance_info", {}))
                if response.get("command") in PACK_COMMANDS:
                    client = response.get("client")
                    if not isinstance(client, dict) or client.get("id") != current_client_id():
                        raise RevitChannelError("The pack job is not available for this caller.")
                await current_progress_reporter().observe(response)
                if not _is_unfinished(response):
                    command = response.get("command", "")
                    result = _complete_image_result(
                        parse_response(json.dumps(response), command), command
                    )
                    if command in IMAGE_COMMANDS and result.get("success") is True:
                        await self._deliver_image(
                            remote, job_id, result, original_job.output_path if route else None
                        )
                    if route is not None:
                        _clarify_required_document(original_job, result)
                    if Job(response.get("command", ""), {}).is_action:
                        for key in ("processId", "revitVersion"):
                            if key in getattr(remote, "instance_info", {}):
                                result.setdefault(key, remote.instance_info[key])
                    return result
                remaining = deadline - asyncio.get_running_loop().time()
                if remaining <= 0:
                    return running_job(
                        job_id,
                        response,
                        job.payload.get("targetProcessId"),
                        getattr(remote, "instance_info", {}),
                        (original_job if route is not None else job).payload.get("targetDocument"),
                        original_job.command if route is not None else response.get("command"),
                    )
                await asyncio.sleep(min(0.25, remaining))

        loop = asyncio.get_running_loop()
        deadline = loop.time() + timeout_seconds
        generation = self._selection_generation
        try:
            await asyncio.wait_for(self._lock.acquire(), max(0, deadline - loop.time()))
        except TimeoutError as error:
            raise RevitChannelError(
                "Timed out waiting for the channel; not submitted, nothing ran in Revit, safe to retry."
            ) from error
        try:
            if generation != self._selection_generation:
                raise RevitChannelError(
                    f"Host discovery failed while this request was queued; nothing was submitted: "
                    f"{str(self._selection_failure) or 'Transport unavailable.'}"
                )
            try:
                remote, job = await asyncio.wait_for(
                    self.remote.select_job(job), max(0, deadline - loop.time())
                )
            except TransportUnavailableError as error:
                self._selection_failure = error
                self._selection_generation += 1
                raise
            except TimeoutError as error:
                raise RevitChannelError(
                    "Host discovery timed out; not submitted, nothing ran in Revit, safe to retry."
                ) from error
            if loop.time() >= deadline:
                raise RevitChannelError(
                    "Submission deadline expired; not submitted, nothing ran in Revit, safe to retry."
                )
            instance = getattr(remote, "instance_info", {})
            if not isinstance(instance, dict):
                instance = {}
            check_addin_compatibility(job.command, instance)
            channel = RevitChannel(remote)
            channel._job_routes = self._job_routes
            channel._job_images = self._job_images
            channel._image_lock = self._image_lock
            try:
                result = await channel._execute_serial(job, timeout_seconds, pickup_timeout_seconds)
            except ReadOnlyRefusedError as error:
                if not job.is_action and job.command not in PACK_COMMANDS:
                    raise
                result = refused_response(job.command, error)
            _clarify_required_document(job, result)
            if job.is_action:
                for key in ("processId", "revitVersion"):
                    if key in instance:
                        result.setdefault(key, instance[key])
            if job.command == "ping":
                result["addinVersion"] = instance["addinVersion"]
                if isinstance(state := instance.get("httpState"), str):
                    result["httpListener"] = {"state": state}
                    if "httpReason" in instance:
                        result["httpListener"]["reason"] = instance["httpReason"]
            return result
        finally:
            self._lock.release()

    def _remember_image(self, job_id: str, local_path: str) -> None:
        now = time.monotonic()
        for expired in [
            key for key, image in self._job_images.items() if now - image[1] >= JOB_RECORD_SECONDS
        ]:
            del self._job_images[expired]
        self._job_images[job_id] = (local_path, now)

    async def _deliver_image(
        self, remote: RemoteHost, job_id: str, result: dict[str, Any], output_path: str | None
    ) -> None:
        """Move the image of a fetched job to this computer once; a repeated call returns the same path."""
        from revit_model_mcp.artifact_download import preflight_artifact_target

        async with self._image_lock:
            try:
                if (saved := self._job_images.get(job_id)) is not None:
                    local_path: str | None = saved[0]
                    if not Path(saved[0]).is_file():
                        raise ImageUnavailableError(
                            f"The image was already saved to {local_path}, but that file is gone."
                        )
                else:
                    try:
                        # A failed move deletes the source image, so check the target first.
                        preflight_artifact_target(output_path)
                    except ValueError as error:
                        raise RevitChannelError(
                            f"{error} The image stays in Revit. Free that path, then call "
                            f"revit_jobs(job_id='{job_id}') again."
                        ) from error
                    _, local_path = await remote.finish_job(job_id, [], True, output_path)
                    if local_path is not None:
                        self._remember_image(job_id, local_path)
            except ImageUnavailableError as error:
                result["partial"] = True
                result["skipped"] = [
                    *(result.get("skipped") or []),
                    {"what": "image", "reason": str(error)},
                ]
                return
        if local_path is not None:
            result["data"]["localPath"] = local_path

    async def _execute_serial(
        self, job: Job, timeout_seconds: int, pickup_timeout_seconds: int
    ) -> dict[str, Any]:
        if job.command in IMAGE_COMMANDS:
            from revit_model_mcp.artifact_download import preflight_artifact_target

            try:
                preflight_artifact_target(job.output_path)
            except ValueError as error:
                raise RevitChannelError(str(error)) from error
        candidate = (
            job.command in LONG_ACTION_COMMANDS
            or (job.command == "open-document" and job.payload.get("audit") is True)
            or job.command in {"execute-code", "run-tool"}
        )
        budget = tool_budget_seconds() if candidate else 40
        instance = getattr(self.remote, "instance_info", {})
        if not isinstance(instance, dict):
            instance = {}
        background = "jobs/persisted" in instance.get("commands", []) and (
            job.command in LONG_ACTION_COMMANDS
            or (job.command == "open-document" and job.payload.get("audit") is True)
            or job.command in {"execute-code", "run-tool"}
        )
        loop = asyncio.get_running_loop()
        tool_deadline = loop.time() + budget if background else None
        job_id = job.payload.get("jobId") or uuid.uuid4().hex
        correlation_id = job.payload.get("correlationId") or job_id
        now = loop.time()
        for expired in [
            key for key, route in self._job_routes.items() if now - route[2] >= JOB_RECORD_SECONDS
        ]:
            del self._job_routes[expired]
        job = job.for_process(instance.get("processId"))
        self._job_routes[job_id] = (dict(instance), job, now)
        job = replace(
            job,
            payload={
                **job.payload,
                "correlationId": correlation_id,
                "jobId": job_id,
                "attempt": "retry" if job.payload.get("jobId") else "initial",
                "clientId": current_client_id(),
                "clientName": _client_name.get(),
            },
        )
        temporary_name = f"mcp_{correlation_id}.tmp"
        response_name: str | None = None
        job_prepared = False
        finish_attempted = False
        trigger_taken = False
        result: dict[str, Any] | None = None
        latest_response: dict[str, Any] | None = None
        failure: BaseException | None = None
        wait_error: Exception | None = None
        status_checked = False

        if job.command in ACTION_COMMANDS:
            try:
                _persist_request_id(job, instance)
            except OSError as error:
                raise RevitChannelError(
                    f"Request id {job_id} was not persisted; the action was not sent: {error}"
                ) from error

        try:
            known_responses = await self.remote.prepare_job(
                temporary_name, job.to_json(), job.command
            )
            job_prepared = True
            if not getattr(self.remote, "reports_job_progress", False):
                await current_progress_reporter().observe({"state": "queued"})

            try:
                pickup = await asyncio.wait_for(
                    self.remote.wait_until_trigger_is_gone(pickup_timeout_seconds),
                    min(budget, max(0, tool_deadline - loop.time())) if background else None,
                )
            except TimeoutError:
                return running_job(
                    job_id,
                    process_id=job.payload.get("targetProcessId"),
                    identity=instance,
                    target_document=job.payload.get("targetDocument"),
                    command=job.command,
                )

            if not getattr(self.remote, "reports_job_progress", False):
                await current_progress_reporter().observe({"state": "waiting_revit"})
            trigger_taken = pickup.taken
            if not trigger_taken:
                trigger_state = "is still present" if pickup.trigger_present else "is absent"
                raise JobPickupTimeoutError(
                    f"Job was not picked up within {pickup.elapsed_seconds:.1f} s; "
                    f"Revit activation attempts: {pickup.activation_attempts}; "
                    f"jobId={job_id}; job file {trigger_state}. The job was not deleted and may still execute later."
                    + f" Poll revit_jobs with job_id='{job_id}', process_id={job.payload.get('targetProcessId')}."
                )

            if not getattr(self.remote, "reports_job_progress", False):
                await current_progress_reporter().observe({"state": "running"})
            loop = asyncio.get_running_loop()
            deadline = (
                min(loop.time() + timeout_seconds, tool_deadline)
                if background
                else loop.time() + timeout_seconds
            )

            def remaining() -> float:
                # A frozen clock can round the difference above the budget.
                left = max(0, deadline - loop.time())
                return min(budget, timeout_seconds, left) if background else left

            try:
                response_name = await asyncio.wait_for(
                    self.remote.wait_for_new_response(
                        job.command,
                        known_responses,
                        remaining() if background else timeout_seconds,
                        correlation_id,
                    ),
                    remaining() if background else None,
                )
            except (ResultExpiredError, ReadOnlyRefusedError):
                raise
            except (RevitChannelError, TimeoutError) as error:
                if not background and not _is_wait_timeout(error):
                    raise
                wait_error = error
                response_name = None
            while response_name is not None:
                # Progress writes reuse this file; cleanup must wait for a real result.
                try:
                    content, _ = await asyncio.wait_for(
                        self.remote.finish_job(response_name, [], False, None),
                        timeout=remaining(),
                    )
                except (ResultExpiredError, ReadOnlyRefusedError):
                    raise
                except (RevitChannelError, TimeoutError) as error:
                    if not background and not _is_wait_timeout(error):
                        raise
                    wait_error = error
                    break
                try:
                    envelope = load_answer(content)
                except json.JSONDecodeError:
                    envelope = None
                if isinstance(envelope, dict) and envelope.get("correlationId") not in (
                    None,
                    "",
                    correlation_id,
                ):
                    known_responses.add(response_name)
                    response_name = None
                elif envelope is not None:
                    result = _complete_image_result(
                        parse_response(content, job.command), job.command
                    )
                    await current_progress_reporter().observe(result)
                    responder = result.get("responder")
                    if getattr(self.remote, "requires_identity", False) and (
                        result.get("correlationId") != correlation_id
                        or not isinstance(responder, dict)
                        or responder.get("processId") != job.payload.get("targetProcessId")
                    ):
                        raise RevitChannelError(
                            "The selected channel returned an unconfirmed response identity or correlation."
                        )
                    if not _is_intermediate_response(result):
                        break
                    latest_response = result
                    result = None
                left = remaining()
                if left <= 0:
                    break
                await asyncio.sleep(min(1, left))
                if loop.time() >= deadline:
                    break
                try:
                    response_name = await self.remote.wait_for_new_response(
                        job.command, known_responses, remaining(), correlation_id
                    )
                except (ResultExpiredError, ReadOnlyRefusedError):
                    raise
                except (RevitChannelError, TimeoutError) as error:
                    if not background and not _is_wait_timeout(error):
                        raise
                    wait_error = error
                    response_name = None

            if result is None:
                # Ask once by the exact ID: the job can be finished, or still running.
                status_checked = True
                response: dict[str, Any] | None = None
                try:
                    response = await asyncio.wait_for(
                        self.remote.fetch_job(job_id), STATUS_CHECK_SECONDS
                    )
                except Exception as error:
                    if background and isinstance(error, (ResultExpiredError, ReadOnlyRefusedError)):
                        raise
                    LOGGER.debug("Request %s: no job status after the wait: %s", job_id, error)
                if response is not None:
                    await current_progress_reporter().observe(response)
                    validate_job_identity(response, instance)
                unfinished = response is not None and _is_unfinished(response)
                if unfinished or (response is None and background):
                    return running_job(
                        job_id,
                        latest_response if response is None else response,
                        job.payload.get("targetProcessId"),
                        instance,
                        job.payload.get("targetDocument"),
                        command=job.command,
                    )
                if response is not None and (background or response.get("command") == job.command):
                    late = _complete_image_result(
                        parse_response(json.dumps(response), job.command), job.command
                    )
                    if job.command in IMAGE_COMMANDS and late.get("success") is True:
                        await self._deliver_image(self.remote, job_id, late, job.output_path)
                    return late

            if result is None:
                if wait_error is not None:
                    raise wait_error
                raise ResponseTimeoutError(
                    f"The add-in picked up jobId={job_id}, but no result for {job.command} appeared within {timeout_seconds} s. "
                    + (
                        "The action may have executed. Inspect the model before retrying."
                        if job.command in ACTION_COMMANDS
                        else "The job may still execute; find it with revit_jobs and increase timeout_seconds before retrying."
                    )
                    + f" Poll revit_jobs with job_id='{job_id}', process_id={job.payload.get('targetProcessId')}."
                )

            if job.command in IMAGE_COMMANDS and result.get("success") is True:
                content, local_path = await self.remote.finish_job(
                    response_name,
                    [temporary_name, response_name],
                    True,
                    job.output_path,
                )
                finish_attempted = True
                result = _complete_image_result(parse_response(content, job.command), job.command)
                if local_path is not None:
                    result["data"]["localPath"] = local_path
                    self._remember_image(job_id, local_path)
        except (Exception, asyncio.CancelledError) as error:
            # Preserve the original failure until temporary-file cleanup finishes.
            failure = error

        if background and isinstance(failure, asyncio.CancelledError):
            raise failure

        cleanup_names = [temporary_name] if job_prepared and not finish_attempted else []
        if response_name and not finish_attempted:
            cleanup_names.append(response_name)
        try:
            if job.command == "capture-elements":
                await asyncio.wait_for(self.remote.delete_files(cleanup_names), 10)
            else:
                await self.remote.delete_files(cleanup_names)
        except (Exception, asyncio.CancelledError) as cleanup_error:
            # Cleanup failure must not replace the original command failure.
            if failure is not None:
                LOGGER.warning(
                    "Request %s: temporary files could not be deleted after an error: %s",
                    job_id,
                    cleanup_error,
                )
            elif result is not None and isinstance(cleanup_error, Exception):
                LOGGER.warning(
                    "Request %s is done, but temporary files could not be deleted: %s",
                    job_id,
                    cleanup_error,
                )
            else:
                failure = RevitChannelError(
                    f"Could not clean up channel temporary files: {cleanup_error}"
                )

        if (
            failure is not None
            and job.command in ACTION_COMMANDS
            and not isinstance(
                failure, (ReadOnlyRefusedError, ResultExpiredError, asyncio.CancelledError)
            )
            and not (not job_prepared and getattr(failure, "before_send", False))
        ):
            if not status_checked:
                try:
                    recovered = await asyncio.wait_for(
                        self.remote.fetch_job(job_id), STATUS_CHECK_SECONDS
                    )
                    validate_job_identity(recovered, instance)
                    if not _is_intermediate_response(recovered):
                        return parse_response(json.dumps(recovered), job.command)
                except Exception:
                    pass
            return {
                "success": False,
                "command": job.command,
                "errorCode": OUTCOME_UNKNOWN,
                "error": f"Action outcome unknown, request id {job_id}: call revit_jobs with job_id {job_id}. Inspect the model before resubmitting.",
                "jobId": job_id,
                **(
                    {"processId": job.payload["targetProcessId"]}
                    if job.payload.get("targetProcessId") is not None
                    else {}
                ),
                "retryable": False,
                "warnings": [str(failure)],
            }
        if failure is not None:
            if job.command in ACTION_COMMANDS and isinstance(failure, TransportUnavailableError):
                failure.args = (
                    f"{failure.args[0]} Request id {job_id}: call revit_jobs with job_id {job_id}.",
                )
            raise failure
        if result is None:
            raise RevitChannelError("Channel completed without a response.")
        return result


def _is_wait_timeout(error: Exception) -> bool:
    from revit_model_mcp.ssh_host import RemoteCommandTimeoutError

    return isinstance(error, (TimeoutError, ResponseTimeoutError, RemoteCommandTimeoutError))


def _complete_image_result(result: dict[str, Any], command: str) -> dict[str, Any]:
    data = result.get("data")
    elapsed_ms = result.get("elapsedMs")
    if (
        command in IMAGE_COMMANDS
        and result.get("partial") is True
        and result.get("success") is False
        and isinstance(data, dict)
        and isinstance(data.get("fileName"), str)
        and data["fileName"]
        and isinstance(elapsed_ms, (int, float))
        and elapsed_ms > 0
    ):
        result = result.copy()
        result["success"] = True
        result.pop("partial")
    return result


def _is_unfinished(response: dict[str, Any]) -> bool:
    return _is_intermediate_response(response) or (
        response.get("partial") is True and response.get("data") == "waiting_approval"
    )


def _is_intermediate_response(response: dict[str, Any]) -> bool:
    if response.get("partial") is not True:
        return False
    data = response.get("data")
    data = data if isinstance(data, dict) else {}
    state = response.get("state", data.get("state"))
    if state is not None:
        return state in {"queued", "waiting_revit", "running", "waiting_dialog", "waiting_approval"}
    if isinstance(response.get("progress", data.get("progress")), dict):
        return True
    if response.get("error") == "Pending":
        return True
    message = response.get("message")
    if (
        isinstance(message, str)
        and message.startswith("Processed ")
        and message.endswith("View elements were not read.")
    ):
        return True
    return message in (
        "Command accepted and running.",
        "Command accepted; preparing the view element list.",
        "The element list is ready; reading data in batches.",
        "Processing is waiting for the next ExternalEvent call.",
        "New job rejected: RevitModelMcp is busy reading elements.",
    ) or (response.get("data") == "accepted" and response.get("elapsedMs") == 0)


def parse_response(content: str, expected_command: str) -> dict[str, Any]:
    try:
        response = load_answer(content)
    except (json.JSONDecodeError, TypeError) as error:
        raise ResponseParseError(f"Response could not be parsed as JSON: {error}") from error

    if not isinstance(response, dict):
        raise ResponseParseError("Invalid response: the JSON root must be an object.")
    if response.get("command") != expected_command:
        raise ResponseParseError(
            f"Invalid response: expected command {expected_command}, got {response.get('command')!r}."
        )
    if not isinstance(response.get("success"), bool):
        raise ResponseParseError(
            "Invalid response: field success is missing or has the wrong type."
        )
    if response["success"] is False:
        if expected_command in ACTION_COMMANDS | PACK_COMMANDS:
            return with_error_code(response)
        if _is_intermediate_response(response) or (
            response.get("partial") is True
            and isinstance(response.get("data"), (dict, list))
            and isinstance(response.get("elapsedMs"), (int, float))
            and response["elapsedMs"] > 0
        ):
            return response
        message = response.get("message")
        raise PluginResponseError(
            message
            if isinstance(message, str) and message
            else "The add-in returned an error without a message."
        )
    if "data" not in response:
        raise ResponseParseError("Invalid response: a successful response must contain data.")
    return response
