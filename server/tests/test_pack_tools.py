from __future__ import annotations

import asyncio
import base64
import hashlib
import io
import json
from pathlib import Path
from types import SimpleNamespace

import pytest
from mcp.server import MCPServer
from mcp.server.mcpserver.exceptions import ToolError
from pydantic import ValidationError

from revit_model_mcp import packs
from revit_model_mcp.actions import register_actions
from revit_model_mcp.http_host import HttpHost
from revit_model_mcp.pack_transfer import (
    CHUNK_BYTES,
    EXCHANGE_ROOT,
    InputFile,
    client_path,
    directory,
    ensure_exchange_root,
    publish,
    read_snapshot,
)
from revit_model_mcp.revit_channel import current_client_id, revit_client_identity

TRANSFER = "1" * 32
ARTIFACT = "2" * 32
JOB = "3" * 32
IDENTITY = {"id": "office.pack", "version": "1.0.0", "fingerprint": "4" * 64}
FILE = "tools.mcptools.json"


def digest(data):
    return hashlib.sha256(data).hexdigest()


def artifact(data, name=FILE):
    return {"name": name, "sha256": digest(data), "bytes": len(data), "artifactId": ARTIFACT}


def ok(**data):
    # Completed control replies also carry a top-level jobId.
    return {"success": True, "jobId": "5" * 32, "data": data}


def review(operation="install", **extra):
    return ok(
        review={"operation": operation, "status": "review", "identity": IDENTITY, **extra},
        reviewId="review",
        confirmToken="token",
    )


@pytest.fixture
def exchange(tmp_path, monkeypatch):
    root = tmp_path.resolve()
    monkeypatch.setenv(EXCHANGE_ROOT, str(root))
    monkeypatch.delenv("PROGRAMDATA", raising=False)
    return root


class Bridge:
    def __init__(self, handler):
        self.handler = handler
        self.calls = []
        self.service = packs.PackTools(self.execute, lambda: self)

    async def list_revit_instances(self):
        return [{"processId": 44, "instanceId": "generation", "startedUtc": "started"}]

    async def execute(self, job, timeout, document):
        assert job.expected_instance == ("generation", "started")
        assert job.payload["targetProcessId"] == 44
        self.calls.append((job.command, job.payload))
        return self.handler(job.command, job.payload)


def test_read_only_and_policy_refuse_before_client_access(exchange, monkeypatch):
    def blocked(*_):
        pytest.fail("Source file access before workstation grant")

    monkeypatch.setattr(packs, "read_snapshot", blocked)
    monkeypatch.setattr(packs, "ensure_exchange_root", blocked)
    refusal = {"success": False, "errorCode": "read_only"}
    bridge = Bridge(lambda _, __: refusal)
    assert (
        asyncio.run(bridge.service.install(FILE, digest(b"data"), None, False, [], None)) == refusal
    )
    assert asyncio.run(bridge.service.remove("office.pack", None, None)) == refusal
    inputs = {"table": InputFile(file="input.csv", sha256=digest(b"x"))}
    assert (
        asyncio.run(bridge.service.run("test", {}, True, None, None, None, inputs, None, None))
        == refusal
    )
    assert [route for route, _ in bridge.calls] == [
        "pack-review",
        "pack-review",
        "pack-run-prepare",
    ]
    assert bridge.calls[0][1]["source"] == {"sha256": digest(b"data")}


def install_bridge(content):
    def handle(route, payload):
        if route == "pack-stage":
            assert payload["transferId"] == TRANSFER
            assert base64.b64decode(payload["data"], validate=True) == content
            assert payload["offset"] == 0 and payload["sha256"] == digest(content)
            return ok(status="staged", artifact=artifact(content))
        if route == "pack-apply":
            assert payload["reviewId"] == "review" and payload["confirmToken"] == "token"
            return ok(receipt={"identity": IDENTITY}, status="installed")
        if "sha256" in payload["source"]:
            return ok(transferId=TRANSFER)
        assert payload["source"] == {"file": artifact(content)}
        return review()

    return Bridge(handle)


def test_install_binds_exact_review_and_consumes_once(exchange):
    content = b"test pack"
    (exchange / FILE).write_bytes(content)
    bridge = install_bridge(content)
    service = bridge.service
    outcome = asyncio.run(service.install(FILE, digest(content), 44, False, [], None))
    assert outcome["data"]["review"]["identity"] == IDENTITY
    applied = asyncio.run(service.install(FILE, digest(content), None, False, [], "token"))
    assert applied["data"]["receipt"]["identity"] == IDENTITY
    assert [route for route, _ in bridge.calls] == [
        "pack-review",
        "pack-stage",
        "pack-review",
        "pack-review",
        "pack-apply",
    ]
    with pytest.raises(ToolError, match="does not match"):
        asyncio.run(service.install(FILE, digest(content), 44, False, [], "token"))


@pytest.mark.parametrize(
    "change", ["caller", "process", "path", "digest", "contents", "downgrade", "members"]
)
def test_changed_install_confirmation_refuses_before_apply(exchange, change):
    content = b"test pack"
    path = exchange / FILE
    path.write_bytes(content)
    bridge = install_bridge(content)
    caller = SimpleNamespace()
    with revit_client_identity(caller):
        asyncio.run(bridge.service.install(FILE, digest(content), 44, False, [], None))
    if change == "contents":
        path.write_bytes(b"tampered pack")
    confirm_args = (
        "new.mcptools.json" if change == "path" else FILE,
        digest(b"another file") if change == "digest" else digest(content),
        99 if change == "process" else 44,
        change == "downgrade",
        ["member"] if change == "members" else [],
        "token",
    )
    with revit_client_identity(SimpleNamespace() if change == "caller" else caller):
        with pytest.raises(ToolError, match="does not match"):
            asyncio.run(bridge.service.install(*confirm_args))
    assert all(route != "pack-apply" for route, _ in bridge.calls)


def test_export_binds_destination_and_publishes_only_after_confirm(exchange):
    content = b"exact exported bytes" * 20_000
    receipt = artifact(content)

    def handle(route, request):
        if route == "pack-describe":
            assert request["destinationName"] == FILE
            assert request["packId"] == IDENTITY["id"]
            assert str(exchange) not in str(request)
            return review("export")
        if route == "pack-export":
            assert request["destinationBinding"] == bridge.calls[0][1]["destinationBinding"]
            return ok(artifact=receipt, receipt={"identity": IDENTITY})
        assert route == "pack-fetch"
        offset = request["offset"]
        return ok(
            status="ok",
            artifact=receipt,
            data=base64.b64encode(content[offset : offset + CHUNK_BYTES]).decode(),
        )

    bridge = Bridge(handle)
    service = bridge.service
    result = asyncio.run(service.export(FILE, IDENTITY["id"], None, None, None, None))
    assert list(exchange.iterdir()) == []
    assert result["data"]["confirmToken"] == "token"
    applied = asyncio.run(service.export(FILE, IDENTITY["id"], None, None, None, "token"))
    assert applied["data"]["file"] == {key: receipt[key] for key in ("name", "sha256", "bytes")}
    assert (exchange / FILE).read_bytes() == content
    with pytest.raises(ToolError, match="already exists"):
        asyncio.run(service.export(FILE, IDENTITY["id"], None, None, None, None))


def test_export_refuses_changed_destination(exchange):
    bridge = Bridge(
        lambda route, _: review("export") if route == "pack-describe" else pytest.fail(route)
    )
    asyncio.run(bridge.service.export(FILE, IDENTITY["id"], None, None, None, None))
    with pytest.raises(ToolError, match="does not match"):
        asyncio.run(
            bridge.service.export("other.mcptools.json", IDENTITY["id"], None, None, None, "token")
        )
    assert not list(exchange.iterdir())


@pytest.mark.parametrize("failure", ["digest", "race"])
def test_publication_failure_has_no_partial_file(exchange, failure):
    path = exchange / FILE
    content = b"validated bytes"
    receipt = artifact(content)

    async def send(*_, **__):
        if failure == "race":
            path.write_bytes(b"somebody else's file")
        chunk = content if failure == "race" else b"X" * len(content)
        return {"status": "ok", "data": base64.b64encode(chunk).decode(), "artifact": receipt}

    with (
        directory(exchange) as folder,
        pytest.raises(ToolError, match="already exists|receipt SHA-256"),
    ):
        asyncio.run(publish(send, receipt, path, folder))
    if failure == "race":
        assert list(exchange.iterdir()) == [path]
        assert path.read_bytes() == b"somebody else's file"
    else:
        assert not list(exchange.iterdir())


def test_exchange_refuses_escape_symlink_device_and_large_input(exchange):
    path = exchange / FILE
    path.write_bytes(b"bounded")
    assert read_snapshot(client_path(FILE, True), digest(b"bounded"), 7) == b"bounded"
    with pytest.raises(ToolError, match="size limit"):
        read_snapshot(path, digest(b"bounded"), 6)
    with pytest.raises(ToolError, match="safe basename"):
        client_path(str(path), True)
    for unsafe in ("../outside.mcptools.json", "NUL.json", "pack.json:hidden", "//host/UNC"):
        with pytest.raises(ToolError, match="Put the pack file in this folder"):
            client_path(unsafe, False)
    try:
        link = exchange / "link.mcptools.json"
        link.symlink_to(path)
    except OSError as error:
        pytest.skip(f"Symlink creation is unavailable: {error}")
    with pytest.raises(ToolError, match="unsafe"):
        read_snapshot(link, digest(b"bounded"), 7)


def test_default_exchange_root_created_on_first_use(exchange, monkeypatch):
    monkeypatch.delenv(EXCHANGE_ROOT)
    monkeypatch.setattr(Path, "home", classmethod(lambda _: exchange))
    path = client_path(FILE, False)
    assert path == exchange / "Documents" / "Model MCP" / "Packs" / FILE
    assert not path.parent.exists()
    ensure_exchange_root()
    assert path.parent.is_dir() and not path.exists()


def test_managed_run_waits_for_consent_and_resumes_once(exchange, monkeypatch):
    content = b"a,b\n1,2\n"
    (exchange / "input.csv").write_bytes(content)
    inputs = {"table": InputFile(file="input.csv", sha256=digest(content))}

    def handle(route, payload):
        if route == "pack-run-prepare":
            assert payload["previewId"] == "preview"
            assert payload["inputFiles"] == [
                {"inputName": "table", "sha256": digest(content), "extension": ".csv"}
            ]
            assert "input.csv" not in str(payload)
            return ok(status="waiting_approval", jobId=JOB)
        if route == "pack-stage":
            assert payload["inputName"] == "table"
            return ok(status="staged", artifact=artifact(content, "input.csv"))
        assert route == "pack-run-queue"
        return ok(status="queued", jobId="6" * 32)

    bridge = Bridge(handle)
    service = bridge.service
    result = asyncio.run(
        service.run("test", {}, False, "run-token", None, None, inputs, None, "preview")
    )
    assert result["jobId"] == JOB and "revit_jobs" in result["message"]
    assert len(bridge.calls) == 1
    with revit_client_identity(SimpleNamespace()), pytest.raises(ToolError, match="not available"):
        service.job_target(JOB)

    async def finish():
        ready = ok(status="ready", preparationId=ARTIFACT, transferId=TRANSFER)
        results = await asyncio.gather(
            service.finish_job(JOB, ready), service.finish_job(JOB, ready)
        )
        assert results[0] == results[1]
        assert results[0]["jobId"] == "6" * 32

    asyncio.run(finish())
    assert [route for route, _ in bridge.calls] == [
        "pack-run-prepare",
        "pack-stage",
        "pack-run-queue",
    ]


@pytest.mark.parametrize("delivery_fails", [True, False])
def test_run_tool_delivers_large_output_or_reports_partial(exchange, monkeypatch, delivery_fails):
    descriptor = {
        "name": "doors.xlsx",
        "sha256": digest(b""),
        "bytes": 60_000_000,
        "artifactId": ARTIFACT,
    }
    existing_skip = {"what": "element", "reason": "Missing Mark."}
    completed = ok(artifacts=[descriptor])

    if delivery_fails:
        completed.update(skipped=[existing_skip], skippedCount=3)

    def handle(route, payload):
        if route == "pack-run-prepare":
            return ok(preparationId=TRANSFER)
        assert route == "pack-run-queue"
        return completed

    published = []

    async def publish_output(send, artifact, path, folder):
        assert path == exchange / descriptor["name"]
        published.append(artifact)
        if delivery_fails:
            raise ToolError("Cannot publish workbook.")
        return {key: artifact[key] for key in ("name", "sha256", "bytes")}

    monkeypatch.setattr(packs, "publish", publish_output)
    bridge = Bridge(handle)
    server = MCPServer("pack-run-delivery-test")
    register_actions(server, bridge.execute, lambda: bridge, bridge.service)
    result = asyncio.run(
        server.call_tool(
            "revit_run_tool", {"name": "test", "args": {}, "output_dir": str(exchange)}
        )
    ).structured_content

    assert published == [descriptor]
    assert result["success"] is True
    if delivery_fails:
        assert result["partial"] is True
        assert result["skippedCount"] == 4
        assert result["skipped"] == [
            existing_skip,
            {"what": "managed output delivery", "reason": "Cannot publish workbook."},
        ]
        assert result["data"]["fileDeliveryError"] == "Cannot publish workbook."
        assert result["data"]["files"] == []
    else:
        assert not result.get("partial")
        assert result["data"]["files"][0]["bytes"] == 60_000_000


def test_pack_sources_are_closed_and_never_coerce():
    for value in (
        {"pack_id": "office.pack", "file": FILE, "sha256": digest(b"file")},
        {"file": FILE},
        {"pack_id": "office.pack", "file": None},
        {"pack_id": "office.pack", "path": FILE},
        {"file": FILE, "sha256": 5},
    ):
        with pytest.raises(ValidationError):
            packs.DiffSource.model_validate(value)


def test_http_managed_spreadsheet_refuses_before_file_or_bridge(exchange, monkeypatch):
    bridge = Bridge(lambda *_: pytest.fail("Managed HTTP request reached the workstation"))
    monkeypatch.setattr(packs.PackTools, "http", property(lambda _: True))
    inputs = {"table": InputFile(file="input.csv", sha256=digest(b"x"))}
    with pytest.raises(ToolError, match="require the local or SSH"):
        asyncio.run(bridge.service.run("test", {}, True, None, None, None, inputs, None, None))


def test_partial_review_exposes_confirmation_only_after_scoped_artifact_fetch(exchange):
    full = {"operation": "remove", "status": "review", "identity": IDENTITY, "members": []}
    content = json.dumps(full).encode()
    descriptor = artifact(content, "review.json")

    def handle(route, payload):
        if route == "pack-review":
            return review("remove", partial=True, skippedCount=1, reviewArtifact=descriptor)
        assert route == "pack-fetch" and payload["artifactId"] == ARTIFACT
        return ok(status="ok", artifact=descriptor, data=base64.b64encode(content).decode())

    bridge = Bridge(handle)
    client = SimpleNamespace()
    with revit_client_identity(client):
        partial = asyncio.run(bridge.service.remove("office.pack", 44, None))
        assert partial["partial"] is True and "confirmToken" not in partial["data"]
    assert [route for route, _ in bridge.calls] == ["pack-review"]
    job = partial["jobId"]
    with revit_client_identity(SimpleNamespace()):
        with pytest.raises(ToolError, match="not available"):
            bridge.service.local_result(job)
    with revit_client_identity(client):
        complete = asyncio.run(bridge.service.finish_job(job, bridge.service.local_result(job)))
    assert complete["data"]["review"] == full
    assert complete["data"]["confirmToken"] == "token"


def test_http_job_poll_and_cancel_send_the_same_authenticated_caller():
    host = HttpHost("https://revit.example", "token")
    host._verified_token = host.token
    requests = []
    non_pack = {"command": "query-elements", "success": True, "data": []}

    def open_request(request, timeout):
        requests.append(request)
        body = {"result": non_pack} if request.get_method() == "GET" else {"cancelled": True}
        stream = io.BytesIO(json.dumps(body).encode())
        stream.status = 200
        stream.headers = {}
        return stream

    host._opener = SimpleNamespace(open=open_request)
    with revit_client_identity(SimpleNamespace()):
        assert asyncio.run(host.fetch_job(JOB)) == non_pack
        assert asyncio.run(host.cancel_job(JOB)) == {"cancelled": True}
        identifier = current_client_id()
    assert [request.selector for request in requests] == [f"/jobs/{JOB}", f"/jobs/{JOB}/cancel"]
    assert [request.get_header("X-model-mcp-client-id") for request in requests] == [identifier] * 2
    assert [request.get_header("Authorization") for request in requests] == ["Bearer token"] * 2


def test_client_identity_is_stable_across_per_request_sessions_of_one_connection():
    connection, other = SimpleNamespace(), SimpleNamespace()
    ids = []
    for holder in (connection, connection, other):
        with revit_client_identity(SimpleNamespace(_connection=holder)):
            ids.append(current_client_id())
    assert ids[0] == ids[1]
    assert ids[2] != ids[0]
