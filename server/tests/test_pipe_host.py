from __future__ import annotations

import asyncio
import ctypes
import json
import sys
from concurrent.futures import ThreadPoolExecutor
from ctypes import wintypes
from datetime import datetime, timezone
from pathlib import Path
from types import ModuleType
from typing import Any
from unittest.mock import AsyncMock, MagicMock

import pytest

from revit_model_mcp import package_version, pipe_host
from revit_model_mcp.pipe_host import (
    PIPE_PROTOCOL,
    LocalPipeHost,
    PipeDisconnectedError,
    PipeJobHost,
)
from revit_model_mcp.revit_channel import (
    CLIENT_ID,
    ImageUnavailableError,
    Job,
    ResultExpiredError,
    RevitChannel,
    RevitChannelError,
    _client_id,
    _is_unfinished,
)

PID = 4242
INSTANCE_ID = "0f8fad5bd9cb469fa16570867728950e"


def mock_windows_pipe(monkeypatch, server_pid: int | None):
    pipe = MagicMock()
    windows_utils = ModuleType("asyncio.windows_utils")
    windows_utils.PipeHandle = MagicMock(return_value=pipe)
    monkeypatch.setitem(sys.modules, "asyncio.windows_utils", windows_utils)
    kernel32 = MagicMock()
    kernel32.CreateFileW.return_value = 123
    if server_pid is None:
        del kernel32.GetNamedPipeServerProcessId
    else:

        def get_server_pid(_handle, result):
            ctypes.cast(result, ctypes.POINTER(wintypes.ULONG)).contents.value = server_pid
            return True

        kernel32.GetNamedPipeServerProcessId.side_effect = get_server_pid
    monkeypatch.setattr(
        pipe_host.ctypes, "WinDLL", lambda *_args, **_kwargs: kernel32, raising=False
    )
    return kernel32, pipe


def test_windows_pipe_rejects_different_server_process(monkeypatch) -> None:
    kernel32, pipe = mock_windows_pipe(monkeypatch, PID + 1)

    try:
        pipe_host._open_verified_pipe(PID, pipe_host.pipe_address(PID))
    except PipeDisconnectedError as error:
        assert "does not match selected process" in str(error)
    else:
        raise AssertionError("The pipe from another process was accepted.")

    kernel32.GetNamedPipeServerProcessId.assert_called_once()
    pipe.close.assert_called_once()


def test_windows_pipe_accepts_matching_server_process_with_identification_qos(monkeypatch) -> None:
    kernel32, pipe = mock_windows_pipe(monkeypatch, PID)

    opened = pipe_host._open_verified_pipe(PID, pipe_host.pipe_address(PID))

    assert opened is pipe
    pipe.close.assert_not_called()
    assert (
        kernel32.CreateFileW.call_args.args[5]
        & (pipe_host.SECURITY_SQOS_PRESENT | pipe_host.SECURITY_IDENTIFICATION)
        == pipe_host.SECURITY_SQOS_PRESENT | pipe_host.SECURITY_IDENTIFICATION
    )


def test_windows_pipe_rejects_unavailable_server_process_check(monkeypatch) -> None:
    _, pipe = mock_windows_pipe(monkeypatch, None)

    try:
        pipe_host._open_verified_pipe(PID, pipe_host.pipe_address(PID))
    except PipeDisconnectedError as error:
        assert "Update Windows or use the file channel" in str(error)
    else:
        raise AssertionError("The pipe was accepted without a process check.")

    pipe.close.assert_called_once()


def write_heartbeat(directory: Path, protocols: list[str] | None) -> None:
    status: dict[str, Any] = {
        "processId": PID,
        "revitVersion": "2026",
        "documentTitle": "SampleModel",
        "documentPath": r"C:\Models\SampleModel.rvt",
        "updatedUtc": datetime.now(timezone.utc).isoformat(),
        "fileChannelVersion": 2,
        "startedUtc": "2026-09-24T00:00:00Z",
        "addinVersion": package_version(),
        "protocolVersion": 1,
        "commands": ["ping", "document-info"],
    }
    if protocols is not None:
        status.update(
            discoveryVersion=3,
            instanceId=INSTANCE_ID,
            pipeName=f"RevitModelMcp.{PID}",
            protocols=protocols,
            documents=[
                {
                    "title": "SampleModel",
                    "path": r"C:\Models\SampleModel.rvt",
                    "isActive": True,
                    "isFamilyDocument": False,
                }
            ],
        )
    (directory / f"instance_{PID}.json").write_text(json.dumps(status), encoding="utf-8")


class FakeRevit:
    """Loopback TCP stand-in for the add-in pipe: the same newline-delimited pipe/1 messages."""

    commands = ["ping", "document-info"]

    def __init__(
        self,
        drop_after_submit: int = 0,
        close_after_result: bool = False,
        drop_before_submitted_reply: bool = False,
    ) -> None:
        self.drop_after_submit = drop_after_submit
        self.close_after_result = close_after_result
        self.drop_before_submitted_reply = drop_before_submitted_reply
        self.received: list[tuple[int, dict[str, Any]]] = []
        self.jobs: dict[str, dict[str, Any]] = {}
        self.hold = False
        self.data: dict[str, Any] | None = None
        self.expired: set[str] = set()
        self.connections = 0
        self.port = 0
        self._server: asyncio.Server | None = None

    async def __aenter__(self) -> FakeRevit:
        self._server = await asyncio.start_server(self._handle, "127.0.0.1", 0)
        self.port = self._server.sockets[0].getsockname()[1]
        return self

    async def __aexit__(self, *_: object) -> None:
        assert self._server is not None
        self._server.close()

    async def connect(self, process_id: int):
        assert process_id == PID
        return await asyncio.open_connection("127.0.0.1", self.port)

    def messages(self, connection: int) -> list[str]:
        return [message["type"] for number, message in self.received if number == connection]

    @staticmethod
    def result(job: dict[str, Any]) -> dict[str, Any]:
        return {
            "command": job["command"],
            "success": True,
            "data": {"status": "ok"},
            "correlationId": job["correlationId"],
            "elapsedMs": 1,
        }

    async def _handle(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        self.connections += 1
        number = self.connections

        async def send(message: dict[str, Any]) -> None:
            writer.write((json.dumps(message) + "\n").encode("utf-8"))
            await writer.drain()

        try:
            while line := await reader.readline():
                message = json.loads(line)
                self.received.append((number, message))
                kind = message["type"]
                if kind == "hello":
                    await send(
                        {
                            "type": "hello",
                            "id": message["id"],
                            "protocol": PIPE_PROTOCOL,
                            "instanceId": INSTANCE_ID,
                            "pid": PID,
                            "revitVersion": "2026",
                            "addinVersion": package_version(),
                            "protocolVersion": 1,
                            "commands": self.commands,
                            "documents": [],
                        }
                    )
                elif kind == "submit":
                    job = message["job"]
                    self.jobs[job["jobId"]] = job
                    if self.drop_before_submitted_reply:
                        self.drop_before_submitted_reply = False
                        return
                    await send(
                        {
                            "type": "submitted",
                            "id": message["id"],
                            "jobId": job["jobId"],
                            "state": "queued",
                            "position": 1,
                        }
                    )
                    if self.drop_after_submit:
                        self.drop_after_submit -= 1
                        return
                    await send({"type": "job", "jobId": job["jobId"], "state": "running"})
                    if self.hold:
                        continue
                    await send(
                        {
                            "type": "job",
                            "jobId": job["jobId"],
                            "state": "done",
                            "result": self.result(job),
                        }
                    )
                    if self.close_after_result:
                        return
                elif kind == "status":
                    if message["jobId"] in self.expired:
                        await send(
                            {
                                "type": "error",
                                "id": message["id"],
                                "error": "expired",
                                "message": "The result of this job expired.",
                            }
                        )
                        continue
                    job = self.jobs.get(message["jobId"])
                    if job is None:
                        await send(
                            {
                                "type": "error",
                                "id": message["id"],
                                "error": "not_found",
                                "jobId": message["jobId"],
                                "message": "Job not found or expired.",
                            }
                        )
                        continue
                    if self.hold:
                        await send(
                            {
                                "type": "status",
                                "id": message["id"],
                                "jobId": job["jobId"],
                                "state": "running",
                            }
                        )
                        continue
                    await send(
                        {
                            "type": "status",
                            "id": message["id"],
                            "jobId": job["jobId"],
                            "state": "done",
                            "position": 0,
                            "result": {
                                **self.result(job),
                                **({"data": self.data} if self.data is not None else {}),
                            },
                        }
                    )
        finally:
            writer.close()


def test_pipe_is_selected_when_the_heartbeat_advertises_it(tmp_path: Path) -> None:
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])
    fallback = AsyncMock()

    async def scenario() -> None:
        async with FakeRevit() as revit:
            host = LocalPipeHost(fallback, revit.connect, tmp_path)
            selected, job = await host.select_job(Job.ping())
            assert isinstance(selected, PipeJobHost)
            assert job.payload["targetProcessId"] == PID
            assert selected.instance_info["addinVersion"] == package_version()
            assert selected.instance_info["commands"] == ["ping", "document-info"]
            instances = await host.list_revit_instances()
            assert instances[0]["pluginResponding"] is True
            assert instances[0]["documents"][0]["isActive"] is True
            assert instances[0]["protocolVersion"] == 1
            await host.aclose()

    asyncio.run(scenario())
    fallback.select_job.assert_not_awaited()
    fallback.list_revit_instances.assert_not_awaited()


def test_file_channel_is_used_when_pipe_is_not_advertised(tmp_path: Path) -> None:
    write_heartbeat(tmp_path, None)
    fallback = AsyncMock()
    fallback.select_job.return_value = ("file-host", Job.ping())
    connector = AsyncMock()

    selected, _ = asyncio.run(LocalPipeHost(fallback, connector, tmp_path).select_job(Job.ping()))

    assert selected == "file-host"
    connector.assert_not_awaited()


def test_file_channel_is_used_when_the_advertised_pipe_is_unreachable(tmp_path: Path) -> None:
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])
    fallback = AsyncMock()
    fallback.select_job.return_value = ("file-host", Job.ping())
    connector = AsyncMock(side_effect=PipeDisconnectedError("pipe not found"))

    selected, _ = asyncio.run(LocalPipeHost(fallback, connector, tmp_path).select_job(Job.ping()))

    assert selected == "file-host"
    connector.assert_awaited_once_with(PID)


def test_hello_submit_and_pushed_result(tmp_path: Path) -> None:
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])

    async def scenario() -> tuple[dict[str, Any], FakeRevit]:
        async with FakeRevit() as revit:
            host = LocalPipeHost(AsyncMock(), revit.connect, tmp_path)
            result = await RevitChannel(host).execute(Job.ping(), timeout_seconds=5)
            await host.aclose()
            return result, revit

    result, revit = asyncio.run(scenario())

    assert result["success"] is True
    assert revit.messages(1) == ["hello", "submit"]
    hello = revit.received[0][1]
    assert hello["protocol"] == PIPE_PROTOCOL
    assert hello["clientId"] == CLIENT_ID
    job = revit.received[1][1]["job"]
    assert job["command"] == "ping"
    assert job["clientId"] == CLIENT_ID
    assert job["targetProcessId"] == PID
    assert result["correlationId"] == job["correlationId"]


@pytest.mark.parametrize("command", ["save-document", "close-document"])
def test_required_document_error_on_local_pipe(tmp_path, monkeypatch, command):
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])
    monkeypatch.setattr(
        "revit_model_mcp.revit_channel._request_journal_directory", lambda: tmp_path
    )

    class DocumentActionRevit(FakeRevit):
        commands = [command]

        @staticmethod
        def result(job):
            return {
                "command": job["command"],
                "success": False,
                "error": "document is required.",
                "message": "document is required.",
                "correlationId": job["correlationId"],
            }

    async def scenario():
        async with DocumentActionRevit() as revit:
            fallback = AsyncMock()
            fallback._discover_instances.return_value = [
                {"processId": PID, "instanceId": INSTANCE_ID, "protocols": [PIPE_PROTOCOL]}
            ]
            host = LocalPipeHost(fallback, revit.connect, tmp_path)
            try:
                job = Job(command, {"command": command}).for_document(" AcTiVe ")
                result = await RevitChannel(host).execute(job)
            finally:
                await host.aclose()
            assert "targetDocument" not in next(iter(revit.jobs.values()))
            expected = (
                'This tool requires an exact document. "active" is accepted only when document may '
                "be omitted. Call revit_documents and pass the document ID."
            )
            assert result["error"] == result["message"] == expected

    asyncio.run(scenario())


def test_pipe_answer_with_broken_unicode_stays_complete(tmp_path: Path) -> None:
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])

    class BrokenTextRevit(FakeRevit):
        @staticmethod
        def result(job):
            return {**FakeRevit.result(job), "data": {"cut": "\ud800", "pair": "\U0001f600"}}

    async def scenario() -> None:
        async with BrokenTextRevit() as revit:
            host = LocalPipeHost(AsyncMock(), revit.connect, tmp_path)
            result = await RevitChannel(host).execute(Job.ping())
            await host.aclose()
        assert result["data"] == {"cut": "\ufffd", "pair": "\U0001f600"}

    asyncio.run(scenario())


def test_reconnects_after_the_pipe_closes(tmp_path: Path) -> None:
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])

    async def scenario() -> FakeRevit:
        async with FakeRevit(close_after_result=True) as revit:
            host = LocalPipeHost(AsyncMock(), revit.connect, tmp_path)
            channel = RevitChannel(host)
            for _ in range(2):
                result = await channel.execute(Job.ping(), timeout_seconds=5)
                assert result["success"] is True
            await host.aclose()
            return revit

    revit = asyncio.run(scenario())

    assert revit.connections == 2
    assert revit.messages(1) == ["hello", "submit"]
    assert revit.messages(2)[0] == "hello"
    assert revit.messages(2)[-1] == "submit"


def test_running_job_resumes_through_status_after_disconnect(tmp_path: Path) -> None:
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])

    async def scenario() -> tuple[dict[str, Any], FakeRevit]:
        async with FakeRevit(drop_after_submit=1) as revit:
            host = LocalPipeHost(AsyncMock(), revit.connect, tmp_path)
            result = await RevitChannel(host).execute(Job.ping(), timeout_seconds=5)
            await host.aclose()
            return result, revit

    result, revit = asyncio.run(scenario())

    assert result["success"] is True
    assert revit.messages(2) == ["hello", "status"]
    # A status inside a normal wait hands out no receipt.
    assert "keep" not in revit.received[-1][1]
    submitted = revit.received[1][1]["job"]["jobId"]
    assert revit.received[-1][1]["jobId"] == submitted


def test_lost_submit_reply_resumes_instead_of_reporting_duplicate_job_id(tmp_path: Path) -> None:
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])

    async def scenario() -> tuple[dict[str, Any], FakeRevit]:
        async with FakeRevit(drop_before_submitted_reply=True) as revit:
            host = LocalPipeHost(AsyncMock(), revit.connect, tmp_path)
            result = await RevitChannel(host).execute(Job.ping(), timeout_seconds=5)
            await host.aclose()
            return result, revit

    result, revit = asyncio.run(scenario())

    assert result["success"] is True
    assert revit.messages(1) == ["hello", "submit"]
    assert revit.messages(2) == ["hello", "status"]
    submitted = revit.received[1][1]["job"]["jobId"]
    assert revit.received[-1][1]["jobId"] == submitted


def test_action_result_can_be_fetched_by_new_server_connection(tmp_path: Path) -> None:
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])

    async def scenario():
        async with FakeRevit() as revit:
            job_id = "a" * 32
            job = {"command": "export", "jobId": job_id, "correlationId": "old-request"}
            revit.jobs[job_id] = job
            host = LocalPipeHost(AsyncMock(), revit.connect, tmp_path)
            result = await RevitChannel(host).execute(
                Job(
                    "jobs",
                    {
                        "command": "jobs",
                        "fetchJobId": job_id,
                        "waitSeconds": 0,
                    },
                )
            )
            await host.aclose()
            assert result == {**FakeRevit.result(job), "processId": PID, "revitVersion": "2026"}
            assert revit.messages(1) == ["hello", "status"]

    asyncio.run(scenario())


def test_pipe_cancel_job_uses_existing_cancel_protocol():
    async def scenario():
        connection = AsyncMock()
        connection.request.return_value = {"type": "cancel", "cancelled": True}
        parent = AsyncMock()
        parent.connection.return_value = connection
        host = PipeJobHost(parent, {"processId": PID}, connection)
        assert (await host.cancel_job("a" * 32))["cancelled"] is True
        connection.request.assert_awaited_once_with({"type": "cancel", "jobId": "a" * 32})

    asyncio.run(scenario())


def test_local_heartbeat_preserves_http_listener_status(tmp_path, monkeypatch):
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])
    path = tmp_path / f"instance_{PID}.json"
    status = json.loads(path.read_text(encoding="utf-8"))
    status.update(httpPort=53110, httpState="failed", httpReason="Access denied.")
    path.write_text(json.dumps(status), encoding="utf-8")
    monkeypatch.setenv("REVIT_MCP_CHANNEL_DIR", str(tmp_path))
    instance = LocalPipeHost().heartbeats()[0]
    assert instance["httpPort"] == 53110
    assert instance["httpState"] == "failed"
    assert instance["httpReason"] == "Access denied."


def _clock(monkeypatch) -> list[float]:
    now = [1000.0]
    monkeypatch.setattr(pipe_host.time, "monotonic", lambda: now[0])
    return now


def test_heartbeats_are_cached_within_the_ttl_and_reread_after_it(tmp_path, monkeypatch):
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])
    now = _clock(monkeypatch)
    host = LocalPipeHost(AsyncMock(), AsyncMock(), tmp_path)
    first = host.heartbeats()
    (tmp_path / f"instance_{PID}.json").unlink()
    now[0] += pipe_host.HEARTBEAT_CACHE_SECONDS / 2
    assert host.heartbeats() == first
    first[0]["pluginResponding"] = True  # callers mutate their copy
    assert host.heartbeats()[0]["pluginResponding"] is False
    now[0] += pipe_host.HEARTBEAT_CACHE_SECONDS
    assert host.heartbeats() == []


def test_heartbeats_force_refresh_bypasses_the_cache(tmp_path, monkeypatch):
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])
    _clock(monkeypatch)
    host = LocalPipeHost(AsyncMock(), AsyncMock(), tmp_path)
    assert host.heartbeats()
    (tmp_path / f"instance_{PID}.json").unlink()
    assert host.heartbeats()
    assert host.heartbeats(force_refresh=True) == []


def test_pipe_error_invalidates_the_heartbeat_cache(tmp_path, monkeypatch):
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])
    _clock(monkeypatch)
    fallback = AsyncMock()
    fallback.select_job.return_value = ("file-host", Job.ping())
    connector = AsyncMock(side_effect=PipeDisconnectedError("pipe not found"))
    host = LocalPipeHost(fallback, connector, tmp_path)

    assert asyncio.run(host.select_job(Job.ping()))[0] == "file-host"
    (tmp_path / f"instance_{PID}.json").unlink()
    assert host.heartbeats() == []


def test_pipe_read_only_action_returns_refusal_and_read_raises():
    import pytest

    from revit_model_mcp.revit_channel import ReadOnlyRefusedError

    async def check():
        connection = MagicMock()
        connection.request = AsyncMock(return_value={"type": "error", "error": "read_only"})
        parent = MagicMock()
        parent.connection = AsyncMock(return_value=connection)
        remote = PipeJobHost(parent, {"processId": PID}, connection)
        connection.hello = {"addinVersion": package_version(), "commands": ["select", "ping"]}
        parent.select_job = AsyncMock(side_effect=lambda job: (remote, job))
        assert await RevitChannel(remote).execute(Job("select", {"command": "select"})) == {
            "success": False,
            "command": "select",
            "error": "read-only mode",
            "errorCode": "read_only",
            "processId": PID,
        }
        with pytest.raises(ReadOnlyRefusedError, match="workstation is in read-only mode"):
            await RevitChannel(remote).execute(Job.ping())
        for method in (remote.fetch_job, remote.cancel_job):
            with pytest.raises(ReadOnlyRefusedError, match="workstation is in read-only mode"):
                await method("a" * 32)

    asyncio.run(check())


def test_pipe_read_only_cancel_returns_refusal():
    async def check():
        connection = MagicMock()
        connection.request = AsyncMock(return_value={"type": "error", "error": "read_only"})
        parent = MagicMock()
        parent.connection = AsyncMock(return_value=connection)
        remote = PipeJobHost(parent, {"processId": PID}, connection)
        connection.hello = {"addinVersion": package_version(), "commands": ["jobs", "ping"]}
        parent.select_job = AsyncMock(side_effect=lambda job: (remote, job))
        job = Job("jobs", {"command": "jobs", "fetchJobId": "a" * 32, "requestCancellation": True})
        assert await RevitChannel(remote).execute(job) == {
            "success": False,
            "command": "jobs",
            "error": "read-only mode",
            "errorCode": "read_only",
            "processId": PID,
        }

    asyncio.run(check())


def test_pipe_move_failure_keeps_source_image(tmp_path):
    async def scenario():
        parent = MagicMock()
        parent.root = tmp_path
        host = PipeJobHost(parent, {"processId": PID}, AsyncMock())
        directory = tmp_path / "instances" / str(PID)
        directory.mkdir(parents=True)
        source = directory / "view.png"
        source.write_bytes(b"png")
        target = tmp_path / "existing.png"
        target.write_bytes(b"original")
        host._result = json.dumps({"success": True, "data": {"fileName": "view.png"}})
        try:
            await host.finish_job("", [], True, str(target))
        except Exception as error:
            assert "already exists" in str(error)
        else:
            raise AssertionError("finish_job must fail for an existing destination")
        assert [path.name for path in directory.iterdir()] == ["view.png"]
        assert source.read_bytes() == b"png"
        assert target.read_bytes() == b"original"

    asyncio.run(scenario())


def test_pipe_policy_read_only_and_denial_keep_the_organization_text():
    import pytest

    from revit_model_mcp.revit_channel import PolicyRefusedError, RevitChannelError

    text = "Blocked by organization policy: the workstation is read-only."
    denied = "Blocked by organization policy: the tool 'select' is denied."

    async def check():
        connection = MagicMock()
        parent = MagicMock()
        parent.connection = AsyncMock(return_value=connection)
        remote = PipeJobHost(parent, {"processId": PID}, connection)
        connection.hello = {"addinVersion": package_version(), "commands": ["select", "ping"]}
        parent.select_job = AsyncMock(side_effect=lambda job: (remote, job))
        connection.request = AsyncMock(
            return_value={"type": "error", "error": "read_only", "message": text}
        )
        assert await RevitChannel(remote).execute(Job("select", {"command": "select"})) == {
            "success": False,
            "command": "select",
            "error": text,
            "errorCode": "policy_blocked",
            "processId": PID,
        }
        with pytest.raises(PolicyRefusedError, match="Blocked by organization policy"):
            await remote.fetch_job("a" * 32)
        connection.request = AsyncMock(
            return_value={"type": "error", "error": "policy_blocked", "message": denied}
        )
        with pytest.raises(RevitChannelError, match="the tool 'select' is denied") as error:
            await remote.cancel_job("a" * 32)
        assert "Revit rejected the pipe request" not in str(error.value)

    asyncio.run(check())


def test_pipe_forwards_intermediate_progress_and_resolves_only_terminal():
    from revit_model_mcp.revit_channel import ProgressReporter, _progress_reporter

    async def check():
        reader = asyncio.StreamReader()
        writer = MagicMock()
        connection = pipe_host.PipeConnection(reader, writer)
        reporter = ProgressReporter()
        reporter.observe = AsyncMock()
        token = _progress_reporter.set(reporter)
        try:
            future = connection.watch("job")
        finally:
            _progress_reporter.reset(token)
        intermediate = {
            "type": "job",
            "jobId": "job",
            "state": "running",
            "progress": {"steps": {"completed": 1, "total": 2}},
        }
        reader.feed_data((json.dumps(intermediate) + "\n").encode())
        await asyncio.sleep(0)
        await asyncio.sleep(0)
        assert not future.done()
        reporter.observe.assert_awaited_once_with(intermediate)
        terminal = {"type": "job", "jobId": "job", "state": "done", "result": {"success": True}}
        reader.feed_data((json.dumps(terminal) + "\n").encode())
        assert await asyncio.wait_for(future, 1) == terminal
        await connection.aclose()

    asyncio.run(check())


def test_lock_refusal_preserves_metadata_and_policy_source():
    from revit_model_mcp.revit_channel import refused_response

    messages = [
        (
            "Read-only is on for this Windows user (set from chat at 2026-10-22T12:00:00Z). Turn it off with the Model MCP ribbon button or by asking the assistant.",
            "read_only",
        ),
        ("Read-only is enforced by workstation policy; ask your administrator.", "policy_blocked"),
    ]
    for message, code in messages:
        error = pipe_host._refusal_error({"error": "read_only", "message": message})
        result = refused_response("delete", error)
        assert result["error"] == message
        assert result["errorCode"] == code


def test_action_pipe_disconnect_before_send_does_not_claim_acceptance():
    async def scenario():
        error = PipeDisconnectedError("Closed before submission.")
        error.before_send = True
        connection = MagicMock()
        connection.request = AsyncMock(side_effect=error)
        parent = MagicMock()
        parent.connection = AsyncMock()
        host = PipeJobHost(parent, {}, connection)
        job_id = "d" * 32
        try:
            await host.prepare_job("request.tmp", json.dumps({"jobId": job_id}), "select")
        except PipeDisconnectedError as failure:
            assert failure.before_send is True
        else:
            raise AssertionError("The disconnected pipe accepted a request.")
        parent.connection.assert_not_awaited()
        connection.request.assert_awaited_once()
        connection.forget.assert_called_once_with(job_id)

    asyncio.run(scenario())


def _save_job() -> Job:
    return Job(
        "save-document",
        {"command": "save-document", "targetDocument": "SampleModel"},
    )


def _jobs(job_id: str) -> Job:
    return Job("jobs", {"command": "jobs", "fetchJobId": job_id, "waitSeconds": 0})


def _reconnected(revit: FakeRevit, root: Path) -> RevitChannel:
    """A new server process: no routes, no connections and its own client ID."""
    host = LocalPipeHost(AsyncMock(), revit.connect, root)
    host.fallback._discover_instances.side_effect = host.heartbeats
    return RevitChannel(host)


@pytest.mark.parametrize("has_output_path", [False, True])
def test_export_view_that_outlives_its_wait_is_finished_by_revit_jobs(tmp_path, has_output_path):
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])
    source = tmp_path / "instances" / str(PID) / "view.png"
    target = tmp_path / "out" / "plan.png"

    async def scenario():
        async with FakeRevit() as revit:
            revit.commands = ["export-view", "jobs/persisted"]
            revit.hold = True
            first = _reconnected(revit, tmp_path)
            receipt = await first.execute(
                Job.export_view("Plan", output_path=str(target) if has_output_path else None),
                timeout_seconds=1,
            )
            assert receipt["status"] == "running"
            assert "may already have changed" not in receipt["message"]
            assert "confirmToken" not in receipt["message"]
            job_id = receipt["jobId"]

            revit.hold = False
            source.parent.mkdir(parents=True)
            source.write_bytes(b"png")
            revit.data = {"fileName": "view.png", "width": 1600}
            second = _reconnected(revit, tmp_path)
            # The server that started the export still knows the requested path.
            reader = first if has_output_path else second
            token = _client_id.set("b" * 32)
            try:
                result = await reader.execute(_jobs(job_id))
                repeated = await reader.execute(_jobs(job_id))
                other = await _reconnected(revit, tmp_path).execute(_jobs(job_id))
            finally:
                _client_id.reset(token)
            return result, repeated, other, revit

    result, repeated, other, revit = asyncio.run(scenario())

    saved = Path(result["data"]["localPath"])
    assert saved.read_bytes() == b"png"
    if has_output_path:
        assert saved == target
    assert not source.exists()
    assert repeated["data"]["localPath"] == str(saved)
    assert "localPath" not in other["data"]
    assert other["partial"] is True
    assert "already taken" in other["skipped"][0]["reason"]
    assert [message["type"] for _, message in revit.received].count("submit") == 1


def test_occupied_output_path_keeps_the_image_for_a_later_poll(tmp_path):
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])
    source = tmp_path / "instances" / str(PID) / "view.png"
    target = tmp_path / "plan.png"

    async def scenario():
        async with FakeRevit() as revit:
            revit.commands = ["export-view"]
            revit.hold = True
            channel = _reconnected(revit, tmp_path)
            receipt = await channel.execute(
                Job.export_view("Plan", output_path=str(target)), timeout_seconds=1
            )
            revit.hold = False
            source.parent.mkdir(parents=True)
            source.write_bytes(b"png")
            revit.data = {"fileName": "view.png"}
            target.write_bytes(b"other")
            with pytest.raises(RevitChannelError, match="stays in Revit"):
                await channel.execute(_jobs(receipt["jobId"]))
            assert source.read_bytes() == b"png"
            target.unlink()
            return await channel.execute(_jobs(receipt["jobId"]))

    assert asyncio.run(scenario())["data"]["localPath"] == str(target)
    assert target.read_bytes() == b"png"


def test_save_that_outlives_its_wait_returns_a_running_receipt(tmp_path):
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])

    async def scenario():
        async with FakeRevit() as revit:
            revit.commands = ["save-document"]
            revit.hold = True
            result = await _reconnected(revit, tmp_path).execute(_save_job(), timeout_seconds=1)
            return result, revit

    result, revit = asyncio.run(scenario())
    assert result["status"] == "running"
    assert result["jobId"] == revit.received[1][1]["job"]["jobId"]
    assert "may already have changed the model" in result["message"]
    assert "confirmToken" in result["message"]
    assert revit.messages(1) == ["hello", "submit", "status"]
    # Without this the add-in cancels a queued read when this server process exits.
    assert revit.received[-1][1]["keep"] is True


def test_confirmation_request_is_fetched_through_revit_jobs(tmp_path):
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])

    async def scenario():
        async with FakeRevit() as revit:
            revit.commands = ["save-document"]
            revit.hold = True
            channel = _reconnected(revit, tmp_path)
            receipt = await channel.execute(_save_job(), timeout_seconds=1)
            revit.hold = False
            revit.data = {"needsConfirmation": True, "confirmToken": "token-1"}
            return await _reconnected(revit, tmp_path).execute(_jobs(receipt["jobId"]))

    result = asyncio.run(scenario())
    assert result["command"] == "save-document"
    assert result["data"]["confirmToken"] == "token-1"


def test_expired_pipe_job_is_reported_as_expired(tmp_path):
    write_heartbeat(tmp_path, [PIPE_PROTOCOL, "file/2"])

    async def scenario():
        async with FakeRevit() as revit:
            revit.expired.add("a" * 32)
            with pytest.raises(ResultExpiredError, match="expired"):
                await _reconnected(revit, tmp_path).execute(_jobs("a" * 32))

    asyncio.run(scenario())


def _image_host(root: Path) -> PipeJobHost:
    parent = MagicMock()
    parent.root = root
    host = PipeJobHost(parent, {"processId": PID}, AsyncMock())
    host._result = json.dumps({"success": True, "data": {"fileName": "view.png"}})
    return host


def test_only_one_process_takes_the_image_of_a_job(tmp_path, monkeypatch):
    directory = tmp_path / "instances" / str(PID)
    directory.mkdir(parents=True)
    (directory / "view.png").write_bytes(b"png")
    write = pipe_host.write_new_file

    def write_while_another_process_fetches(target, content):
        with pytest.raises(ImageUnavailableError, match="already taken"):
            asyncio.run(_image_host(tmp_path).finish_job("", [], True, str(tmp_path / "b.png")))
        write(target, content)

    monkeypatch.setattr(pipe_host, "write_new_file", write_while_another_process_fetches)
    host = _image_host(tmp_path)
    first = tmp_path / "a.png"
    # A worker thread stands in for the first server process.
    with ThreadPoolExecutor(1) as pool:
        pool.submit(lambda: host._move_artifact(json.loads(host._result), str(first))).result()
    assert first.read_bytes() == b"png"
    assert not (tmp_path / "b.png").exists()
    assert not list(directory.iterdir())


def test_output_path_taken_during_the_move_does_not_lose_the_image(tmp_path, monkeypatch):
    directory = tmp_path / "instances" / str(PID)
    directory.mkdir(parents=True)
    (directory / "view.png").write_bytes(b"png")
    target = tmp_path / "plan.png"
    write = pipe_host.write_new_file

    def write_after_another_file_appears(path, content):
        path.write_bytes(b"other")
        write(path, content)

    monkeypatch.setattr(pipe_host, "write_new_file", write_after_another_file_appears)
    host = _image_host(tmp_path)
    with pytest.raises(RevitChannelError, match="already exists"):
        asyncio.run(host.finish_job("", [], True, str(target)))
    assert target.read_bytes() == b"other"
    assert [path.name for path in directory.iterdir()] == ["view.png"]

    monkeypatch.setattr(pipe_host, "write_new_file", write)
    target.unlink()
    asyncio.run(host.finish_job("", [], True, str(target)))
    assert target.read_bytes() == b"png"


@pytest.mark.parametrize("command", ["export-view", "process-models"])
def test_result_published_before_the_job_finishes_is_still_running(command):
    final = {"command": command, "success": True, "data": {"fileName": "view.png"}}
    connection = AsyncMock()
    parent = AsyncMock()
    parent.connection.return_value = connection
    host = PipeJobHost(parent, {"processId": PID}, connection)

    connection.request.return_value = {"type": "status", "state": "running", "result": final}
    early = asyncio.run(host.fetch_job("a" * 32))
    assert _is_unfinished(early)
    assert early["command"] == command
    assert host._result is None

    progress = {"command": command, "success": True, "partial": True, "data": {"progress": {}}}
    connection.request.return_value = {"type": "status", "state": "running", "result": progress}
    assert asyncio.run(host.fetch_job("a" * 32)) == progress

    connection.request.return_value = {"type": "status", "state": "done", "result": final}
    assert asyncio.run(host.fetch_job("a" * 32)) == final
    assert json.loads(host._result) == final
