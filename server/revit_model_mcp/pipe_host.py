"""Local named pipe transport (pipe/1) with a file channel fallback."""

from __future__ import annotations

import asyncio
import ctypes
import itertools
import json
import logging
import os
import shutil
import sys
import tempfile
import time
import uuid
from collections.abc import Awaitable, Callable
from ctypes import wintypes
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any

from revit_model_mcp.artifact_download import confine_output
from revit_model_mcp.atomic_write import write_new_file
from revit_model_mcp.policy import POLICY_REFUSAL_PREFIX
from revit_model_mcp.revit_channel import (
    ACTION_COMMANDS,
    CHANNEL_DIRECTORY,
    PACK_COMMANDS,
    ImageUnavailableError,
    Job,
    JobPickupStatus,
    PolicyRefusedError,
    ReadOnlyRefusedError,
    RemoteHost,
    ResponseParseError,
    ResultExpiredError,
    RevitChannelError,
    SubmissionRefusedError,
    TransportUnavailableError,
    _is_unfinished,
    current_client_id,
    current_progress_reporter,
    load_answer,
    matching_instances,
    resolve_document_selector,
    select_instance,
)
from revit_model_mcp.ssh_host import SshPowerShellHost

LOGGER = logging.getLogger(__name__)
PIPE_PROTOCOL = "pipe/1"
REQUEST_LIMIT_BYTES = 1024 * 1024
# Requests are capped at 1 MiB; command responses may be larger.
RESPONSE_LIMIT_BYTES = 256 * 1024 * 1024
REQUEST_TIMEOUT_SECONDS = 30.0
HEARTBEAT_STALE_SECONDS = 60.0
HEARTBEAT_CACHE_SECONDS = 0.5
ERROR_PIPE_BUSY = 231
SECURITY_SQOS_PRESENT = 0x00100000
SECURITY_IDENTIFICATION = 0x00010000
FILE_FLAG_OVERLAPPED = 0x40000000
FINISHED_STATES = frozenset({"done", "failed", "cancelled", "abandoned"})
PENDING_STATES = frozenset({"queued", "waiting_revit", "running"})

StreamPair = tuple[asyncio.StreamReader, asyncio.StreamWriter]
Connector = Callable[[int], Awaitable[StreamPair]]


class PipeDisconnectedError(TransportUnavailableError):
    transport = "named pipe"


def pipe_address(process_id: int) -> str:
    return rf"\\.\pipe\RevitModelMcp.{process_id}"


def channel_root() -> Path | None:
    if override := os.environ.get("REVIT_MCP_CHANNEL_DIR"):
        return Path(override)
    base = os.environ.get("LOCALAPPDATA")
    return Path(base) / CHANNEL_DIRECTORY if base else None


async def open_windows_pipe(process_id: int) -> StreamPair:
    address = pipe_address(process_id)
    if sys.platform != "win32":
        raise PipeDisconnectedError("Named pipes are available only on Windows.")
    loop = asyncio.get_running_loop()
    if not hasattr(loop, "_make_duplex_pipe_transport"):
        raise PipeDisconnectedError("This event loop cannot open named pipes.")
    reader = asyncio.StreamReader(limit=RESPONSE_LIMIT_BYTES)
    for attempt in range(20):
        try:
            pipe = _open_verified_pipe(process_id, address)
            try:
                protocol = asyncio.StreamReaderProtocol(reader)
                transport = loop._make_duplex_pipe_transport(
                    pipe, protocol, extra={"addr": address}
                )
            except BaseException:
                pipe.close()
                raise
            return reader, asyncio.StreamWriter(transport, protocol, reader, loop)
        except OSError as error:
            # Every listening instance is taken for a moment; the add-in creates the next one.
            if getattr(error, "winerror", None) != ERROR_PIPE_BUSY or attempt == 19:
                raise PipeDisconnectedError(
                    f"Revit pipe {address} is not reachable: {error}"
                ) from None
            await asyncio.sleep(0.05)
    raise PipeDisconnectedError(f"Revit pipe {address} stayed busy.")


def _open_verified_pipe(process_id: int, address: str):
    from asyncio.windows_utils import PipeHandle

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    create_file = kernel32.CreateFileW
    create_file.argtypes = [
        wintypes.LPCWSTR,
        wintypes.DWORD,
        wintypes.DWORD,
        wintypes.LPVOID,
        wintypes.DWORD,
        wintypes.DWORD,
        wintypes.HANDLE,
    ]
    create_file.restype = wintypes.HANDLE
    handle = create_file(
        address,
        0x80000000 | 0x40000000,
        0,
        None,
        3,
        FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION,
        None,
    )
    if handle == ctypes.c_void_p(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    pipe = PipeHandle(handle)
    try:
        try:
            server_process_id = kernel32.GetNamedPipeServerProcessId
        except AttributeError:
            raise PipeDisconnectedError(
                "Windows cannot verify the Revit pipe server process. Update Windows or use the file channel."
            ) from None
        server_process_id.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.ULONG)]
        server_process_id.restype = wintypes.BOOL
        actual_process_id = wintypes.ULONG()
        if not server_process_id(handle, ctypes.byref(actual_process_id)):
            raise PipeDisconnectedError(
                "Windows could not verify the Revit pipe server process. Retry discovery or use the file channel."
            )
        if actual_process_id.value != process_id:
            raise PipeDisconnectedError(
                f"Revit pipe server process {actual_process_id.value} does not match selected process {process_id}. "
                "Retry discovery or use the file channel."
            )
        return pipe
    except BaseException:
        pipe.close()
        raise


class PipeConnection:
    """One pipe/1 connection: correlates replies by id and final job pushes by jobId."""

    def __init__(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        self._reader = reader
        self._writer = writer
        self._ids = itertools.count(1)
        self._replies: dict[str, asyncio.Future[dict[str, Any]]] = {}
        self._jobs: dict[str, asyncio.Future[dict[str, Any]]] = {}
        self._progress_callbacks: dict[str, Callable[[dict[str, Any]], Awaitable[None]]] = {}
        self._progress_pending: dict[str, dict[str, Any]] = {}
        self._progress_tasks: dict[str, asyncio.Task[None]] = {}
        self.closed = False
        self.hello: dict[str, Any] = {}
        self._task = asyncio.create_task(self._read_loop())

    async def request(
        self, message: dict[str, Any], timeout: float = REQUEST_TIMEOUT_SECONDS
    ) -> dict[str, Any]:
        request_id = str(next(self._ids))
        line = (
            json.dumps({**message, "id": request_id}, ensure_ascii=False, separators=(",", ":"))
            + "\n"
        ).encode("utf-8")
        if len(line) > REQUEST_LIMIT_BYTES + 1:
            raise RevitChannelError("The request exceeds the 1 MiB pipe message limit.")
        if self.closed:
            error = PipeDisconnectedError("The Revit pipe connection is closed.")
            error.before_send = True
            raise error
        future: asyncio.Future[dict[str, Any]] = asyncio.get_running_loop().create_future()
        self._replies[request_id] = future
        try:
            self._writer.write(line)
            await self._writer.drain()
            return await asyncio.wait_for(future, timeout)
        except (ConnectionError, OSError) as error:
            self._close(PipeDisconnectedError(f"The Revit pipe connection failed: {error}"))
            raise PipeDisconnectedError(
                f"The Revit pipe connection failed during {message.get('type')}."
            ) from None
        except TimeoutError:
            raise RevitChannelError(
                f"Revit did not answer the pipe {message.get('type')} request within {timeout:g} s."
            ) from None
        finally:
            self._replies.pop(request_id, None)

    def watch(self, job_id: str) -> asyncio.Future[dict[str, Any]]:
        self._progress_callbacks[job_id] = current_progress_reporter().observe
        future = self._jobs.get(job_id)
        if future is None:
            future = asyncio.get_running_loop().create_future()
            if self.closed:
                future.set_exception(PipeDisconnectedError("The Revit pipe connection is closed."))
            else:
                self._jobs[job_id] = future
        return future

    def forget(self, job_id: str) -> None:
        self._jobs.pop(job_id, None)
        self._progress_callbacks.pop(job_id, None)
        self._progress_pending.pop(job_id, None)
        task = self._progress_tasks.pop(job_id, None)
        if task is not None:
            task.cancel()

    def _notify_progress(self, job_id: str, message: dict[str, Any]) -> None:
        if job_id not in self._progress_callbacks:
            return
        self._progress_pending[job_id] = message
        task = self._progress_tasks.get(job_id)
        if task is None or task.done():
            self._progress_tasks[job_id] = asyncio.create_task(self._send_progress(job_id))

    async def _send_progress(self, job_id: str) -> None:
        while job_id in self._progress_pending:
            message = self._progress_pending.pop(job_id)
            callback = self._progress_callbacks.get(job_id)
            if callback is None:
                return
            try:
                await callback(message)
            except asyncio.CancelledError:
                return
            except Exception:
                LOGGER.debug("Could not forward Revit pipe progress notification.")

    async def aclose(self) -> None:
        self._task.cancel()
        self._close(PipeDisconnectedError("The Revit pipe connection was closed."))

    async def _read_loop(self) -> None:
        error: RevitChannelError = PipeDisconnectedError("The Revit pipe connection closed.")
        try:
            while True:
                line = await self._reader.readline()
                if not line.endswith(b"\n"):
                    break
                try:
                    message = load_answer(line)
                except ValueError:
                    error = ResponseParseError("Revit sent an invalid pipe message.")
                    break
                if not isinstance(message, dict):
                    continue
                if message.get("type") == "job":
                    job_id = str(message.get("jobId"))
                    self._notify_progress(job_id, message)
                    future = self._jobs.get(job_id)
                    if (
                        future is not None
                        and not future.done()
                        and message.get("state") in FINISHED_STATES
                        and "result" in message
                    ):
                        self.forget(job_id)
                        future.set_result(message)
                    continue
                if message.get("type") == "submitted":
                    self._notify_progress(str(message.get("jobId")), message)
                future = self._replies.get(str(message.get("id")))
                if future is not None and not future.done():
                    future.set_result(message)
                elif message.get("type") == "error":
                    LOGGER.warning("Revit reported a connection error: %s", message.get("message"))
        except (ConnectionError, OSError, ValueError) as failure:
            error = PipeDisconnectedError(f"The Revit pipe connection failed: {failure}")
        finally:
            self._close(error)

    def _close(self, error: RevitChannelError) -> None:
        if self.closed:
            return
        self.closed = True
        for future in [*self._replies.values(), *self._jobs.values()]:
            if not future.done():
                future.set_exception(error)
                # Nobody may await a watcher any more; mark the exception as retrieved.
                future.exception()
        self._jobs.clear()
        self._progress_callbacks.clear()
        self._progress_pending.clear()
        for task in self._progress_tasks.values():
            task.cancel()
        self._progress_tasks.clear()
        self._writer.close()


def _protocols(instance: dict[str, Any]) -> list[Any]:
    protocols = instance.get("protocols")
    return protocols if isinstance(protocols, list) else []


def _policy_text(reply: dict[str, Any]) -> str | None:
    message = reply.get("message")
    return (
        message
        if reply.get("error") in ("read_only", "policy_blocked")
        and isinstance(message, str)
        and (
            message.startswith(POLICY_REFUSAL_PREFIX)
            or message == "Read-only is enforced by workstation policy; ask your administrator."
        )
        else None
    )


def _refusal_error(reply: dict[str, Any]) -> RevitChannelError:
    """The exception for an error reply: policy text kept as the add-in sent it, user gate as read-only."""
    if (text := _policy_text(reply)) is not None:
        return (
            PolicyRefusedError(text)
            if reply.get("error") == "read_only"
            else RevitChannelError(text)
        )
    if reply.get("error") == "read_only":
        return ReadOnlyRefusedError(reply.get("message") or _error_text(reply))
    return SubmissionRefusedError(_error_text(reply))


def _error_text(reply: dict[str, Any]) -> str:
    code = reply.get("error")
    if (text := _policy_text(reply)) is not None:
        return text
    messages = {
        "queue_full": "Revit job queue is full for this client; retry after a short wait.",
        "read_only": "Revit denied this request. The workstation is in read-only mode.",
    }
    return messages.get(code, f"Revit rejected the pipe request ({code}): {reply.get('message')}")


class LocalPipeHost:
    """REVIT_MCP_HOST=local: named pipe when the heartbeat advertises pipe/1, else the file channel."""

    local = True

    def __init__(
        self,
        fallback: SshPowerShellHost | None = None,
        connector: Connector = open_windows_pipe,
        directory: Path | None = None,
    ) -> None:
        self.fallback = fallback or SshPowerShellHost("local", local=True)
        self._connector = connector
        self._directory = directory
        self._connections: dict[tuple[int, str], PipeConnection] = {}
        self._connect_lock = asyncio.Lock()
        self._heartbeat_cache: tuple[float, Path, list[dict[str, Any]]] | None = None

    @property
    def root(self) -> Path | None:
        return self._directory if self._directory is not None else channel_root()

    def heartbeats(self, force_refresh: bool = False) -> list[dict[str, Any]]:
        root = self.root
        if root is None or not root.is_dir():
            self._heartbeat_cache = None
            return []
        cached = self._heartbeat_cache
        if (
            not force_refresh
            and cached is not None
            and cached[1] == root
            and time.monotonic() - cached[0] < HEARTBEAT_CACHE_SECONDS
        ):
            return [dict(item) for item in cached[2]]
        instances = self._read_heartbeats(root)
        self._heartbeat_cache = (time.monotonic(), root, instances)
        return [dict(item) for item in instances]

    def _read_heartbeats(self, root: Path) -> list[dict[str, Any]]:
        stale_before = datetime.now(timezone.utc) - timedelta(seconds=HEARTBEAT_STALE_SECONDS)
        instances: list[dict[str, Any]] = []
        for path in root.glob("instance_*.json"):
            try:
                status = load_answer(path.read_text(encoding="utf-8-sig"))
                updated = datetime.fromisoformat(status["updatedUtc"].replace("Z", "+00:00"))
                process_id = status["processId"]
                title = status["documentTitle"]
                document_path = status["documentPath"]
            except (OSError, KeyError, TypeError, ValueError, AttributeError):
                continue
            if (
                updated.tzinfo is None
                or updated < stale_before
                or type(process_id) is not int
                or path.name != f"instance_{process_id}.json"
                or not isinstance(title, str)
                or not isinstance(document_path, str)
            ):
                continue
            instances.append(
                {
                    "processId": process_id,
                    "revitVersion": status.get("revitVersion", ""),
                    "documentName": title,
                    "documentTitle": title,
                    "documentPath": document_path,
                    "windowTitle": "",
                    "pluginResponding": False,
                    "updatedUtc": status["updatedUtc"],
                    **{
                        key: status[key]
                        for key in (
                            "fileChannelVersion",
                            "startedUtc",
                            "httpPort",
                            "httpState",
                            "httpReason",
                            "discoveryVersion",
                            "instanceId",
                            "pipeName",
                            "protocols",
                            "documents",
                            "addinVersion",
                            "protocolVersion",
                            "commands",
                            "enabledToolsets",
                        )
                        if key in status
                    },
                }
            )
        return sorted(instances, key=lambda item: item["processId"])

    async def list_revit_instances(self, document: str | None = None) -> list[dict[str, Any]]:
        instances = self.heartbeats()
        if not instances or any(PIPE_PROTOCOL not in _protocols(item) for item in instances):
            return await self.fallback.list_revit_instances(document)
        document = resolve_document_selector(instances, document)
        matched = matching_instances(instances, document) if document else instances

        async def ping(instance: dict[str, Any]) -> dict[str, Any]:
            try:
                await asyncio.wait_for(self.connection(instance), timeout=5.0)
                instance["pluginResponding"] = True
            except (RevitChannelError, TimeoutError):
                instance["pluginResponding"] = False
            return instance

        return list(await asyncio.gather(*(ping(instance) for instance in matched)))

    async def select_job(self, job: Job) -> tuple[RemoteHost, Job]:
        instances = (
            await self.fallback._discover_instances() if job.is_action else self.heartbeats()
        )
        if any(PIPE_PROTOCOL in _protocols(item) for item in instances):
            instance, selected_job = select_instance(instances, job)
            if PIPE_PROTOCOL in _protocols(instance):
                try:
                    connection = await self.connection(instance)
                except PipeDisconnectedError as error:
                    self._heartbeat_cache = None
                    LOGGER.warning("Revit pipe unavailable; using the file channel: %s", error)
                else:
                    return PipeJobHost(self, instance, connection), selected_job
        return await self.fallback.select_job(job)

    async def connection(self, instance: dict[str, Any]) -> PipeConnection:
        process_id = instance["processId"]
        client_id = current_client_id()
        key = (process_id, client_id)
        async with self._connect_lock:
            current = self._connections.get(key)
            if (
                current is not None
                and not current.closed
                and current.hello.get("instanceId") == instance.get("instanceId")
            ):
                return current
            if current is not None:
                await current.aclose()
                del self._connections[key]
            try:
                reader, writer = await self._connector(process_id)
            except BaseException:
                self._heartbeat_cache = None
                raise
            connection = PipeConnection(reader, writer)
            try:
                hello = await connection.request(
                    {
                        "type": "hello",
                        "protocol": PIPE_PROTOCOL,
                        "clientId": client_id,
                        "clientName": "revit-model-mcp",
                    },
                    timeout=10,
                )
                if hello.get("type") == "error":
                    raise RevitChannelError(_error_text(hello))
                if (
                    hello.get("type") != "hello"
                    or hello.get("pid") != process_id
                    or (
                        instance.get("instanceId")
                        and hello.get("instanceId") != instance["instanceId"]
                    )
                ):
                    raise RevitChannelError(
                        "The Revit pipe identity does not match its heartbeat. Retry discovery."
                    )
            except BaseException:
                self._heartbeat_cache = None
                await connection.aclose()
                raise
            connection.hello = hello
            self._connections[key] = connection
            return connection

    async def aclose(self) -> None:
        for connection in self._connections.values():
            await connection.aclose()
        self._connections.clear()


class PipeJobHost:
    """RemoteHost for one job on a selected pipe instance."""

    requires_identity = False
    reports_job_progress = True

    @property
    def instance_info(self) -> dict[str, Any]:
        return {**self._instance, **self._connection.hello}

    def __init__(
        self, parent: LocalPipeHost, instance: dict[str, Any], connection: PipeConnection
    ) -> None:
        self._parent = parent
        self._instance = instance
        self._connection = connection
        self._job_id: str | None = None
        self._future: asyncio.Future[dict[str, Any]] | None = None
        self._result: str | None = None

    async def select_job(self, job: Job) -> tuple[RemoteHost, Job]:
        return await self._parent.select_job(job)

    async def fetch_job(self, job_id: str) -> dict[str, Any]:
        connection = await self._parent.connection(self._instance)
        # The caller can hand out a running receipt, so the job must outlive this connection.
        reply = await connection.request({"type": "status", "jobId": job_id, "keep": True})
        if reply.get("type") == "error":
            if reply.get("error") == "expired":
                raise ResultExpiredError(str(reply.get("message")))
            raise _refusal_error(reply)
        result = reply.get("result")
        if isinstance(result, dict):
            if reply.get("state") in FINISHED_STATES:
                # finish_job takes the image of a fetched result from here.
                self._job_id = job_id
                self._result = json.dumps(result, ensure_ascii=False)
            await current_progress_reporter().observe({**reply, "data": result.get("data")})
            if reply.get("state") not in PENDING_STATES or _is_unfinished(result):
                return result
            # Revit published the result but has not finished the job yet; the next poll gets it.
            return {
                **result,
                "success": True,
                "partial": True,
                "message": "Command accepted and running.",
                "data": {"state": reply.get("state")},
            }
        return {
            "command": "jobs",
            "success": True,
            "partial": True,
            "message": "Command accepted and running.",
            "data": {"state": reply.get("state")},
        }

    async def cancel_job(self, job_id: str) -> dict[str, Any]:
        connection = await self._parent.connection(self._instance)
        reply = await connection.request({"type": "cancel", "jobId": job_id})
        if reply.get("type") == "error":
            raise _refusal_error(reply)
        return reply

    async def prepare_job(self, name: str, content: str, command: str) -> set[str]:
        payload = json.loads(content)
        job_id = payload.get("jobId")
        if not isinstance(job_id, str) or not job_id:
            raise RevitChannelError("A jobId is required before submitting a pipe job.")
        self._job_id = job_id
        self._result = None
        # Watch first: the final push may follow the submit reply immediately.
        self._future = self._connection.watch(job_id)
        try:
            reply = await self._connection.request({"type": "submit", "job": payload})
        except PipeDisconnectedError as error:
            if error.before_send and command in ACTION_COMMANDS | PACK_COMMANDS:
                self._connection.forget(job_id)
                raise
            # A lost reply may follow acceptance. Query the original id before another submission.
            self._connection = await self._parent.connection(self._instance)
            self._future = self._connection.watch(job_id)
            status_reply = await self._connection.request({"type": "status", "jobId": job_id})
            if status_reply.get("type") == "error" and status_reply.get("error") == "read_only":
                self._connection.forget(job_id)
                raise _refusal_error(status_reply)
            if status_reply.get("type") == "status":
                if status_reply.get("state") in FINISHED_STATES and "result" in status_reply:
                    self._connection.forget(job_id)
                    result = status_reply["result"]
                    if not isinstance(result, dict):
                        raise ResponseParseError("The finished pipe job has no JSON result.")
                    self._result = json.dumps(result, ensure_ascii=False)
                return set()
            # A missing status cannot prove that an action never executed.
            if command in ACTION_COMMANDS | PACK_COMMANDS:
                raise RevitChannelError(
                    f"Action outcome unknown; query revit_jobs with jobId {job_id}."
                )
            payload["attempt"] = "retry"
            reply = await self._connection.request({"type": "submit", "job": payload})
        if reply.get("type") == "error":
            self._connection.forget(job_id)
            raise _refusal_error(reply)
        if reply.get("type") != "submitted" or reply.get("jobId") != job_id:
            raise ResponseParseError("Revit sent an unexpected reply to a pipe submit.")
        return set()

    async def wait_until_trigger_is_gone(self, timeout_seconds: float) -> JobPickupStatus:
        return JobPickupStatus(
            taken=True, activation_attempts=0, trigger_present=False, elapsed_seconds=0
        )

    async def wait_for_new_response(
        self,
        command: str,
        known_names: set[str],
        timeout_seconds: float,
        correlation_id: str | None = None,
    ) -> str | None:
        if self._result is not None:
            return self._job_id
        if self._future is None or self._job_id is None:
            raise RevitChannelError("Submit a pipe job before waiting for its result.")
        loop = asyncio.get_running_loop()
        deadline = loop.time() + timeout_seconds
        while True:
            remaining = deadline - loop.time()
            if remaining <= 0:
                return None
            try:
                message = await asyncio.wait_for(asyncio.shield(self._future), remaining)
            except TimeoutError:
                return None
            except PipeDisconnectedError:
                message = await self._resume()
                if message is None:
                    continue
            result = message.get("result")
            if not isinstance(result, dict):
                raise ResponseParseError("The finished pipe job has no JSON result.")
            self._result = json.dumps(result, ensure_ascii=False)
            return self._job_id

    async def _resume(self) -> dict[str, Any] | None:
        # The add-in cancels a disconnected client's queued jobs, but a running job finishes.
        assert self._job_id is not None
        self._connection = await self._parent.connection(self._instance)
        self._future = self._connection.watch(self._job_id)
        reply = await self._connection.request({"type": "status", "jobId": self._job_id})
        if reply.get("type") == "error":
            self._connection.forget(self._job_id)
            raise RevitChannelError(
                f"The Revit pipe closed during jobId={self._job_id} and the job is no longer "
                f"known: {reply.get('message')} It may have executed; inspect the model before retrying an action."
            )
        if reply.get("state") in FINISHED_STATES and "result" in reply:
            self._connection.forget(self._job_id)
            return reply
        return None

    async def finish_job(
        self,
        response_name: str,
        cleanup_names: list[str],
        download_artifact: bool,
        output_path: str | None,
    ) -> tuple[str, str | None]:
        if self._result is None:
            raise ResponseParseError("The pipe job has no completed response.")
        local_path = None
        if download_artifact:
            response = json.loads(self._result)
            if response.get("success") is True:
                local_path = self._move_artifact(response, output_path)
        return self._result, local_path

    def _move_artifact(self, response: dict[str, Any], output_path: str | None) -> str:
        data = response.get("data")
        name = data.get("fileName") if isinstance(data, dict) else None
        if not isinstance(name, str) or not name or Path(name).name != name or "\\" in name:
            raise ResponseParseError("The image response contains an unsafe file name.")
        root = self._parent.root
        if root is None:
            raise RevitChannelError("The local channel directory is unknown; set LOCALAPPDATA.")
        source = root / "instances" / str(self._instance["processId"]) / name
        # Claim the image first: another server process can fetch the same job at this moment.
        claimed = source.with_name(f"{name}.{uuid.uuid4().hex}.claimed")
        try:
            source.rename(claimed)
        except FileNotFoundError:
            raise ImageUnavailableError(
                "The image of this job was already taken from the Revit computer. "
                "Export the view again if you do not have the file."
            ) from None
        except OSError as error:
            raise RevitChannelError(f"Could not take the exported image: {error}") from error
        try:
            target = (
                confine_output(output_path)
                if output_path
                else Path(tempfile.mkdtemp(prefix="revit-view-")) / name
            )
            target.parent.mkdir(parents=True, exist_ok=True)
            with claimed.open("rb") as image:
                write_new_file(target, lambda output: shutil.copyfileobj(image, output))
        except Exception as error:
            # Give the image back, so revit_jobs can fetch it once the target is usable.
            claimed.rename(source)
            if isinstance(error, OSError):
                raise RevitChannelError(f"Could not copy the exported image: {error}") from error
            if isinstance(error, ValueError):
                raise RevitChannelError(str(error)) from error
            raise
        try:
            claimed.unlink()
        except OSError as error:
            LOGGER.warning("The image was saved, but its channel copy remains: %s", error)
        return str(target)

    async def delete_files(self, names: list[str]) -> None:
        # Pipe results travel in messages; the only file, an exported image, moves in finish_job.
        return
