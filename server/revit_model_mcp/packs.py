from __future__ import annotations

import asyncio
import io
import json
import re
import time
import uuid
from collections.abc import Awaitable, Callable
from dataclasses import dataclass
from typing import Annotated, Any

from mcp.server.mcpserver.exceptions import ToolError
from mcp.types import ToolAnnotations
from pydantic import Field, model_validator

from revit_model_mcp.actions import ProcessId, redact_model_paths
from revit_model_mcp.http_host import HttpHost
from revit_model_mcp.pack_catalog import (
    PackCatalogError,
    catalog_url,
    download_catalog_pack,
    entry_json,
    fetch_catalog,
    find_entry,
)
from revit_model_mcp.pack_contract import (
    PACK_APPLY,
    PACK_DESCRIBE,
    PACK_EXPORT,
    PACK_REVIEW,
    PACK_RUN_PREPARE,
    PACK_RUN_QUEUE,
    compare_versions,
)
from revit_model_mcp.pack_transfer import (
    ID_PATTERN,
    INPUT_LIMIT,
    PACK_LIMIT,
    PACK_SUFFIX,
    ClosedModel,
    Digest,
    checked_artifact,
    client_path,
    destination_binding,
    directory,
    ensure_exchange_root,
    fetch,
    file_path,
    publish,
    read_snapshot,
    stage,
)
from revit_model_mcp.pipe_host import LocalPipeHost
from revit_model_mcp.policy import policy_gate
from revit_model_mcp.revit_channel import (
    Job,
    RevitChannelError,
    current_client_id,
    select_instance,
    still_running_message,
    with_client_identity,
)

PackId = Annotated[
    str, Field(pattern=r"^[a-z0-9]+(?:-[a-z0-9]+)*\.[a-z0-9]+(?:-[a-z0-9]+)*$", max_length=80)
]
ToolName = Annotated[str, Field(pattern=r"^[a-z][a-z0-9_]{2,47}$")]

PACK_TOOLS = frozenset(
    {
        "revit_export_pack",
        "revit_install_pack",
        "revit_diff_packs",
        "revit_remove_pack",
        "revit_catalog_packs",
    }
)
ToolNames = Annotated[list[ToolName], Field(max_length=100)]
OUTPUT_LIMIT = 100_000_000
CATALOG_INSTALLED_LOOKUPS = 25
CATALOG_LOOKUP_CONCURRENCY = 4
# The describe route only needs a well-formed digest here; the review it returns is discarded unconfirmed.
CATALOG_LOOKUP_BINDING = "0" * 64


class DiffSource(ClosedModel):
    pack_id: PackId | None = None
    file: str | None = None
    sha256: Digest | None = None

    @model_validator(mode="after")
    def one_source(self):
        if (self.pack_id is None and (self.file is None or self.sha256 is None)) or (
            self.pack_id is not None and (self.file is not None or self.sha256 is not None)
        ):
            raise ValueError("Choose pack_id, or file and sha256.")
        return self


class Manifest(ClosedModel):
    id: PackId
    version: str
    minProductVersion: str
    name: str
    publisher: str
    description: str
    revitYears: list[int]
    publisherUrl: str | None = None
    homepage: str | None = None
    support: str | None = None
    licence: str | None = None
    aiInstruction: str | None = None
    icon16: str | None = None
    icon32: str | None = None


@dataclass(frozen=True)
class Target:
    process: int
    generation: tuple[object, object]
    document: str | None = None


@dataclass(frozen=True)
class Confirmation:
    target: Target
    binding: tuple
    review_id: str
    expires: float


Result = dict[str, Any]
Resume = Callable[[Result], Awaitable[Result]]
WAITING = {
    "queued",
    "running",
    "waiting_revit",
    "waiting_dialog",
    "waiting_approval",
    "approval_pending",
}


@dataclass
class Pending:
    caller: str
    target: Target
    resume: Resume
    expires: float
    local_result: Result | None = None
    task: asyncio.Task | None = None


class PackTools:
    def __init__(self, execute, host_provider):
        self.execute = execute
        self.host_provider = host_provider
        self.confirmations: dict[tuple[str, str], Confirmation] = {}
        self.pending: dict[str, Pending] = {}

    @property
    def http(self) -> bool:
        return isinstance(self.host_provider(), HttpHost)

    async def target(self, process_id, document=None) -> Target:
        host = self.host_provider()
        try:
            instances = (
                await host.fallback._discover_instances()
                if isinstance(host, LocalPipeHost)
                else await host.list_revit_instances()
            )
            selected, job = select_instance(
                instances, Job(PACK_REVIEW, {}).for_document(document).for_process(process_id)
            )
        except RevitChannelError as error:
            raise ToolError(redact_model_paths({"error": str(error)})["error"]) from error
        generation = (selected.get("instanceId"), selected.get("startedUtc"))
        if not any(generation):
            raise ToolError(
                "The Revit process generation is unavailable. Refresh revit_list_instances."
            )
        return Target(selected["processId"], generation, job.payload.get("targetDocument"))

    async def send(self, target: Target, route: str, **payload) -> Result:
        return await self.execute(
            Job(route, {"command": route, **payload}, expected_instance=target.generation)
            .for_document(target.document)
            .for_process(target.process),
            120,
            None,
        )

    async def transfer_command(self, target: Target, route: str, **payload) -> Result:
        result = await self.send(target, route, **payload)
        if (running := still_running_message(result)) is not None:
            raise ToolError(running)
        if result.get("success") is not True:
            raise ToolError(result.get("message") or "The managed transfer was refused.")
        return response_data(result)

    def transfer(self, target: Target):
        async def send(route, **payload):
            return await self.transfer_command(target, route, **payload)

        return send

    def _prune(self) -> None:
        now = time.monotonic()
        for cache in (self.confirmations, self.pending):
            for key in list(cache):
                if cache[key].expires <= now:
                    del cache[key]
            while len(cache) >= 128:
                del cache[next(iter(cache))]

    def confirmation(self, token: str, process_id: int | None, binding: tuple) -> Confirmation:
        confirmation = self.confirmations.pop((current_client_id(), token), None)
        if (
            confirmation is None
            or confirmation.expires <= time.monotonic()
            or process_id not in (None, confirmation.target.process)
            or binding != confirmation.binding
        ):
            raise ToolError(
                "The confirmation does not match this request. Review again without a token."
            )
        return confirmation

    async def apply(self, token: str, confirmation: Confirmation, route: str, **extra) -> Result:
        return await self.send(
            confirmation.target, route, reviewId=confirmation.review_id, confirmToken=token, **extra
        )

    async def after(self, result: Result, target: Target, resume: Resume) -> Result:
        data = response_data(result)
        job_id = data.get("jobId") or (
            result.get("jobId") if job_state(result) in WAITING else None
        )
        if isinstance(job_id, str) and re.fullmatch(ID_PATTERN, job_id):
            self._prune()
            self.pending[job_id] = Pending(
                current_client_id(), target, resume, time.monotonic() + 86400
            )
            return {
                **result,
                "jobId": job_id,
                "processId": target.process,
                "message": "Use revit_jobs with this jobId and process_id. Do not resubmit.",
            }
        review = data.get("review")
        if isinstance(review, dict) and review.get("partial") and review.get("reviewArtifact"):
            job_id = uuid.uuid4().hex
            self._prune()
            self.pending[job_id] = Pending(
                current_client_id(), target, resume, time.monotonic() + 600, local_result=result
            )
            return {
                **result,
                "jobId": job_id,
                "processId": target.process,
                "partial": True,
                "data": {key: value for key, value in data.items() if key != "confirmToken"},
                "message": "Retrieve the full review with revit_jobs before requesting confirmation.",
            }
        return await resume(result)

    def job_target(self, job_id: str | None, process_id: int | None = None) -> Target | None:
        pending = self.pending.get(job_id)
        if pending is None or pending.expires <= time.monotonic():
            return None
        if pending.caller != current_client_id() or process_id not in (
            None,
            pending.target.process,
        ):
            raise ToolError("The pack job is not available for this caller and process.")
        return pending.target

    async def finish_job(self, job_id: str | None, result: Result) -> Result:
        if self.job_target(job_id) is None:
            return result
        pending = self.pending[job_id]
        if job_state(result) in WAITING:
            return result
        if pending.task is None:
            pending.task = asyncio.create_task(pending.resume(result))
        return await asyncio.shield(pending.task)

    def local_result(self, job_id: str | None) -> Result | None:
        if self.job_target(job_id) is None:
            return None
        return self.pending[job_id].local_result

    async def review(self, result: Result, target: Target, binding: tuple | None = None) -> Result:
        if result.get("success") is not True:
            return result
        data = response_data(result)
        review = data.get("review")
        if not isinstance(review, dict):
            data.pop("confirmToken", None)
            return result
        if review.get("partial") or review.get("skipped") or review.get("skippedCount"):
            if not isinstance(review.get("reviewArtifact"), dict):
                data.pop("confirmToken", None)
                result["message"] = "Review is incomplete. No confirmation is available."
                return result
            artifact = checked_artifact(review["reviewArtifact"], 100_000_000)
            with io.BytesIO() as stream:
                await fetch(self.transfer(target), artifact, stream)
                stream.seek(0)
                try:
                    full = json.load(stream)
                except (ValueError, RecursionError) as error:
                    raise ToolError("The managed review artifact is not valid JSON.") from error
            if (
                not isinstance(full, dict)
                or any(full.get(key) for key in ("partial", "skipped", "skippedCount"))
                or any(
                    full.get(key) != review.get(key) for key in ("operation", "identity", "status")
                )
            ):
                raise ToolError("The fetched review is incomplete or mismatched. Review again.")
            data["reviewArtifact"] = artifact
            data["review"] = full
        if binding is None:
            data.pop("confirmToken", None)
        elif isinstance(token := data.get("confirmToken"), str):
            review_id = data.get("reviewId")
            if not isinstance(review_id, str) or not review_id:
                raise ToolError("The workstation did not return a valid review identity.")
            self._prune()
            self.confirmations[(current_client_id(), token)] = Confirmation(
                target, binding, review_id, time.monotonic() + 600
            )
            result["message"] = (
                "Show the complete review and obtain an explicit yes before confirming. Installation does not grant run consent."
            )
        result.setdefault("processId", target.process)
        return result

    async def catalog_download(self, pack_id: str) -> tuple[str, str]:
        """Fetch the catalog, download and verify one pack into the exchange folder."""

        def work():
            entry = find_entry(fetch_catalog(), pack_id)
            return download_catalog_pack(entry).name, entry.sha256

        try:
            return await asyncio.to_thread(work)
        except PackCatalogError as error:
            raise ToolError(str(error)) from error
        except OSError as error:
            raise ToolError(
                f"The catalog pack could not be saved to the exchange folder ({type(error).__name__})."
            ) from error

    async def installed_packs(self, pack_ids: list[str], process_id) -> dict[str, tuple]:
        """Best effort: (installed, version) per pack id. Empty when Revit is not reachable."""
        try:
            target = await self.target(process_id)
        except ToolError:
            return {}
        gate = asyncio.Semaphore(CATALOG_LOOKUP_CONCURRENCY)

        async def lookup(pack_id: str):
            async with gate:
                try:
                    result = await self.send(
                        target,
                        PACK_DESCRIBE,
                        destinationName=f"{pack_id}{PACK_SUFFIX}",
                        destinationBinding=CATALOG_LOOKUP_BINDING,
                        packId=pack_id,
                    )
                except (ToolError, RevitChannelError, OSError, TimeoutError):
                    return pack_id, (None, None)
            if result.get("success") is True:
                review = response_data(result).get("review")
                identity = review.get("identity") if isinstance(review, dict) else None
                version = identity.get("version") if isinstance(identity, dict) else None
                return pack_id, (True, version if isinstance(version, str) else None)
            text = f"{result.get('error')} {result.get('message')}".lower()
            return pack_id, ((False, None) if "not installed" in text else (None, None))

        return dict(await asyncio.gather(*(lookup(pack_id) for pack_id in pack_ids)))

    async def catalog(self, query, revit_year, process_id):
        if gate := policy_gate("catalog-packs", mutating=False):
            return gate
        try:
            url = catalog_url()
            entries = await asyncio.to_thread(fetch_catalog, url)
        except PackCatalogError as error:
            raise ToolError(str(error)) from error
        needle = query.strip().casefold() if query else ""
        matches = [
            entry
            for entry in entries
            if (revit_year is None or revit_year in entry.revit_years)
            and (
                not needle
                or any(
                    needle in text.casefold() for text in (entry.id, entry.name, entry.description)
                )
            )
        ]
        installed = await self.installed_packs(
            [entry.id for entry in matches[:CATALOG_INSTALLED_LOOKUPS]], process_id
        )
        rows = []
        for entry in matches:
            is_installed, version = installed.get(entry.id, (None, None))
            if is_installed is None:
                status = "unknown"
            elif not is_installed:
                status = "available"
            elif version is not None and compare_versions(entry.version, version) > 0:
                status = "update-available"
            else:
                status = "installed"
            rows.append(
                {
                    **entry_json(entry),
                    "installed": is_installed,
                    "installedVersion": version,
                    "status": status,
                }
            )
        return {"packs": rows, "total": len(rows), "catalogUrl": url}

    async def install(
        self,
        file,
        sha256,
        process_id,
        allow_downgrade,
        replace_modified,
        token,
        catalog_pack_id=None,
    ):
        if gate := policy_gate("install-pack"):
            return gate
        if catalog_pack_id is None:
            if file is None or sha256 is None:
                raise ToolError("Pass file with sha256, or catalog_pack_id.")
        elif file is not None or sha256 is not None:
            raise ToolError("Pass either file with sha256, or catalog_pack_id, not both.")
        else:
            file, sha256 = await self.catalog_download(catalog_pack_id)
        path = file_path(file, self.http, (PACK_SUFFIX,))
        choices = {}
        if allow_downgrade:
            choices["allowDowngrade"] = True
        if replace_modified:
            choices["replaceModified"] = replace_modified
        binding = ("install", path, sha256, allow_downgrade, tuple(replace_modified or ()))
        confirmation = self.confirmation(token, process_id, binding) if token is not None else None
        target = confirmation.target if confirmation else await self.target(process_id)
        preflight = await self.send(
            target, PACK_REVIEW, operation="install", source={"sha256": sha256}, **choices
        )

        async def load(result):
            transfer_id = capability(result, "transferId")
            if transfer_id is None:
                return result
            await asyncio.to_thread(ensure_exchange_root)
            content = await asyncio.to_thread(read_snapshot, path, sha256, PACK_LIMIT)
            if confirmation:
                applied = await self.apply(token, confirmation, PACK_APPLY)
                return await self.after(applied, target, unchanged)
            artifact = await stage(self.transfer(target), transfer_id, path, sha256, content)
            result = await self.send(
                target, PACK_REVIEW, operation="install", source={"file": artifact}, **choices
            )
            return await self.after(
                result, target, lambda response: self.review(response, target, binding)
            )

        return await self.after(preflight, target, load)

    async def diff(self, before: DiffSource, after: DiffSource, process_id):
        if gate := policy_gate("diff-packs", mutating=False):
            return gate
        target = await self.target(process_id)
        files = {}
        request = {}
        for key, source in (("before", before), ("after", after)):
            if source.pack_id is not None:
                request[key] = {"packId": source.pack_id}
            else:
                files[key] = file_path(source.file, self.http, (PACK_SUFFIX,))
                request[key] = {"sha256": source.sha256}
        result = await self.send(target, PACK_REVIEW, operation="diff", **request)
        if not files:
            return await self.after(result, target, lambda response: self.review(response, target))

        async def load(response):
            transfer_id = capability(response, "transferId")
            if transfer_id is None:
                return response
            await asyncio.to_thread(ensure_exchange_root)
            staged = {}
            for key, path in files.items():
                digest = request[key]["sha256"]
                content = await asyncio.to_thread(read_snapshot, path, digest, PACK_LIMIT)
                if digest not in staged:
                    staged[digest] = await stage(
                        self.transfer(target), transfer_id, path, digest, content
                    )
                request[key] = {"file": staged[digest]}
            response = await self.send(target, PACK_REVIEW, operation="diff", **request)
            return await self.after(response, target, lambda value: self.review(value, target))

        return await self.after(result, target, load)

    async def remove(self, pack_id, process_id, token):
        if gate := policy_gate("remove-pack"):
            return gate
        binding = ("remove", pack_id)
        if token is not None:
            plan = self.confirmation(token, process_id, binding)
            applied = await self.apply(token, plan, PACK_APPLY)
            return await self.after(applied, plan.target, unchanged)
        target = await self.target(process_id)
        result = await self.send(
            target, PACK_REVIEW, operation="remove", source={"packId": pack_id}
        )
        return await self.after(
            result, target, lambda response: self.review(response, target, binding)
        )

    async def export(self, output_path, pack_id, pack, tools, process_id, token):
        if gate := policy_gate("export-pack", mutating=False):
            return gate
        if not (
            (pack_id is not None and pack is None and tools is None)
            or (pack_id is None and pack is not None and tools and len(set(tools)) == len(tools))
        ):
            raise ToolError("Choose pack_id, or pack and a nonempty ordered list of unique tools.")
        path = file_path(output_path, self.http, (PACK_SUFFIX,))
        selection = (
            {"packId": pack_id}
            if pack_id is not None
            else {"pack": pack.model_dump(exclude_none=True), "tools": tools}
        )
        await asyncio.to_thread(ensure_exchange_root)
        with directory(path.parent) as parent:
            destination = destination_binding(path, parent)
        binding = ("export", destination, json.dumps(selection, sort_keys=True))
        if token is not None:
            confirmation = self.confirmation(token, process_id, binding)
            target = confirmation.target
            result = await self.apply(
                token, confirmation, PACK_EXPORT, destinationBinding=destination
            )

            async def deliver(response):
                data = response_data(response)
                if response.get("success") is True and data.get("artifact") is not None:
                    artifact = checked_artifact(data["artifact"], PACK_LIMIT)
                    if artifact["name"] != path.name or artifact["bytes"] == 0:
                        raise ToolError(
                            "The exported artifact does not match the reviewed destination."
                        )
                    with directory(path.parent) as parent:
                        if destination_binding(path, parent) != destination:
                            raise ToolError("The reviewed exchange destination changed.")
                        data["file"] = await publish(self.transfer(target), artifact, path, parent)
                return response

            return await self.after(result, target, deliver)
        target = await self.target(process_id)
        result = await self.send(
            target,
            PACK_DESCRIBE,
            destinationName=path.name,
            destinationBinding=destination,
            **selection,
        )
        return await self.after(
            result, target, lambda response: self.review(response, target, binding)
        )

    async def run(
        self, name, args, dry_run, token, document, process_id, inputs, output_dir, preview_id
    ):
        if gate := policy_gate("run-tool"):
            return gate
        if self.http and (inputs or output_dir is not None):
            raise ToolError("Managed spreadsheet runs require the local or SSH transport.")
        arguments = json.dumps(args, sort_keys=True, allow_nan=False)
        if len(arguments.encode("utf-8")) > 65536:
            raise ToolError("Saved-tool arguments exceed 64 KiB UTF-8.")
        if len(inputs) > 32:
            raise ToolError("A run accepts at most 32 file inputs.")
        files = {
            key: (file_path(value.file, self.http, (".csv", ".xlsx")), value.sha256)
            for key, value in sorted(inputs.items())
        }
        destination = (
            client_path(output_dir, self.http, folder=True) if output_dir is not None else None
        )
        target = await self.target(process_id, document)
        result = await self.send(
            target,
            PACK_RUN_PREPARE,
            name=name,
            argumentsJson=arguments,
            dryRun=dry_run,
            inputFiles=[
                {"inputName": key, "sha256": digest, "extension": path.suffix.lower()}
                for key, (path, digest) in files.items()
            ],
            **({"documentId": target.document} if target.document else {}),
            **({"confirmToken": token} if token is not None else {}),
            **({"previewId": preview_id} if preview_id is not None else {}),
        )

        async def deliver(response):
            data = response_data(response)
            if (
                response.get("success") is not True
                or destination is None
                or not data.get("artifacts")
            ):
                return response
            written = []
            data["files"] = written
            try:
                artifacts = [
                    checked_artifact(artifact, OUTPUT_LIMIT) for artifact in data["artifacts"]
                ]
                if sum(artifact["bytes"] for artifact in artifacts) > OUTPUT_LIMIT:
                    raise ToolError("Managed output exceeds the aggregate size limit.")
                await asyncio.to_thread(ensure_exchange_root)
                with directory(destination) as folder:
                    targets = [destination / artifact["name"] for artifact in artifacts]
                    if len({path.name.casefold() for path in targets}) != len(targets):
                        raise ToolError("The managed result contains duplicate output names.")
                    for path in targets:
                        destination_binding(path, folder)
                    for path, artifact in zip(targets, artifacts, strict=True):
                        written.append(await publish(self.transfer(target), artifact, path, folder))
            except ToolError as error:
                reason = str(error)
                skips = response.setdefault("skipped", [])
                skips.append({"what": "managed output delivery", "reason": reason})
                response["skippedCount"] = max(len(skips), response.get("skippedCount", 0) + 1)
                response["partial"] = True
                data["fileDeliveryError"] = reason
            return response

        async def queue(response):
            preparation_id = capability(response, "preparationId")
            transfer_id = capability(response, "transferId")
            if preparation_id is None or (files and transfer_id is None):
                return response
            if files:
                await asyncio.to_thread(ensure_exchange_root)
            remaining = INPUT_LIMIT
            staged = []
            for key, (path, digest) in files.items():
                content = await asyncio.to_thread(read_snapshot, path, digest, remaining)
                remaining -= len(content)
                artifact = await stage(
                    self.transfer(target), transfer_id, path, digest, content, key
                )
                staged.append({"inputName": key, "file": artifact})
            queued = await self.send(
                target, PACK_RUN_QUEUE, preparationId=preparation_id, inputFiles=staged
            )
            return await self.after(queued, target, deliver)

        return await self.after(result, target, queue)


async def unchanged(result: Result) -> Result:
    return result


def job_state(response: Result) -> str | None:
    if response.get("partial") is True and response.get("data") == "waiting_approval":
        return "waiting_approval"
    data = response_data(response)
    return (
        response.get("state") or response.get("status") or data.get("state") or data.get("status")
    )


def response_data(response: Result) -> Result:
    data = response.get("data")
    return data if isinstance(data, dict) else {}


def capability(response: Result, name: str) -> str | None:
    value = response_data(response).get(name) if response.get("success") is True else None
    if value is not None and (not isinstance(value, str) or not re.fullmatch(ID_PATTERN, value)):
        raise ToolError("The workstation returned an invalid transfer capability.")
    return value


def register_packs(mcp, execute, host_provider) -> PackTools:
    service = PackTools(execute, host_provider)

    def register(title: str, *, read_only=False, destructive=False):
        def decorate(function):
            return mcp.tool(
                title=title,
                annotations=ToolAnnotations(
                    title=title,
                    readOnlyHint=read_only,
                    destructiveHint=destructive,
                    idempotentHint=read_only,
                ),
            )(with_client_identity(function))

        return decorate

    @register("Save Tool Pack")
    async def revit_export_pack(
        output_path: str,
        pack_id: PackId | None = None,
        pack: Manifest | None = None,
        tools: ToolNames | None = None,
        process_id: ProcessId = None,
        confirm_token: str | None = None,
    ) -> Result:
        """Save ordered tools or an installed pack to a new local .mcptools.json file on the client machine. Existing destination files are refused. confirm_token: shown review and explicit yes. revit_jobs recovers jobId."""
        return await service.export(output_path, pack_id, pack, tools, process_id, confirm_token)

    @register("Install Pack", destructive=True)
    async def revit_install_pack(
        file: str | None = None,
        sha256: Digest | None = None,
        process_id: ProcessId = None,
        allow_downgrade: bool = False,
        replace_modified: ToolNames | None = None,
        confirm_token: str | None = None,
        catalog_pack_id: PackId | None = None,
    ) -> Result:
        """Review pack install from a pack file in ~/Documents/Model MCP/Packs (or REVIT_MCP_EXCHANGE_ROOT) by name and sha256, or from the catalog by catalog_pack_id. confirm_token: shown full review and explicit yes. revit_jobs recovers jobId."""
        return await service.install(
            file,
            sha256,
            process_id,
            allow_downgrade,
            replace_modified,
            confirm_token,
            catalog_pack_id,
        )

    @register("List Catalog Packs", read_only=True)
    async def revit_catalog_packs(
        query: str | None = None,
        revit_year: int | None = None,
        process_id: ProcessId = None,
    ) -> Result:
        """List packs in the online pack catalog, not Revit categories. Installed state comes from Revit for the first 25 matches."""
        return await service.catalog(query, revit_year, process_id)

    @register("Compare Packs", read_only=True)
    async def revit_diff_packs(
        before: DiffSource, after: DiffSource, process_id: ProcessId = None
    ) -> Result:
        """Diff installed packs or client files with SHA-256. revit_jobs recovers jobId."""
        return await service.diff(before, after, process_id)

    @register("Remove Pack", destructive=True)
    async def revit_remove_pack(
        pack_id: PackId, process_id: ProcessId = None, confirm_token: str | None = None
    ) -> Result:
        """Review removal and retained edits. confirm_token requires a shown review and explicit yes. No Undo. revit_jobs recovers jobId."""
        return await service.remove(pack_id, process_id, confirm_token)

    return service
