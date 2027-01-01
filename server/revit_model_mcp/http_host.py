from __future__ import annotations

import asyncio
import base64
import copy
import hashlib
import hmac
import http.client
import ipaddress
import json
import os
import socket
import tempfile
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import replace
from pathlib import Path
from typing import Any

from revit_model_mcp.artifact_download import confine_output
from revit_model_mcp.policy import POLICY_REFUSAL_PREFIX
from revit_model_mcp.revit_channel import (
    ImageUnavailableError,
    Job,
    JobPickupStatus,
    PolicyRefusedError,
    ReadOnlyRefusedError,
    ResponseParseError,
    ResponseTimeoutError,
    ResultExpiredError,
    RevitChannel,
    RevitChannelError,
    SubmissionRefusedError,
    TransportUnavailableError,
    _progress_reporter,
    current_client_id,
    is_active_document_selector,
    load_answer,
    matches_document,
    resolve_document_selector,
    select_instance,
    still_running_message,
)


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


class HttpUnavailableError(TransportUnavailableError):
    transport = "HTTP"


def _is_job_submission_path(path: str) -> bool:
    route = path.split("?")[0]
    return route == "/jobs" or (route.startswith("/jobs/") and route.endswith("/cancel"))


MAX_HTTP_RESPONSE_BYTES = 64 * 1024 * 1024
_TAILSCALE = ipaddress.ip_network("100.64.0.0/10")
_IPV6_ULA = ipaddress.ip_network("fc00::/7")
_IPV4_DOCS = (
    ipaddress.ip_network("192.0.2.0/24"),
    ipaddress.ip_network("198.51.100.0/24"),
    ipaddress.ip_network("203.0.113.0/24"),
)


def _plaintext_allowed(hostname: str) -> bool:
    if os.environ.get("REVIT_MCP_ALLOW_INSECURE_HTTP") == "1":
        return True
    if hostname.lower() == "localhost":
        return True
    try:
        address = ipaddress.ip_address(hostname)
    except ValueError:
        return False
    return (
        address.is_loopback
        or (address.version == 6 and address in _IPV6_ULA)
        or address.is_link_local
        or (
            address.version == 4
            and (
                address in _TAILSCALE
                or (address.is_private and not any(address in n for n in _IPV4_DOCS))
            )
        )
    )


class HttpHost:
    def __init__(self, host: str, token: str | None = None) -> None:
        parsed = urllib.parse.urlsplit(host)
        if (
            parsed.scheme not in {"http", "https"}
            or not parsed.hostname
            or parsed.username is not None
            or parsed.password is not None
            or parsed.query
            or parsed.fragment
        ):
            raise ValueError(
                "HTTP host must be an http:// or https:// URL without credentials, query or fragment."
            )
        if parsed.scheme == "http" and not _plaintext_allowed(parsed.hostname):
            raise ValueError(
                "Plain http:// is allowed only for loopback, private or Tailscale addresses. "
                "Use https:// or set REVIT_MCP_ALLOW_INSECURE_HTTP=1."
            )
        self.host = host.rstrip("/")
        self.token = os.environ.get("REVIT_MCP_TOKEN", "") if token is None else token
        self._opener = urllib.request.build_opener(_NoRedirect)
        self._job_id: str | None = None
        self._response: str | None = None
        self._payload: dict[str, Any] = {}
        # Shared with the copies made by select_job: the image URL needs the original request.
        self._image_requests: dict[str, dict[str, Any]] = {}
        self._identity: dict[str, Any] | None = None
        self._verified_token: str | None = None

    async def health(self) -> dict[str, Any]:
        self._verified_token = None
        token = self.token
        nonce = os.urandom(32) if token else None
        headers = (
            {"X-RevitMcp-Nonce": base64.urlsafe_b64encode(nonce).rstrip(b"=").decode("ascii")}
            if nonce is not None
            else None
        )
        _, body, response_headers = await self._request(
            "GET", "/health", authenticated=False, extra_headers=headers, proof_probe=True
        )
        if nonce is not None:
            expected = base64.urlsafe_b64encode(
                hmac.new(
                    token.encode("utf-8"), b"revit-model-mcp/health/v1\n" + nonce, hashlib.sha256
                ).digest()
            ).rstrip(b"=")
            actual = response_headers.get("X-RevitMcp-Proof", "").encode("utf-8")
            if not hmac.compare_digest(actual, expected):
                raise RevitChannelError(
                    "The HTTP endpoint did not prove the add-in token. "
                    "Update the add-in, or another process may be using the port. "
                    "Check that REVIT_MCP_TOKEN or --token matches the workstation settings.json."
                )
            self._verified_token = token
        if not token:
            raise RevitChannelError(
                "Set REVIT_MCP_TOKEN or --token to the token in the workstation settings.json."
            )
        _, body, _ = await self._request("GET", "/health")
        result = self._json(body)
        if result.get("ok") is not True or not isinstance(result.get("processId"), int):
            raise ResponseParseError("Invalid Revit health response.")
        if nonce is not None:
            self._verified_token = token
        return result

    @property
    def instance_info(self) -> dict[str, Any]:
        return self._identity or {}

    async def list_revit_instances(self, document: str | None = None) -> list[dict[str, object]]:
        status = await self.health()
        name = status.get("documentName", "")
        instance = {
            **status,
            "documentTitle": name,
            "documentPath": "",
            "windowTitle": "",
            "pluginResponding": True,
        }
        document = resolve_document_selector([instance], document)
        return [instance] if not document or matches_document(instance, document) else []

    async def select_job(self, job: Job) -> tuple[HttpHost, Job]:
        # Health advertises only the active title, not the open documents or their IDs.
        # Resolve the document in the add-in after selecting the configured endpoint.
        endpoint_job = replace(job, payload={**job.payload, "targetDocument": None})
        instance, endpoint_job = select_instance(await self.list_revit_instances(), endpoint_job)
        document = job.payload.get("targetDocument")
        if is_active_document_selector(document) and job.payload.get("fetchJobId"):
            # Existing jobs are addressed by ID. Document discovery would queue behind the job.
            if resolve_document_selector([instance], document) is None:
                job = endpoint_job
        elif is_active_document_selector(document):
            progress_token = _progress_reporter.set(None)
            try:
                documents = await RevitChannel(self).execute(
                    Job("documents", {"command": "documents", "includeLinked": True}).for_process(
                        instance["processId"]
                    )
                )
            finally:
                _progress_reporter.reset(progress_token)
            if (running := still_running_message(documents)) is not None:
                raise RevitChannelError(running)
            if not isinstance(documents.get("data"), list) or documents.get("partial"):
                raise ResponseParseError("Could not resolve the selector against open documents.")
            instance = {**instance, "documentTitle": "", "documents": documents["data"]}
            _, job = select_instance([instance], job)
        selected = copy.copy(self)
        selected._verified_token = None
        selected._identity = instance
        return selected, job.for_process(instance["processId"])

    async def fetch_job(self, job_id: str) -> dict[str, Any]:
        _, body, _ = await self._request("GET", "/jobs/" + urllib.parse.quote(job_id, safe=""))
        envelope = self._json(body)
        result = envelope.get("result")
        if isinstance(result, str):
            result = load_answer(result)
        if isinstance(result, dict):
            if result.get("command") == "export-view":
                # finish_job downloads the image of a fetched result from here.
                self._job_id = job_id
                self._response = json.dumps(result)
                self._payload = self._image_requests.get(job_id, {})
            return result
        return {
            "command": "jobs",
            "success": True,
            "partial": True,
            "message": "Command accepted and running.",
            "data": {"state": envelope.get("state")},
        }

    async def cancel_job(self, job_id: str) -> dict[str, Any]:
        _, body, _ = await self._request(
            "POST",
            "/jobs/" + urllib.parse.quote(job_id, safe="") + "/cancel",
            json.dumps({"command": "jobs"}).encode("utf-8"),
        )
        return self._json(body)

    async def prepare_job(self, name: str, content: str, command: str) -> set[str]:
        self._verified_token = None
        if self._identity is not None:
            status = await self.health()
            if any(
                status.get(key) != self._identity.get(key) for key in ("processId", "startedUtc")
            ):
                raise RevitChannelError(
                    "The configured HTTP endpoint identity changed before submission. Retry discovery."
                )
        self._job_id = None
        self._response = None
        self._payload = json.loads(content)
        if command == "export-view":
            self._image_requests[self._payload["jobId"]] = {
                key: self._payload[key]
                for key in ("view", "pixelSize", "targetDocument")
                if key in self._payload
            }
        status, body, headers = await self._request(
            "POST", "/jobs?timeout=0", content.encode("utf-8")
        )
        self._job_id = headers.get("X-Revit-Job-Id")
        if status == 202:
            self._job_id = self._pending_id(body)
        elif status == 200:
            self._response = self._completed_result(body)
        else:
            raise ResponseParseError(f"Unexpected job submission status: {status}.")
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
        loop = asyncio.get_running_loop()
        deadline = loop.time() + timeout_seconds
        while self._response is None:
            remaining = deadline - loop.time()
            if remaining <= 0:
                raise ResponseTimeoutError(
                    f"Revit job {self._job_id} has no result after {timeout_seconds:g} s. "
                    f"Fetch it at {self.host}/jobs/{self._job_id}. It may still execute; "
                    "inspect the result before retrying an action."
                )
            if self._job_id is None:
                raise ResponseParseError("The HTTP response did not contain a job id.")
            status, body, _ = await self._request(
                "GET",
                "/jobs/" + urllib.parse.quote(self._job_id, safe=""),
                timeout=min(10, remaining),
            )
            if status == 200:
                self._response = self._completed_result(body)
                break
            if status != 202:
                raise ResponseParseError(f"Unexpected job result status: {status}.")
            await asyncio.sleep(min(0.25, max(0, deadline - loop.time())))
        return self._job_id or "completed"

    async def finish_job(
        self,
        response_name: str,
        cleanup_names: list[str],
        download_artifact: bool,
        output_path: str | None,
    ) -> tuple[str, str | None]:
        if self._response is None:
            raise ResponseParseError("The HTTP job has no completed response.")
        response = self._json(self._response.encode("utf-8"))
        local_path = None
        if download_artifact and response.get("success") is True:
            if self._job_id is None:
                raise ResponseParseError("The image response did not contain X-Revit-Job-Id.")
            if "view" not in self._payload:
                raise ImageUnavailableError(
                    "Over HTTP, only the server process that started the export can download its "
                    "image. Export the view again."
                )
            view = urllib.parse.quote(self._payload["view"], safe="")
            query = {"pixel": self._payload.get("pixelSize", 1600), "jobId": self._job_id}
            if "targetDocument" in self._payload:
                query["document"] = self._payload["targetDocument"]
            status, image, headers = await self._request(
                "GET", f"/views/{view}/image?{urllib.parse.urlencode(query)}", timeout=130
            )
            if (
                status != 200
                or headers.get_content_type() != "image/png"
                or not image.startswith(b"\x89PNG\r\n\x1a\n")
            ):
                raise ResponseParseError("The Revit endpoint did not return a PNG image.")
            name = response.get("data", {}).get("fileName")
            if not isinstance(name, str) or not name or Path(name).name != name or "\\" in name:
                raise ResponseParseError("The image response contains an unsafe file name.")
            target = (
                confine_output(output_path)
                if output_path
                else Path(tempfile.mkdtemp(prefix="revit-view-")) / name
            )
            target.parent.mkdir(parents=True, exist_ok=True)
            try:
                with target.open("xb") as output:
                    output.write(image)
            except FileExistsError as error:
                raise RevitChannelError(f"Local file already exists: {target}") from error
            local_path = str(target)
        return self._response, local_path

    async def delete_files(self, names: list[str]) -> None:
        # Server results remain available for 24 hours, including after client timeouts.
        return

    @staticmethod
    def _json(body: bytes) -> dict[str, Any]:
        try:
            value = load_answer(body)
        except (ValueError, UnicodeError) as error:
            raise ResponseParseError("The Revit endpoint returned invalid JSON.") from error
        if not isinstance(value, dict):
            raise ResponseParseError("The Revit endpoint must return a JSON object.")
        return value

    @classmethod
    def _pending_id(cls, body: bytes) -> str:
        job_id = cls._json(body).get("jobId")
        if not isinstance(job_id, str) or not job_id:
            raise ResponseParseError("The pending HTTP response did not contain a job id.")
        return job_id

    @classmethod
    def _completed_result(cls, body: bytes) -> str:
        envelope = cls._json(body)
        result = envelope.get("result")
        if isinstance(result, dict):
            return json.dumps(result, ensure_ascii=False)
        if not isinstance(result, str):
            raise ResponseParseError("The completed HTTP job has no JSON result.")
        return result

    async def _request(
        self,
        method: str,
        path: str,
        body: bytes | None = None,
        timeout: float = 10,
        authenticated: bool = True,
        extra_headers: dict[str, str] | None = None,
        proof_probe: bool = False,
    ):
        headers = {"Accept": "application/json, image/png"}
        if path.startswith("/jobs/") and (method == "GET" or path.endswith("/cancel")):
            headers["X-Model-MCP-Client-Id"] = current_client_id()
        if extra_headers is not None:
            headers.update(extra_headers)
        if body is not None:
            headers["Content-Type"] = "application/json"
        if authenticated:
            if not self.token or any(
                ord(character) < 32 or ord(character) == 127 for character in self.token
            ):
                raise RevitChannelError(
                    "Set REVIT_MCP_TOKEN or --token to the token in the workstation settings.json."
                )
            if self._verified_token != self.token:
                await self.health()
            if self._verified_token != self.token:
                raise RevitChannelError("The HTTP endpoint token proof is no longer current.")
            headers["Authorization"] = "Bearer " + self.token
        request = urllib.request.Request(
            self.host + path, data=body, headers=headers, method=method
        )

        def send():
            try:
                with self._opener.open(request, timeout=timeout) as response:
                    data = response.read(MAX_HTTP_RESPONSE_BYTES + 1)
                    if len(data) > MAX_HTTP_RESPONSE_BYTES:
                        raise RevitChannelError(
                            f"HTTP response exceeds {MAX_HTTP_RESPONSE_BYTES} bytes."
                        )
                    return response.status, data, response.headers
            except urllib.error.HTTPError as error:
                if proof_probe and error.code == 401:
                    try:
                        return error.code, error.read(), error.headers
                    finally:
                        error.close()
                submission = method == "POST" and _is_job_submission_path(path)
                refused = submission and error.code in {400, 401, 403, 408, 413, 415, 429, 503}
                rule_text = None
                if error.code in {400, 403, 415}:
                    try:
                        text = json.loads(error.read(65536)).get("error")
                    except (OSError, ValueError, AttributeError):
                        text = None
                    if text in {
                        "Host header is not allowed.",
                        "Origin header is not allowed.",
                        "Content-Type must be application/json.",
                    }:
                        rule_text = text
                    elif isinstance(text, str) and (
                        text.startswith(POLICY_REFUSAL_PREFIX) or text.startswith("Read-only is ")
                    ):
                        policy_text = text
                    else:
                        policy_text = None
                else:
                    policy_text = None
                error.close()
                if rule_text is not None:
                    failure = (SubmissionRefusedError if submission else RevitChannelError)(
                        "Revit rejected the HTTP request: " + rule_text
                    )
                    if submission:
                        failure.before_send = True
                    raise failure from None
                if policy_text is not None:
                    if policy_text.startswith("Read-only is on for this Windows user"):
                        raise ReadOnlyRefusedError(policy_text) from None
                    raise PolicyRefusedError(policy_text) from None
                if error.code == 401:
                    self._verified_token = None
                if error.code == 410 and not submission:
                    raise ResultExpiredError(
                        "The Revit result expired or was evicted and is no longer available. "
                        "Do not retry polling this job. If it was an action, inspect the model before resubmitting."
                    ) from None
                messages = {
                    408: "Revit timed out waiting for the request body; retry the request.",
                    413: "The job is larger than the 1 MiB limit.",
                    503: "Revit endpoint returned HTTP 503: HTTP.sys has no working listener for this URL. On the Revit machine run revit_ping over the local transport (it shows httpListener), and check netsh http show urlacl and netsh http show servicestate; see docs/transport.md.",
                    401: "Revit rejected the bearer token. Check REVIT_MCP_TOKEN or --token against the workstation settings.json.",
                    403: "Revit denied this request. Actions are refused while the workstation is in read-only mode.",
                    429: "Revit job queue is full for this client; retry after a short wait.",
                    404: "Revit job or endpoint not found; check the job ID.",
                }
                error_type = (
                    ReadOnlyRefusedError
                    if error.code == 403 and submission
                    else HttpUnavailableError
                    if error.code == 503
                    else SubmissionRefusedError
                    if refused
                    else RevitChannelError
                )
                failure = error_type(
                    messages.get(error.code, f"Revit endpoint returned HTTP {error.code}.")
                )
                if refused:
                    failure.before_send = True
                raise failure from None
            except (
                TimeoutError,
                urllib.error.URLError,
                OSError,
                http.client.HTTPException,
            ) as error:
                self._verified_token = None
                if isinstance(error, TimeoutError) or isinstance(
                    getattr(error, "reason", None), TimeoutError
                ):
                    # A job that is being polled was accepted, so its wait ended like any other.
                    polling = method == "GET" and path.startswith("/jobs/")
                    raise (ResponseTimeoutError if polling else RevitChannelError)(
                        f"Revit HTTP request timed out at {self.host}; "
                        f"jobId={self._job_id or self._payload.get('jobId', 'unknown')}. "
                        "A submitted job may still execute; "
                        "inspect the model before retrying an action."
                    ) from None
                unavailable = HttpUnavailableError(
                    f"Revit endpoint not reachable at {self.host}: is Revit running with the add-in, "
                    "and is the port reachable from this machine?"
                    " If the add-in log says HTTP is disabled or failed, revit_ping over the local transport shows the reason in httpListener."
                )
                reason = getattr(error, "reason", error)
                unavailable.before_send = isinstance(
                    reason, (ConnectionRefusedError, socket.gaierror)
                )
                raise unavailable from None

        return await asyncio.to_thread(send)
