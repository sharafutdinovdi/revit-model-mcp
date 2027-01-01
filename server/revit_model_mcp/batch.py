"""Persistent, read-only batch collection tools."""

from __future__ import annotations

import asyncio
import ntpath
import re
import uuid
from pathlib import PureWindowsPath
from typing import Any

from mcp.server.mcpserver.exceptions import ToolError
from mcp.types import ToolAnnotations

from revit_model_mcp.actions import env_flag, redact_model_paths
from revit_model_mcp.artifact_download import confine_output, save_batch_artifact
from revit_model_mcp.audit.result import redact_path
from revit_model_mcp.errors import (
    READ_ONLY,
    READ_ONLY_MESSAGE,
    refusal,
    unavailable,
    with_error_code,
)
from revit_model_mcp.http_host import HttpHost
from revit_model_mcp.policy import policy_gate, policy_refusal
from revit_model_mcp.revit_channel import (
    Job,
    ReadOnlyRefusedError,
    RevitChannelError,
    TransportUnavailableError,
    refused_response,
    select_instance,
)
from revit_model_mcp.ssh_host import RemoteCommandError, SshPowerShellHost

BATCH_TOOL = ToolAnnotations(readOnlyHint=False, destructiveHint=False, idempotentHint=False)
RUN_ID = re.compile(r"[0-9a-f]{32}\Z")


def _file_host(host: object) -> SshPowerShellHost:
    candidate = getattr(host, "fallback", host)
    if not isinstance(candidate, SshPowerShellHost):
        raise ToolError("Batch collection requires a local or SSH workstation file channel.")
    return candidate


async def _http_workstation_read_only_refusal(host: object) -> dict[str, Any] | None:
    """Preserve the workstation lock description when HTTP cannot start a batch."""
    if not isinstance(host, HttpHost):
        return None
    try:
        state = (await host.health()).get("readOnly")
        if isinstance(state, dict) and state.get("enabled") is True:
            message = (
                "Read-only is enforced by workstation policy; ask your administrator."
                if state.get("source") == "policy"
                else f"Read-only is on for this Windows user (set from {state.get('setBy')} at {state.get('setAtUtc')}). Turn it off with the Model MCP ribbon button or by asking the assistant."
            )
            return with_error_code({"success": False, "command": "batch-start", "error": message})
        if state is True:
            return refusal("batch-start", READ_ONLY, READ_ONLY_MESSAGE)
    except RevitChannelError:
        pass
    return None


def _run_id(value: str) -> str:
    if not isinstance(value, str) or not RUN_ID.fullmatch(value):
        raise ToolError("run_id must be a batch run id.")
    return value


def _paths(paths: list[str]) -> list[str]:
    if not paths:
        raise ToolError("Batch source contains no models.")
    seen: set[str] = set()
    result: list[str] = []
    for path in paths:
        if not isinstance(path, str) or not path.strip() or path != path.strip():
            raise ToolError("Batch paths must contain nonblank model paths.")
        if not path.upper().startswith("RSN://") and not PureWindowsPath(path).is_absolute():
            raise ToolError("Batch paths must be absolute local, UNC, or RSN paths.")
        if ntpath.splitext(path.replace("/", "\\"))[1].lower() != ".rvt":
            raise ToolError(
                "Batch paths must end in .rvt; project snapshots cannot read .rfa families."
            )
        normalized = ntpath.normcase(ntpath.normpath(path.replace("/", "\\")))
        if normalized in seen:
            raise ToolError("Batch paths contain a duplicate normalized path.")
        seen.add(normalized)
        result.append(path)
    return result


def _years(years: list[int] | None) -> list[int]:
    if years is None:
        return []
    if (
        not isinstance(years, list)
        or not years
        or any(type(year) is not int or year < 2022 or year > 2027 for year in years)
        or len(set(years)) != len(years)
    ):
        raise ToolError("years must contain distinct Revit years from 2022 through 2027.")
    return years


def _rules(rules: list[dict[str, str]] | None) -> list[dict[str, str]]:
    if rules is None:
        return []
    if not isinstance(rules, list) or any(
        not isinstance(rule, dict)
        or set(rule) != {"category", "parameter"}
        or any(
            not isinstance(rule[key], str) or not rule[key].strip()
            for key in ("category", "parameter")
        )
        for rule in rules
    ):
        raise ToolError(
            "parameter_rules must be a list of nonblank category and parameter objects."
        )
    return rules


def _public(state: dict[str, Any]) -> dict[str, Any]:
    status_names = ["pending", "running", "completed", "cancelled", "failed"]
    model_names = ["pending", "running", "completed", "failed", "cancelled"]
    public = dict(state)
    if type(public.get("status")) is int and 0 <= public["status"] < len(status_names):
        public["status"] = status_names[public["status"]]
    phase_names = ["startup", "pre-pass", "open", "snapshot", "close"]
    public["models"] = []
    for model in state.get("models", []):
        record = dict(model)
        if env_flag("REVIT_MCP_REDACT_PATHS", False) and "dialogs" in record:
            record["dialogs"] = [
                {
                    **dialog,
                    "modelPath": PureWindowsPath(dialog["modelPath"]).name,
                    **(
                        {
                            "buttons": [
                                {
                                    **button,
                                    "caption": redact_model_paths({"message": button["caption"]})[
                                        "message"
                                    ],
                                }
                                if isinstance(button, dict)
                                and isinstance(button.get("caption"), str)
                                else button
                                for button in dialog["buttons"]
                            ]
                        }
                        if isinstance(dialog.get("buttons"), list)
                        else {}
                    ),
                }
                if isinstance(dialog, dict) and isinstance(dialog.get("modelPath"), str)
                else dialog
                for dialog in record["dialogs"]
            ]
        if type(record.get("status")) is int and 0 <= record["status"] < len(model_names):
            record["status"] = model_names[record["status"]]
        if type(record.get("phase")) is int and 0 <= record["phase"] < len(phase_names):
            record["phase"] = phase_names[record["phase"]]
        public["models"].append(record)
    return redact_model_paths(public)


async def _launcher_instances(host: object) -> list[dict[str, Any]]:
    if isinstance(host, SshPowerShellHost) and not host.local:
        return await host._discover_instances()
    return [
        item for item in await host.list_revit_instances() if item.get("pluginResponding", True)
    ]


async def _wait_for_responsive_instance(host: object) -> list[dict[str, Any]]:
    for _ in range(120):
        instances = [
            item for item in await host.list_revit_instances() if item.get("pluginResponding", True)
        ]
        if instances:
            return instances
        await asyncio.sleep(1)
    return []


def _deny_by_policy(tool: str) -> None:
    if (blocked := policy_refusal(tool)) is not None:
        raise ToolError(blocked)


def register_batch(mcp, host_provider, channel_provider) -> None:
    @mcp.tool(
        title="Start batch collection",
        annotations=BATCH_TOOL.model_copy(update={"title": "Start batch collection"}),
    )
    async def revit_batch_start(
        paths: list[str] | None = None,
        folder: str | None = None,
        recursive: bool = False,
        parameter_rules: list[dict[str, str]] | None = None,
        years: list[int] | None = None,
        open_timeout_minutes: int | None = None,
        process_id: int | None = None,
    ) -> dict[str, Any]:
        """Start a persistent, read-only run over local, UNC or RSN models. process_id selects the launcher Revit process. open_timeout_minutes is the per-model open deadline (default 30, 45 when upgrading in memory)."""
        if (gate := policy_gate("revit_batch_start", label="batch-start")) is not None:
            return gate
        if (paths is None) == (folder is None):
            raise ToolError("Supply exactly one of paths or folder.")
        if folder is not None and (not isinstance(folder, str) or not folder.strip()):
            raise ToolError("folder must be a nonblank path.")
        if paths is not None and (not isinstance(paths, list) or not paths):
            raise ToolError("paths must be a non-empty list.")
        selected_years = _years(years)
        selected_rules = _rules(parameter_rules)
        if open_timeout_minutes is not None and (
            type(open_timeout_minutes) is not int or not 5 <= open_timeout_minutes <= 180
        ):
            raise ToolError("open_timeout_minutes must be an integer from 5 through 180.")
        host = host_provider()
        if (gate := await _http_workstation_read_only_refusal(host)) is not None:
            return gate
        file_host = _file_host(host)
        try:
            await file_host.batch_assert_writable()
            if folder is not None:
                discovered = [
                    path
                    for path in await file_host.batch_discover(folder, recursive)
                    if ntpath.splitext(path.replace("/", "\\"))[1].lower() == ".rvt"
                ]
            else:
                discovered = paths
            selected_paths = _paths(discovered)
            instances = await _launcher_instances(host)
            if (
                not instances
                and process_id is None
                and isinstance(host, SshPowerShellHost)
                and not host.local
            ):
                await file_host.batch_activate_interactive()
                instances = await _wait_for_responsive_instance(host)
            selected, _ = select_instance(
                instances, Job("batch-supervisor-start", {}).for_process(process_id)
            )
            if isinstance(host, SshPowerShellHost) and not host.local:
                launcher, _ = await host.select_job(
                    Job("batch-supervisor-start", {}).for_process(selected["processId"])
                )
                selected = launcher.instance_info
            run_id = uuid.uuid4().hex
            state = {
                "runId": run_id,
                "status": 0,
                "cancelRequested": False,
                "years": selected_years,
                "parameterRules": selected_rules,
                "models": [
                    {"path": path, "status": 0, "phaseTimingsMs": {}} for path in selected_paths
                ],
            }
            if open_timeout_minutes is not None:
                state["openTimeoutMinutes"] = open_timeout_minutes
            import json

            await file_host.batch_create(run_id, json.dumps(state))
            result = await channel_provider().execute(
                Job(
                    "batch-supervisor-start",
                    {
                        "command": "batch-supervisor-start",
                        "runId": run_id,
                        "targetProcessId": selected["processId"],
                    },
                )
            )
            if result.get("success") is False:
                return redact_model_paths(with_error_code({**result, "command": "batch-start"}))
            if result.get("status") == "running" and result.get("jobId"):
                raise ToolError(
                    f"The launch of batch {run_id} is still running in Revit as "
                    f"jobId={result['jobId']}. Check it with revit_jobs(job_id='{result['jobId']}', "
                    f"process_id={selected['processId']}), then call revit_batch_status. "
                    "Do not start the batch again before that."
                )
            if result.get("success") is not True:
                raise ToolError("Supervisor launch failed.")
            return {
                "runId": run_id,
                "acceptedModels": len(selected_paths),
                "responder": result.get("responder"),
                "processId": selected["processId"],
            }
        except ReadOnlyRefusedError as error:
            return refused_response("batch-start", error)
        except TransportUnavailableError as error:
            return redact_model_paths(unavailable("batch-start", str(error)))
        except RevitChannelError as error:
            if isinstance(error, RemoteCommandError) and (
                READ_ONLY_MESSAGE in str(error)
                or "Read-only is on for this Windows user" in str(error)
            ):
                return refusal(
                    "batch-start",
                    READ_ONLY,
                    str(error)
                    if "Read-only is on for this Windows user" in str(error)
                    else READ_ONLY_MESSAGE,
                )
            raise ToolError(redact_model_paths({"error": str(error)})["error"]) from error

    @mcp.tool(
        title="Batch collection status",
        annotations=BATCH_TOOL.model_copy(
            update={
                "title": "Batch collection status",
                "idempotent_hint": True,
            }
        ),
    )
    async def revit_batch_status(run_id: str) -> dict[str, Any]:
        """Read durable run and model status; can record a stopped supervisor in the run's saved state."""
        _deny_by_policy("revit_batch_status")
        try:
            return _public(await _file_host(host_provider()).batch_status(_run_id(run_id)))
        except TransportUnavailableError as error:
            return redact_model_paths(unavailable("batch-status", str(error)))
        except RevitChannelError as error:
            raise ToolError(redact_model_paths({"error": str(error)})["error"]) from error

    @mcp.tool(
        title="Cancel batch collection",
        annotations=BATCH_TOOL.model_copy(update={"title": "Cancel batch collection"}),
    )
    async def revit_batch_cancel(run_id: str) -> dict[str, Any]:
        """Persist cancellation and prevent unstarted models from running."""
        if (gate := policy_gate("revit_batch_cancel", label="batch-cancel")) is not None:
            return gate
        try:
            run_id = _run_id(run_id)
            file_host = _file_host(host_provider())
            await file_host.batch_cancel(run_id)
            return _public(await file_host.batch_status(run_id))
        except ReadOnlyRefusedError as error:
            return refused_response("batch-cancel", error)
        except RevitChannelError as error:
            # File-channel cancellation reports the gate through PowerShell stderr.
            if isinstance(error, RemoteCommandError) and (
                READ_ONLY_MESSAGE in str(error)
                or "Read-only is on for this Windows user" in str(error)
            ):
                return refusal(
                    "batch-cancel",
                    READ_ONLY,
                    str(error)
                    if "Read-only is on for this Windows user" in str(error)
                    else READ_ONLY_MESSAGE,
                )
            raise ToolError(redact_model_paths({"error": str(error)})["error"]) from error

    @mcp.tool(
        title="Fetch batch snapshots",
        annotations=BATCH_TOOL.model_copy(update={"title": "Fetch batch snapshots"}),
    )
    async def revit_batch_fetch(run_id: str, output_dir: str) -> dict[str, Any]:
        """Download completed snapshots to new local files without overwriting."""
        _deny_by_policy("revit_batch_fetch")
        if not isinstance(output_dir, str) or not output_dir.strip():
            raise ToolError("output_dir must be a nonblank local directory.")
        try:
            run_id = _run_id(run_id)
            file_host = _file_host(host_provider())
            state = await file_host.batch_status(run_id)
            models = state.get("models", [])
            if state.get("status") not in (2, 3, 4, "completed", "cancelled", "failed"):
                completed = sum(model.get("status") in (2, "completed") for model in models)
                raise ToolError(
                    f"Batch run is incomplete ({completed} of {len(models)} models completed); "
                    "fetch requires a terminal run."
                )
            names = []
            for model in models:
                if model.get("status") in (2, "completed"):
                    name = model.get("snapshotFile")
                    if not isinstance(name, str) or not re.fullmatch(
                        r"snapshot_[0-9]{4}\.json", name
                    ):
                        raise ToolError(
                            "Completed batch snapshot is missing or invalid in run state."
                        )
                    names.append(name)
            destination = confine_output(output_dir)
            collisions = [name for name in names if (destination / name).exists()]
            if collisions:
                raise ToolError(
                    f"Local batch snapshot already exists: {redact_path(destination / collisions[0])}"
                )
            artifacts = [await file_host.batch_fetch_artifact(run_id, name) for name in names]
            local_paths = [save_batch_artifact(artifact, output_dir) for artifact in artifacts]
            paths_by_name = dict(zip(names, local_paths, strict=True))
            public_models = _public(state)["models"]
            outcomes = []
            for model, public_model in zip(models, public_models, strict=True):
                outcome = {
                    "path": public_model.get("path"),
                    "status": public_model.get("status"),
                    "localPath": paths_by_name[model["snapshotFile"]]
                    if model.get("status") in (2, "completed")
                    and model.get("snapshotFile") in paths_by_name
                    else None,
                }
                for field in ("error", "reason", "dialogs"):
                    if field in public_model and (field == "dialogs" or public_model[field]):
                        outcome[field] = public_model[field]
                outcomes.append(outcome)
            return {
                "runId": run_id,
                "localPaths": local_paths,
                "models": outcomes,
            }
        except (RevitChannelError, ValueError) as error:
            raise ToolError(redact_model_paths({"error": str(error)})["error"]) from error
