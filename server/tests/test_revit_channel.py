from __future__ import annotations

import asyncio
import base64
import binascii
import io
import json
import os
import shlex
import shutil
import stat
import subprocess
import sys
import tempfile
import time
import unittest
from datetime import datetime, timezone
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import AsyncMock, patch

import pytest

from revit_model_mcp import package_version
from revit_model_mcp.http_host import HttpHost
from revit_model_mcp.pipe_host import PipeJobHost
from revit_model_mcp.revit_channel import (
    DEFAULT_PICKUP_TIMEOUT_SECONDS,
    ActivationError,
    Job,
    JobPickupStatus,
    JobPickupTimeoutError,
    PluginResponseError,
    ResponseParseError,
    ResponseTimeoutError,
    RevitChannel,
    RevitChannelError,
    RevitNotRunningError,
    SshUnavailableError,
    TransportUnavailableError,
    current_client_id,
    load_answer,
    matches_document,
    parse_response,
    resolve_instance,
    revit_client_identity,
    select_instance,
)
from revit_model_mcp.ssh_host import (
    POLL_INTERVAL_SECONDS,
    RELAY_CONNECTION_LIMIT,
    RELAY_WINDOW_SECONDS,
    RemoteCommandError,
    RemoteCommandTimeoutError,
    SshPowerShellHost,
    _mux_directory,
    _parse_instance_package,
    _ps_quote,
)

SUCCESS_RESPONSE = json.dumps(
    {
        "command": "document-info",
        "success": True,
        "data": {"fileName": "Sample Model.rvt", "viewCount": 84},
        "elapsedMs": 251,
    },
    ensure_ascii=False,
)


class FakeSshProcess:
    def __init__(
        self,
        returncode: int | None,
        stdout: bytes = b"",
        stderr: bytes = b"",
        hang: bool = False,
    ) -> None:
        self.returncode = returncode
        self.stdout = stdout
        self.stderr = stderr
        self.hang = hang
        self.killed = False
        self.input: bytes | None = None

    async def communicate(self, input: bytes | None = None) -> tuple[bytes, bytes]:
        self.input = input
        if self.hang and not self.killed:
            await asyncio.Future()
        return self.stdout, self.stderr

    def kill(self) -> None:
        self.killed = True
        self.returncode = -9


class FakeRemoteHost:
    def __init__(self) -> None:
        self.prepare_error: BaseException | None = None
        self.activation_error: BaseException | None = None
        self.trigger_taken = True
        self.trigger_present = False
        self.activation_attempts = 0
        self.pickup_elapsed_seconds = 6.4
        self.response_name: str | None = "response_new_document-info.json"
        self.response_content = SUCCESS_RESPONSE
        self.known_responses = {"response_old_document-info.json"}
        self.written_name: str | None = None
        self.written_content: str | None = None
        self.published_name: str | None = None
        self.deleted_names: list[str] = []
        self.pickup_timeout: float | None = None
        self.response_timeout: float | None = None
        self.events: list[str] = []

    async def select_job(self, job):
        if not hasattr(self, "instance_info"):
            self.instance_info = {"addinVersion": package_version(), "commands": [job.command]}
        return self, job

    async def prepare_job(self, name: str, content: str, command: str) -> set[str]:
        self.events.append("prepare")
        if self.prepare_error:
            raise self.prepare_error
        self.written_name = name
        self.written_content = content
        self.published_name = name
        return self.known_responses

    async def wait_until_trigger_is_gone(self, timeout_seconds: float) -> JobPickupStatus:
        self.events.append("pickup")
        self.pickup_timeout = timeout_seconds
        if self.activation_error:
            raise self.activation_error
        return JobPickupStatus(
            self.trigger_taken,
            self.activation_attempts,
            self.trigger_present,
            self.pickup_elapsed_seconds,
        )

    async def wait_for_new_response(
        self,
        command: str,
        known_names: set[str],
        timeout_seconds: float,
        correlation_id: str | None = None,
    ) -> str | None:
        self.events.append("response")
        self.response_timeout = timeout_seconds
        return self.response_name

    async def finish_job(self, response_name, cleanup_names, download_artifact, output_path):
        self.events.append("finish")
        self.deleted_names.extend(cleanup_names)
        return self.response_content, None

    async def delete_files(self, names: list[str]) -> None:
        self.events.append("delete")
        self.deleted_names.extend(names)


class JobTests(unittest.TestCase):
    def test_forms_ping_job(self) -> None:
        self.assertEqual(Job.ping().payload, {"command": "ping"})

    def test_forms_document_info_job(self) -> None:
        self.assertEqual(Job.document_info().payload, {"command": "document-info"})

    def test_forms_list_views_job_with_optional_filters(self) -> None:
        self.assertEqual(
            Job.list_views(" FloorPlan ", " Plan ").payload,
            {"command": "list-views", "viewType": "FloorPlan", "nameContains": "Plan"},
        )
        self.assertEqual(Job.list_views().payload, {"command": "list-views"})

    def test_forms_view_summary_job(self) -> None:
        self.assertEqual(
            Job.view_summary(" Level 1 Plan ").payload,
            {"command": "view-summary", "view": "Level 1 Plan"},
        )

    def test_forms_view_elements_job(self) -> None:
        self.assertEqual(
            Job.view_elements("Level 1 Plan", ["Walls", " Doors ", "walls", ""], 25, 10).payload,
            {
                "command": "view-elements",
                "view": "Level 1 Plan",
                "categories": ["Walls", "Doors"],
                "offset": 25,
                "limit": 10,
            },
        )

    def test_forms_element_details_job(self) -> None:
        self.assertEqual(
            Job.element_details(11327511).payload,
            {"command": "element-details", "id": 11327511},
        )

    def test_forms_view_warnings_job(self) -> None:
        self.assertEqual(
            Job.view_warnings("Level 1 Plan").payload,
            {"command": "view-warnings", "view": "Level 1 Plan"},
        )

    def test_round_trips_non_ascii_mixed_scripts_as_compact_utf8_json(self) -> None:
        self.assertEqual(
            json.loads(Job.view_summary("Plan 東京 Δ").to_json())["view"], "Plan 東京 Δ"
        )
        self.assertEqual(
            Job.view_summary("Plan 東京 Δ").to_json(),
            '{"command":"view-summary","view":"Plan 東京 Δ"}',
        )

    def test_adds_optional_document_address_without_mutating_job(self) -> None:
        job = Job.document_info()
        addressed = job.for_document(" SampleModel ")
        self.assertEqual(addressed.payload["targetDocument"], "SampleModel")
        self.assertNotIn("targetDocument", job.payload)
        self.assertIs(job.for_document(None), job)

    def test_rejects_invalid_paging_and_id_before_ssh(self) -> None:
        with self.assertRaisesRegex(Exception, "offset"):
            Job.view_elements("Plan", offset=-1)
        with self.assertRaisesRegex(Exception, "limit"):
            Job.view_elements("Plan", limit=0)
        with self.assertRaisesRegex(Exception, "positive"):
            Job.element_details(0)


class ResponseTests(unittest.TestCase):
    def test_parses_successful_response_without_changing_envelope(self) -> None:
        parsed = parse_response(SUCCESS_RESPONSE, "document-info")
        self.assertEqual(parsed["data"]["fileName"], "Sample Model.rvt")
        self.assertEqual(parsed["elapsedMs"], 251)

    def test_returns_plugin_error_message_as_is(self) -> None:
        content = json.dumps(
            {
                "command": "document-info",
                "success": False,
                "message": "No active Revit document.",
                "elapsedMs": 0,
            }
        )
        with self.assertRaises(PluginResponseError) as raised:
            parse_response(content, "document-info")
        self.assertEqual(str(raised.exception), "No active Revit document.")

    def test_returns_unsuccessful_batch_response_with_data_intact(self) -> None:
        content = json.dumps(
            {
                "command": "batch",
                "success": False,
                "data": {"steps": [{"success": True}, {"success": False}], "failedStep": 1},
            }
        )

        parsed = parse_response(content, "batch")

        self.assertEqual(
            parsed["data"],
            {"steps": [{"success": True}, {"success": False}], "failedStep": 1},
        )

    def test_action_failures_have_error_codes(self) -> None:
        for command in ("undo-last", "move"):
            for error, code in (
                ("read-only mode", "read_only"),
                ("Action failed.", "action_failed"),
            ):
                response = {"command": command, "success": False, "error": error}
                self.assertEqual(
                    parse_response(json.dumps(response), command), {**response, "errorCode": code}
                )

    def test_intermediate_action_failure_is_unchanged(self) -> None:
        response = {
            "command": "move",
            "success": False,
            "partial": True,
            "error": "Pending",
            "message": "Command accepted and running.",
        }
        self.assertEqual(parse_response(json.dumps(response), "move"), response)

    def test_reports_malformed_json(self) -> None:
        with self.assertRaisesRegex(ResponseParseError, "could not be parsed as JSON"):
            parse_response("not-json", "document-info")

    def test_reports_wrong_response_contract(self) -> None:
        with self.assertRaisesRegex(ResponseParseError, "expected command"):
            parse_response('{"command":"list-views","success":true,"data":{}}', "document-info")
        with self.assertRaisesRegex(ResponseParseError, "field success"):
            parse_response('{"command":"document-info","data":{}}', "document-info")


class SshHostErrorMappingTests(unittest.IsolatedAsyncioTestCase):
    async def test_prepares_job_with_one_remote_command(self) -> None:
        host = SshPowerShellHost()
        host._instance = instance_status()
        host._run = AsyncMock(
            return_value=json.dumps(
                {
                    "revitRunning": True,
                    "responses": ["response_20260916_120000_000_ping.json"],
                    "published": True,
                    "channelBusy": False,
                }
            )
        )

        responses = await host.prepare_job(
            "mcp_test.tmp", '{"command":"ping","jobId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}', "ping"
        )
        self.assertEqual(responses, {"response_20260916_120000_000_ping.json"})
        host._run.assert_awaited_once()
        script = host._run.await_args.args[0]
        self.assertIn("Get-Process Revit", script)
        self.assertIn("Get-ChildItem", script)
        self.assertIn("[Convert]::FromBase64String(($input -join ''))", script)
        self.assertIn("[IO.File]::Move", script)

    def test_document_refusal_does_not_claim_explicit_process(self) -> None:
        instance = instance_status(
            documents=[
                {"title": "Door", "isFamilyDocument": True, "isActive": True},
                {"title": "Structural", "isActive": False},
            ]
        )
        for job in (
            Job.document_info().for_document("Missing"),
            Job.document_info().for_document("Missing").for_process(42),
        ):
            with self.assertRaises(RevitChannelError) as caught:
                select_instance([instance], job)
            message = str(caught.exception)
            self.assertIn("not open in Revit process 42", message)
            self.assertIn("Door [family] [active]", message)
            self.assertIn("Structural", message)
            self.assertIn("Matching documents: none", message)
            self.assertNotIn("explicit", message)
            self.assertNotIn("contradict", message)

    def test_document_refusal_lists_other_matching_process(self) -> None:
        with self.assertRaises(RevitChannelError) as caught:
            select_instance(
                [instance_status(42, "Structural"), instance_status(84, "Architectural")],
                Job.document_info().for_document("Structural").for_process(84),
            )
        self.assertIn("Matching documents: pid 42 (Structural)", str(caught.exception))

    def test_family_and_active_document_refusals_preserve_actual_cause(self) -> None:
        for reason in (
            "The document is a family; a project document is required. Matching documents: Door.",
            "The active document changed from Structural to Door. Matching documents: Structural, Door.",
        ):
            with self.assertRaises(PluginResponseError) as caught:
                parse_response(
                    json.dumps({"command": "document-info", "success": False, "message": reason}),
                    "document-info",
                )
            self.assertEqual(str(caught.exception), reason)

    async def test_clixml_extracts_recorded_error_lines(self) -> None:
        # S33:85, ASCII Error records from the recorded PowerShell response.
        sample = (
            '#< CLIXML\r\n<Objs xmlns="http://schemas.microsoft.com/powershell/2004/04">'
            '<Obj S="progress"><S>Preparing modules</S></Obj>'
            '<S S="Error">ConvertTo-Json : _x000D__x000A_</S>'
            '<S S="Error">    + FullyQualifiedErrorId : ArgumentNullException_x000D__x000A_</S>'
            "</Objs>"
        )
        host = SshPowerShellHost(local=True)
        process = FakeSshProcess(1, stderr=sample.encode())
        with patch(
            "revit_model_mcp.ssh_host.asyncio.create_subprocess_exec",
            AsyncMock(return_value=process),
        ):
            with self.assertRaises(RemoteCommandError) as caught:
                await host._run("throw")
        self.assertIn(
            "ConvertTo-Json :\n    + FullyQualifiedErrorId : ArgumentNullException",
            str(caught.exception),
        )
        self.assertNotIn("CLIXML", str(caught.exception))
        self.assertNotIn("progress", str(caught.exception))

    async def test_large_job_uses_stdin_with_bounded_command(self) -> None:
        host = SshPowerShellHost()
        host._instance = instance_status()
        host._run = AsyncMock(return_value='{"revitRunning":true,"responses":[],"published":true}')
        for size in (1, 900 * 1024):
            content = json.dumps(
                {"jobId": "a" * 32, "code": "x" * size + "漢я", "confirm_token": "token"}
            )
            await host.prepare_job("mcp_test.tmp", content, "execute-code")
            script = host._run.await_args.args[0]
            command = host._build_command(script, takes_input=True)
            self.assertLess(len(" ".join(command)), 8192)
            self.assertNotIn("-n", command)
            self.assertEqual(
                base64.b64decode(host._run.await_args.kwargs["input"]), content.encode()
            )
            if size == 1:
                short_command = command
            else:
                self.assertEqual(command, short_command)

    async def test_poll_size_is_independent_of_old_responses(self) -> None:
        host = SshPowerShellHost()
        own = "response_20260916_120000_000_ping_fresh.json"
        host._poll_for_change = AsyncMock(return_value=(own, 1, 0))
        scripts = []
        for count in (0, 500):
            known = {
                f"response_20260916_120000_000_ping_old-{index}.json" for index in range(count)
            }
            self.assertEqual(await host.wait_for_new_response("ping", known, 5, "fresh"), own)
            scripts.append(host._poll_for_change.await_args.args[0])
        self.assertEqual(scripts[0], scripts[1])
        self.assertLess(len(" ".join(host._build_command(scripts[1]))), 8192)
        self.assertNotIn("$known", scripts[1])

    async def test_prepare_ignores_malformed_response_names(self) -> None:
        host = SshPowerShellHost()
        host._instance = instance_status()
        good = "response_20260916_120000_000_ping_job-24.json"
        host._run = AsyncMock(
            return_value=json.dumps(
                {
                    "revitRunning": True,
                    "responses": [good, "response_20260916_120000_000_ping\u2019.json"],
                    "published": True,
                }
            )
        )

        names = await host.prepare_job(
            "mcp_test.tmp", '{"command":"ping","jobId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}', "ping"
        )

        self.assertEqual(names, {good})
        host._run.assert_awaited_once()

    async def test_poll_and_finish_ignore_malformed_response_names(self) -> None:
        host = SshPowerShellHost()
        host._poll_for_change = AsyncMock(
            return_value=("response_20260916_120000_000_ping\u2019.json", 1, 0)
        )
        self.assertIsNone(await host.wait_for_new_response("ping", set(), 5))
        host._run = AsyncMock()
        with self.assertRaisesRegex(ResponseParseError, "invalid file name"):
            await host.finish_job("response_20260916_120000_000_ping\u2019.json", [], False, None)
        host._run.assert_not_awaited()

    async def test_prepare_rejects_stopped_revit_and_accepts_next_job(self) -> None:
        host = SshPowerShellHost()
        host._instance = instance_status()
        host._run = AsyncMock(
            side_effect=[
                '{"revitRunning":false,"responses":[],"published":false,"channelBusy":false}',
                '{"revitRunning":true,"responses":[],"published":true}',
            ]
        )
        with self.assertRaisesRegex(RevitNotRunningError, "Revit is not running"):
            await host.prepare_job(
                "first.tmp", '{"command":"ping","jobId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}', "ping"
            )
        await host.prepare_job(
            "second.tmp", '{"command":"ping","jobId":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}', "ping"
        )
        self.assertEqual(host._run.await_count, 2)

    async def test_finishes_job_with_one_remote_command(self) -> None:
        host = SshPowerShellHost()
        encoded = base64.b64encode(SUCCESS_RESPONSE.encode()).decode()
        package = {"response": encoded, "artifactName": None, "artifact": None}
        host._run = AsyncMock(return_value=json.dumps(package))
        response_name = "response_20260916_120000_000_document-info.json"
        content, local_path = await host.finish_job(
            response_name, ["mcp_test.tmp", response_name], False, None
        )
        self.assertEqual(content, SUCCESS_RESPONSE)
        self.assertIsNone(local_path)
        host._run.assert_awaited_once()
        script = host._run.await_args.args[0]
        self.assertIn("Read-ResponseBytes $path", script)
        self.assertIn("[IO.FileShare]::Delete", script)
        self.assertIn("Remove-Item", script)

    async def test_unmuxed_connection_budget_delays_sixth_start(self) -> None:
        class FakeLoop:
            now = 0.0

            def time(self) -> float:
                return self.now

        loop = FakeLoop()
        host = SshPowerShellHost()

        async def advance(seconds: float) -> None:
            loop.now += seconds

        with (
            patch("revit_model_mcp.ssh_host.asyncio.get_running_loop", return_value=loop),
            patch("revit_model_mcp.ssh_host.asyncio.sleep", side_effect=advance) as sleep,
        ):
            for _ in range(RELAY_CONNECTION_LIMIT + 1):
                await host._reserve_connection()

        sleep.assert_awaited_once()
        self.assertGreaterEqual(loop.now, RELAY_WINDOW_SECONDS)
        self.assertLessEqual(
            2 + RELAY_WINDOW_SECONDS / POLL_INTERVAL_SECONDS,
            RELAY_CONNECTION_LIMIT,
        )

    async def test_muxed_starts_do_not_use_connection_budget(self) -> None:
        class FakeLoop:
            now = 0.0

            def time(self) -> float:
                return self.now

        loop = FakeLoop()
        host = SshPowerShellHost()

        with (
            patch("revit_model_mcp.ssh_host.asyncio.get_running_loop", return_value=loop),
            patch("revit_model_mcp.ssh_host.asyncio.sleep", new=AsyncMock()) as sleep,
        ):
            await host._reserve_connection(multiplexed=True)
            self.assertEqual(len(host._connection_starts), 1)
            host._last_successful_ssh_time[0] = loop.time()
            for _ in range(RELAY_CONNECTION_LIMIT + 1):
                await host._reserve_connection(multiplexed=True)

        self.assertEqual(len(host._connection_starts), 1)
        sleep.assert_not_awaited()

    async def test_muxed_start_after_idle_uses_connection_budget(self) -> None:
        class FakeLoop:
            now = 0.0

            def time(self) -> float:
                return self.now

        loop = FakeLoop()
        host = SshPowerShellHost()

        with patch("revit_model_mcp.ssh_host.asyncio.get_running_loop", return_value=loop):
            await host._reserve_connection(multiplexed=True)
            host._last_successful_ssh_time[0] = loop.time()
            loop.now = 540.0
            await host._reserve_connection(multiplexed=True)

        self.assertEqual(list(host._connection_starts), [540.0])

    async def test_connection_quota_timeout_does_not_start_command(self) -> None:
        host = SshPowerShellHost()
        host._connection_starts.extend([asyncio.get_running_loop().time()] * RELAY_CONNECTION_LIMIT)

        with patch(
            "revit_model_mcp.ssh_host.asyncio.create_subprocess_exec", new=AsyncMock()
        ) as start:
            started = time.monotonic()
            with self.assertRaisesRegex(RemoteCommandTimeoutError, "connection quota") as raised:
                await host._run("'ok'", timeout_seconds=1)
            elapsed = time.monotonic() - started

        self.assertGreaterEqual(elapsed, 0.9)
        self.assertLessEqual(elapsed, 2.0)
        self.assertIn("Nothing was sent to the host.", str(raised.exception))
        self.assertFalse(raised.exception.started)
        self.assertIsInstance(raised.exception, TransportUnavailableError)
        start.assert_not_called()
        self.assertEqual(len(host._connection_starts), RELAY_CONNECTION_LIMIT)
        self.assertFalse(host._connection_lock.locked())

    async def test_connection_lock_wait_is_bounded_by_timeout(self) -> None:
        host = SshPowerShellHost()
        async with host._connection_lock:
            with patch(
                "revit_model_mcp.ssh_host.asyncio.create_subprocess_exec", new=AsyncMock()
            ) as start:
                with self.assertRaisesRegex(RemoteCommandTimeoutError, "connection quota"):
                    await host._run("'ok'", timeout_seconds=0.02)

        start.assert_not_called()
        self.assertEqual(len(host._connection_starts), 0)

    async def test_quota_wait_leaves_remaining_budget_for_command(self) -> None:
        host = SshPowerShellHost()
        loop = SimpleNamespace(now=0.0, time=lambda: loop.now)
        host._connection_starts.extend([loop.now] * RELAY_CONNECTION_LIMIT)

        async def advance(seconds: float) -> None:
            loop.now += seconds

        async def await_result(awaitable, *, timeout):
            return await awaitable

        process = FakeSshProcess(0, stdout=b"ok")
        with (
            patch("revit_model_mcp.ssh_host.RELAY_WINDOW_SECONDS", 0.2),
            patch("revit_model_mcp.ssh_host.asyncio.get_running_loop", return_value=loop),
            patch("revit_model_mcp.ssh_host.asyncio.sleep", side_effect=advance),
            patch(
                "revit_model_mcp.ssh_host.asyncio.wait_for", side_effect=await_result
            ) as wait_for,
            patch(
                "revit_model_mcp.ssh_host.asyncio.create_subprocess_exec",
                new=AsyncMock(return_value=process),
            ) as start,
        ):
            self.assertEqual(await host._run("'ok'", timeout_seconds=2), "ok")

        start.assert_awaited_once()
        self.assertEqual(wait_for.call_count, 2)
        self.assertEqual(wait_for.call_args_list[0].kwargs["timeout"], 2)
        remaining = wait_for.call_args_list[1].kwargs["timeout"]
        self.assertGreater(remaining, 0)
        self.assertLessEqual(remaining, 1.8)

    async def test_expired_deadline_does_not_start_command(self) -> None:
        host = SshPowerShellHost()
        loop = SimpleNamespace(now=0.0, time=lambda: loop.now)

        async def reserve(multiplexed: bool) -> None:
            loop.now = 1.0

        async def wait_for(awaitable, *, timeout):
            return await awaitable

        with (
            patch("revit_model_mcp.ssh_host.asyncio.get_running_loop", return_value=loop),
            patch("revit_model_mcp.ssh_host.asyncio.wait_for", side_effect=wait_for),
            patch.object(host, "_reserve_connection", side_effect=reserve),
            patch(
                "revit_model_mcp.ssh_host.asyncio.create_subprocess_exec", new=AsyncMock()
            ) as start,
        ):
            with self.assertRaisesRegex(RemoteCommandTimeoutError, "connection quota"):
                await host._run("'ok'", timeout_seconds=1)

        start.assert_not_called()

    async def test_stdin_is_detached_unless_input_is_supplied(self) -> None:
        for local in (False, True):
            for input in (None, b"x"):
                with self.subTest(local=local, input=input):
                    host = SshPowerShellHost(local=local)
                    process = FakeSshProcess(0, stdout=b"ok")
                    with patch(
                        "revit_model_mcp.ssh_host.asyncio.create_subprocess_exec",
                        new=AsyncMock(return_value=process),
                    ) as start:
                        self.assertEqual(await host._run("'ok'", input=input), "ok")
                    start.assert_awaited_once()
                    self.assertEqual(
                        start.call_args.kwargs["stdin"],
                        asyncio.subprocess.DEVNULL if input is None else asyncio.subprocess.PIPE,
                    )
                    self.assertEqual(process.input, input)
                    self.assertEqual("-n" in start.call_args.args, not local and input is None)

    async def test_subprocess_stdin_is_closed_after_writing(self) -> None:
        host = SshPowerShellHost(local=True)
        payload = b"x" * (900 * 1024)
        with patch.object(
            host,
            "_build_command",
            return_value=[
                sys.executable,
                "-c",
                "import sys; data = sys.stdin.buffer.read(); print(len(data))",
            ],
        ):
            self.assertEqual(
                await host._run("unused", input=payload, timeout_seconds=5), str(len(payload))
            )

    async def test_cancelled_running_command_is_killed(self) -> None:
        host = SshPowerShellHost()
        process = FakeSshProcess(None, hang=True)
        communicating = asyncio.Event()

        async def communicate(input=None):
            communicating.set()
            return await FakeSshProcess.communicate(process, input=input)

        with (
            patch.object(process, "communicate", side_effect=communicate),
            patch(
                "revit_model_mcp.ssh_host.asyncio.create_subprocess_exec",
                new=AsyncMock(return_value=process),
            ),
        ):
            task = asyncio.create_task(host._run("'ok'"))
            await asyncio.wait_for(communicating.wait(), timeout=2)
            task.cancel()
            with self.assertRaises(asyncio.CancelledError):
                await task

        self.assertTrue(process.killed)

    async def test_reports_connection_not_established(self) -> None:
        process = FakeSshProcess(
            255,
            stderr=b"ssh: connect to host revit-host port 22: Connection timed out",
        )
        host = SshPowerShellHost()

        with patch(
            "revit_model_mcp.ssh_host.asyncio.create_subprocess_exec",
            new=AsyncMock(return_value=process),
        ):
            with self.assertRaises(SshUnavailableError) as raised:
                await host._run("'ok'")

        message = str(raised.exception)
        self.assertIn("SSH connection", message)
        self.assertIn("was not established", message)
        self.assertIn("tunnel", message)

    async def test_reports_running_command_timeout_separately(self) -> None:
        process = FakeSshProcess(None, hang=True)
        host = SshPowerShellHost()

        # Keep quota reservation inside the deadline; only the running command times out.
        with (
            patch(
                "revit_model_mcp.ssh_host.asyncio.get_running_loop",
                return_value=SimpleNamespace(time=lambda: 0.0),
            ),
            patch(
                "revit_model_mcp.ssh_host.asyncio.create_subprocess_exec",
                new=AsyncMock(return_value=process),
            ),
        ):
            with self.assertRaises(RemoteCommandTimeoutError) as raised:
                await host._run("Start-Sleep 60", timeout_seconds=0.001)

        message = str(raised.exception)
        self.assertIn("did not complete", message)
        self.assertIn("within 0.001 s", message)
        self.assertIn("command execution timeout", message)
        self.assertIn("not evidence that SSH is unavailable", message)
        self.assertTrue(process.killed)
        self.assertTrue(raised.exception.started)
        self.assertNotIsInstance(raised.exception, TransportUnavailableError)

    async def test_reports_ssh_process_error_without_claiming_connection_failure(
        self,
    ) -> None:
        process = FakeSshProcess(255, stderr=b"Connection reset by peer")
        host = SshPowerShellHost()

        with patch(
            "revit_model_mcp.ssh_host.asyncio.create_subprocess_exec",
            new=AsyncMock(return_value=process),
        ):
            with self.assertRaises(SshUnavailableError) as raised:
                await host._run("'ok'")

        message = str(raised.exception)
        self.assertIn("ssh for host localhost failed", message)
        self.assertIn("The connection may have been established", message)
        self.assertNotIn("was not established", message)

    async def test_reports_remote_command_error_with_exit_code(self) -> None:
        process = FakeSshProcess(17, stderr=b"PowerShell failed")
        host = SshPowerShellHost()

        with patch(
            "revit_model_mcp.ssh_host.asyncio.create_subprocess_exec",
            new=AsyncMock(return_value=process),
        ):
            with self.assertRaises(RemoteCommandError) as raised:
                await host._run("exit 17")

        self.assertIn("Transport command", str(raised.exception))
        self.assertIn("code 17", str(raised.exception))

    async def test_trigger_polling_stops_at_overall_deadline(self) -> None:
        host = SshPowerShellHost()
        host._published_job_file = "job_test.json"
        host._run = AsyncMock(return_value="present")

        with patch("revit_model_mcp.ssh_host.POLL_INTERVAL_SECONDS", 0.001):
            pickup = await host.wait_until_trigger_is_gone(0.005)

        self.assertFalse(pickup.taken)
        self.assertEqual(pickup.activation_attempts, 0)
        self.assertGreaterEqual(host._run.await_count, 1)
        for call in host._run.await_args_list:
            self.assertIn("job_test.json", call.args[0])
            self.assertNotIn("schtasks.exe", call.args[0])
            self.assertNotIn("while (test-path", call.args[0].casefold())
            self.assertLessEqual(call.kwargs["timeout_seconds"], 10)

    async def test_pickup_activates_once_after_a_minute(self) -> None:
        class FakeLoop:
            now = 0.0

            def time(self) -> float:
                return self.now

        loop = FakeLoop()
        host = SshPowerShellHost()
        host._published_job_file = "job_test.json"
        host._run = AsyncMock(return_value="present")

        async def advance(seconds: float) -> None:
            loop.now += seconds

        with (
            patch("revit_model_mcp.ssh_host.ACTIVATION_TASK", "ActivateRevit"),
            self.assertLogs("revit_model_mcp.ssh_host", level="WARNING") as logs,
        ):
            with (
                patch("revit_model_mcp.ssh_host.asyncio.get_running_loop", return_value=loop),
                patch("revit_model_mcp.ssh_host.asyncio.sleep", side_effect=advance),
            ):
                pickup = await host.wait_until_trigger_is_gone(70)

        self.assertFalse(pickup.taken)
        self.assertEqual(pickup.activation_attempts, 1)
        scripts = [call.args[0] for call in host._run.await_args_list]
        activation_index = 10
        self.assertEqual(sum("schtasks.exe" in script for script in scripts), 1)
        self.assertTrue(all("schtasks.exe" not in script for script in scripts[:activation_index]))
        self.assertIn("schtasks.exe", scripts[activation_index])
        self.assertLess(
            scripts[activation_index].index("Test-Path"),
            scripts[activation_index].index("schtasks.exe"),
        )
        self.assertTrue(all("job_test.json" in script for script in scripts))
        self.assertEqual(len(scripts), 11)
        self.assertIn("Request test: Revit did not take the request", " ".join(logs.output))

    async def test_trigger_polling_retries_one_broken_poll(self) -> None:
        host = SshPowerShellHost()
        host._published_job_file = "job_test.json"
        host._run = AsyncMock(
            side_effect=[
                SshUnavailableError("SSH command failed"),
                "gone",
            ]
        )

        with patch("revit_model_mcp.ssh_host.POLL_INTERVAL_SECONDS", 0):
            pickup = await host.wait_until_trigger_is_gone(1)

        self.assertTrue(pickup.taken)
        self.assertEqual(pickup.activation_attempts, 0)
        self.assertEqual(host._run.await_count, 2)

    async def test_response_polling_retries_one_timed_out_poll(self) -> None:
        host = SshPowerShellHost()
        response_name = "response_20260916_120000_000_ping.json"
        host._run = AsyncMock(
            side_effect=[
                RemoteCommandTimeoutError("The quick check timed out"),
                response_name,
            ]
        )

        with patch("revit_model_mcp.ssh_host.POLL_INTERVAL_SECONDS", 0):
            response = await host.wait_for_new_response("ping", set(), 1)

        self.assertEqual(response, response_name)
        self.assertEqual(host._run.await_count, 2)


class ChannelErrorTests(unittest.IsolatedAsyncioTestCase):
    async def test_progress_writes_wait_for_terminal_response(self) -> None:
        progress_messages = (
            "Command accepted; preparing the view element list.",
            "The element list is ready; reading data in batches.",
            "Processing is waiting for the next ExternalEvent call.",
            "New job rejected: RevitModelMcp is busy reading elements.",
            "Processed 3 of 9 views. Current view: 'Level 1'. View elements were not read.",
            "Command accepted and running.",
        )
        jobs = (Job.view_elements("Level 1"), Job.list_views())
        for job in jobs:
            for message in progress_messages:
                for correlated in (False, True):
                    with self.subTest(command=job.command, message=message, correlated=correlated):
                        remote = FakeRemoteHost()
                        reads = 0
                        terminal = {
                            "command": job.command,
                            "success": True,
                            "partial": False,
                            "data": {"complete": True},
                            "elapsedMs": 100,
                        }

                        async def read_response(
                            name, cleanup_names, download_artifact, output_path
                        ):
                            nonlocal reads
                            reads += 1
                            self.assertEqual(cleanup_names, [])
                            self.assertNotIn(remote.response_name, remote.deleted_names)
                            identity = json.loads(remote.written_content)["correlationId"]
                            if reads == 1:
                                progress = {
                                    "command": job.command,
                                    "success": False,
                                    "partial": True,
                                    "message": message,
                                    "elapsedMs": 0
                                    if message.startswith("Command accepted")
                                    else 100,
                                    "data": "accepted"
                                    if message == "Command accepted and running."
                                    else {"items": []},
                                }
                                if correlated:
                                    progress["correlationId"] = identity
                                return json.dumps(progress), None
                            if correlated:
                                terminal["correlationId"] = identity
                            return json.dumps(terminal), None

                        remote.finish_job = AsyncMock(side_effect=read_response)
                        with patch("revit_model_mcp.revit_channel.asyncio.sleep", new=AsyncMock()):
                            result = await RevitChannel(remote).execute(job)
                        self.assertEqual(result, terminal)
                        self.assertEqual(remote.finish_job.await_count, 2)
                        self.assertIn(remote.response_name, remote.deleted_names)

    async def test_recorded_family_audit_partial_results_are_terminal(self) -> None:
        # Full and summary responses include nested raw pipe diagnostics.
        # Model paths removed; family and skip lists reduced to their first entry.
        fixtures = {
            "full": {
                "command": "family-audit",
                "success": False,
                "partial": True,
                "data": {
                    "families": [
                        {
                            "category": "Title Blocks",
                            "isShared": False,
                            "name": "A 8-5 x 11 Vertical",
                            "parameters": [
                                {
                                    "builtIn": True,
                                    "group": "autodesk.parameter.group:graphics-1.0.0",
                                    "groupName": "Graphics",
                                    "isInstance": True,
                                    "isReporting": False,
                                    "isShared": False,
                                    "name": "Scale Override (Multiple Values)",
                                    "used": False,
                                    "usedBy": [],
                                }
                            ],
                            "purgeCoverage": "full",
                            "purgeable": {"Materials": 2},
                            "purgeableTotal": 2,
                            "sharedFlagEditable": True,
                            "status": "audited",
                        }
                    ],
                    "mode": "project",
                    "skipped": [
                        {
                            "reason": "The audit is limited to the first 200 editable families.",
                            "what": "North Arrow 2",
                        }
                    ],
                    "skippedCount": 204,
                },
                "message": "Family audit stopped before completion, reached its read budget, "
                "or was cancelled; results are partial.",
                "elapsedMs": 60527,
                "responder": {
                    "documentName": "Snowdon Towers Sample Architectural",
                    "processId": 30164,
                    "revitVersion": "2027",
                },
                "correlationId": "2cbf57d236554ddcbdbce2a2130baed7",
                "client": {
                    "id": "5acb294328294e138f0ee9d39239b228",
                    "name": "Nested raw pipe diagnostic",
                },
                "jobId": "f48ee3eec7bc4886b116a4de2cb461a6",
                "queuedMs": 2,
                "skipped": [],
                "skippedCount": 0,
            },
            "summary": {
                "command": "family-audit",
                "success": False,
                "partial": True,
                "data": {
                    "families": [
                        {
                            "category": "Title Blocks",
                            "dataCarrierRiskCount": 0,
                            "isShared": False,
                            "name": "A 8-5 x 11 Vertical",
                            "parameterCount": 1,
                            "purgeCoverage": "full",
                            "purgeable": {"Materials": 2},
                            "purgeableTotal": 2,
                            "sharedFlagEditable": True,
                            "status": "audited",
                            "unusedParameterCount": 1,
                            "unusedParameters": ["Scale Override (Multiple Values)"],
                        }
                    ],
                    "mode": "project",
                    "skipped": [
                        {
                            "reason": "The audit is limited to the first 200 editable families.",
                            "what": "North Arrow 2",
                        }
                    ],
                    "skippedCount": 204,
                },
                "message": "Family audit stopped before completion, reached its read "
                "budget, or was cancelled; results are partial.",
                "elapsedMs": 60810,
                "responder": {
                    "documentName": "Snowdon Towers Sample Architectural",
                    "processId": 30164,
                    "revitVersion": "2027",
                },
                "correlationId": "08df4244a8e24cc188d3917954267481",
                "client": {
                    "id": "5acb294328294e138f0ee9d39239b228",
                    "name": "Nested raw pipe diagnostic",
                },
                "jobId": "56bc5d7557fb4747845a0b4b5849fd43",
                "queuedMs": 105,
                "skipped": [],
                "skippedCount": 0,
            },
        }
        for detail, partial in fixtures.items():
            with self.subTest(detail=detail):
                remote = FakeRemoteHost()

                async def read_response(name, cleanup_names, download_artifact, output_path):
                    self.assertEqual(remote.finish_job.await_count, 1)
                    partial["correlationId"] = json.loads(remote.written_content)["correlationId"]
                    return json.dumps(partial), None

                remote.finish_job = AsyncMock(side_effect=read_response)
                result = await RevitChannel(remote).execute(
                    Job(
                        "family-audit",
                        {"command": "family-audit", "families": ["*"], "detail": detail},
                    ),
                    timeout_seconds=600,
                )
                self.assertEqual(result, partial)
                self.assertEqual(remote.finish_job.await_count, 1)
                self.assertIn(remote.response_name, remote.deleted_names)

    async def test_process_models_explicit_progress_waits_for_terminal_partial(self) -> None:
        for marker in (
            {"state": "queued"},
            {"state": "waiting_revit"},
            {"state": "running"},
            {"data": {"state": "running"}},
            {"progress": {"currentIndex": 1, "total": 2}},
            {"data": {"progress": {"currentIndex": 1, "total": 2}}},
            {"message": "Command accepted and running."},
        ):
            with self.subTest(marker=marker):
                remote = FakeRemoteHost()
                progress = {
                    "command": "process-models",
                    "success": False,
                    "partial": True,
                    **marker,
                }
                terminal = {
                    "command": "process-models",
                    "success": False,
                    "partial": True,
                    "state": "failed",
                    "data": {"models": [{"status": "failed"}]},
                    "progress": {"currentIndex": 1, "total": 2},
                }
                remote.finish_job = AsyncMock(
                    side_effect=[(json.dumps(progress), None), (json.dumps(terminal), None)]
                )
                with patch("revit_model_mcp.revit_channel.asyncio.sleep", new=AsyncMock()):
                    result = await RevitChannel(remote)._execute_serial(
                        Job("process-models", {"command": "process-models"}), 10, 300
                    )
                self.assertEqual(result, terminal)
                self.assertEqual(remote.finish_job.await_count, 2)

    async def test_process_models_partial_result_is_terminal(self) -> None:
        remote = FakeRemoteHost()
        partial = {
            "command": "process-models",
            "success": False,
            "partial": True,
            "message": "Processed 0 of 1 models; 1 failed, 0 skipped.",
            "data": {
                "models": [
                    {
                        "path": r"C:\Models\missing.rvt",
                        "status": "failed",
                        "error": "File not found.",
                    }
                ],
                "total": 1,
                "done": 0,
                "failed": 1,
            },
            "elapsedMs": 5,
        }

        async def read_response(name, cleanup_names, download_artifact, output_path):
            partial["correlationId"] = json.loads(remote.written_content)["correlationId"]
            return json.dumps(partial), None

        remote.finish_job = AsyncMock(side_effect=read_response)
        result = await RevitChannel(remote)._execute_serial(
            Job("process-models", {"command": "process-models"}), 10, 300
        )

        self.assertEqual(result, partial)
        self.assertEqual(remote.finish_job.await_count, 1)
        self.assertIn(remote.response_name, remote.deleted_names)

    async def test_list_views_progress_name_containing_terminal_text_is_intermediate(self) -> None:
        for elapsed_ms in (0, 61000):
            with self.subTest(elapsed_ms=elapsed_ms):
                remote = FakeRemoteHost()
                reads = 0
                terminal = {
                    "command": "list-views",
                    "success": True,
                    "partial": False,
                    "data": {"views": [{"name": "Level 1"}]},
                }

                async def read_response(name, cleanup_names, download_artifact, output_path):
                    nonlocal reads
                    reads += 1
                    self.assertEqual(cleanup_names, [])
                    self.assertNotIn(remote.response_name, remote.deleted_names)
                    identity = json.loads(remote.written_content)["correlationId"]
                    if reads == 1:
                        return (
                            json.dumps(
                                {
                                    "command": "list-views",
                                    "success": False,
                                    "partial": True,
                                    "message": "Processed 3 of 9 views. Current view: "
                                    "'The 60-second limit was reached'. View elements were not read.",
                                    "elapsedMs": elapsed_ms,
                                    "data": {"views": [{"name": "Level 1"}]},
                                    "correlationId": identity,
                                }
                            ),
                            None,
                        )
                    terminal["correlationId"] = identity
                    return json.dumps(terminal), None

                remote.finish_job = AsyncMock(side_effect=read_response)
                with patch("revit_model_mcp.revit_channel.asyncio.sleep", new=AsyncMock()):
                    result = await RevitChannel(remote).execute(Job.list_views())
                self.assertEqual(result, terminal)
                self.assertEqual(remote.finish_job.await_count, 2)
                self.assertIn(remote.response_name, remote.deleted_names)

    async def test_correlated_list_views_limit_partial_is_terminal(self) -> None:
        remote = FakeRemoteHost()
        partial = {
            "command": "list-views",
            "success": False,
            "partial": True,
            "message": "The 60-second limit was reached. Processed 3 of 9 views.",
            "elapsedMs": 60000,
            "data": {"views": [{"name": "Level 1"}]},
        }

        async def read_response(name, cleanup_names, download_artifact, output_path):
            self.assertEqual(cleanup_names, [])
            partial["correlationId"] = json.loads(remote.written_content)["correlationId"]
            return json.dumps(partial), None

        remote.finish_job = AsyncMock(side_effect=read_response)
        with patch("revit_model_mcp.revit_channel.asyncio.sleep", new=AsyncMock()):
            result = await RevitChannel(remote).execute(Job.list_views())
        self.assertEqual(result, partial)
        self.assertEqual(remote.finish_job.await_count, 1)

    async def test_waits_for_success_after_accepted_response(self) -> None:
        for placeholder in (
            {"data": "accepted", "message": "Command accepted and running.", "elapsedMs": 0},
            {"message": "Command accepted and running.", "elapsedMs": 0},
            {"data": "accepted", "elapsedMs": 0},
        ):
            with self.subTest(placeholder=placeholder):
                remote = FakeRemoteHost()
                accepted = json.dumps(
                    {"command": "document-info", "success": False, "partial": True, **placeholder}
                )
                remote.finish_job = AsyncMock(
                    side_effect=[(accepted, None), (SUCCESS_RESPONSE, None)]
                )
                with patch("revit_model_mcp.revit_channel.asyncio.sleep", new=AsyncMock()):
                    result = await RevitChannel(remote).execute(Job.document_info())
                self.assertTrue(result["success"])
                self.assertEqual(result["data"]["viewCount"], 84)
                self.assertEqual(remote.finish_job.await_count, 2)
                for call in remote.finish_job.await_args_list:
                    self.assertEqual(call.args, (remote.response_name, [], False, None))
                self.assertIn(remote.response_name, remote.deleted_names)

    async def test_waits_for_error_after_accepted_response(self) -> None:
        remote = FakeRemoteHost()
        accepted = json.dumps(
            {
                "command": "document-info",
                "success": False,
                "partial": True,
                "data": "accepted",
                "message": "Command accepted and running.",
                "elapsedMs": 0,
            }
        )
        error = json.dumps(
            {
                "command": "document-info",
                "success": False,
                "partial": False,
                "message": "The document was closed.",
                "elapsedMs": 20,
            }
        )
        remote.finish_job = AsyncMock(side_effect=[(accepted, None), (error, None)])
        with patch("revit_model_mcp.revit_channel.asyncio.sleep", new=AsyncMock()):
            with self.assertRaisesRegex(PluginResponseError, "The document was closed"):
                await RevitChannel(remote).execute(Job.document_info())
        self.assertEqual(remote.finish_job.await_count, 2)
        self.assertIn(remote.response_name, remote.deleted_names)

    async def test_accepted_response_times_out_with_original_response_budget(self) -> None:
        class FakeLoop:
            now = 0.0

            def time(self) -> float:
                return self.now

        loop = FakeLoop()
        remote = FakeRemoteHost()
        remote.response_content = json.dumps(
            {
                "command": "document-info",
                "success": False,
                "partial": True,
                "data": "accepted",
                "message": "Command accepted and running.",
                "elapsedMs": 0,
            }
        )

        async def discover(command, known_names, timeout_seconds, correlation_id=None):
            loop.now += 2
            return remote.response_name

        async def advance(seconds):
            self.assertNotIn(remote.response_name, remote.deleted_names)
            loop.now += seconds

        remote.wait_for_new_response = AsyncMock(side_effect=discover)
        with (
            patch("revit_model_mcp.revit_channel.asyncio.get_running_loop", return_value=loop),
            patch("revit_model_mcp.revit_channel.asyncio.sleep", side_effect=advance),
        ):
            with self.assertRaises(ResponseTimeoutError):
                await RevitChannel(remote).execute(Job.document_info(), timeout_seconds=3)
        self.assertEqual(loop.now, 3)
        self.assertIn(remote.response_name, remote.deleted_names)
        self.assertIn(remote.written_name, remote.deleted_names)

    async def test_returns_genuine_partial_after_accepted_response(self) -> None:
        remote = FakeRemoteHost()
        accepted = json.dumps(
            {
                "command": "list-views",
                "success": False,
                "partial": True,
                "data": "accepted",
                "message": "Command accepted and running.",
                "elapsedMs": 0,
            }
        )
        partial = {
            "command": "list-views",
            "success": False,
            "partial": True,
            "data": {"views": [{"name": "L1"}]},
            "message": "The 60-second limit was reached.",
            "elapsedMs": 60000,
        }
        remote.finish_job = AsyncMock(side_effect=[(accepted, None), (json.dumps(partial), None)])
        with patch("revit_model_mcp.revit_channel.asyncio.sleep", new=AsyncMock()):
            result = await RevitChannel(remote).execute(Job.list_views())
        self.assertEqual(result, partial)
        self.assertIn(remote.response_name, remote.deleted_names)

    async def test_ignores_another_job_and_awaits_correlated_terminal_response(self) -> None:
        remote = FakeRemoteHost()
        other_name = "response_other_document-info.json"
        own_name = "response_own_document-info.json"
        remote.wait_for_new_response = AsyncMock(side_effect=[other_name, own_name, own_name])
        reads = 0

        async def read_response(name, cleanup_names, download_artifact, output_path):
            nonlocal reads
            reads += 1
            identity = json.loads(remote.written_content)["correlationId"]
            envelope = json.loads(SUCCESS_RESPONSE)
            envelope["correlationId"] = "other-job" if name == other_name else identity
            envelope["partial"] = reads == 2
            envelope["state"] = "running" if reads == 2 else "done"
            envelope["message"] = "Reading model elements." if reads == 2 else "Done."
            return json.dumps(envelope), None

        remote.finish_job = AsyncMock(side_effect=read_response)
        with patch("revit_model_mcp.revit_channel.asyncio.sleep", new=AsyncMock()):
            result = await RevitChannel(remote).execute(Job.document_info())
        identity = json.loads(remote.written_content)["correlationId"]
        self.assertEqual(result["correlationId"], identity)
        self.assertFalse(result["partial"])
        self.assertEqual(reads, 3)
        self.assertNotIn(other_name, remote.deleted_names)
        self.assertIn(own_name, remote.deleted_names)
        self.assertTrue(
            all(call.args[3] == identity for call in remote.wait_for_new_response.await_args_list)
        )

    async def test_reusing_job_generates_a_fresh_id_without_mutating_payload(self) -> None:
        remote = FakeRemoteHost()
        job = Job.document_info()
        channel = RevitChannel(remote)
        await channel.execute(job)
        first = json.loads(remote.written_content)["correlationId"]
        await channel.execute(job)
        second = json.loads(remote.written_content)["correlationId"]
        self.assertNotEqual(first, second)
        self.assertEqual(job.payload, {"command": "document-info"})

    async def test_reports_ssh_unavailable(self) -> None:
        remote = FakeRemoteHost()
        remote.prepare_error = SshUnavailableError("Host revit-host is unreachable over SSH.")

        with self.assertRaisesRegex(SshUnavailableError, "unreachable over SSH"):
            await RevitChannel(remote).execute(Job.document_info())

    async def test_reports_revit_not_running(self) -> None:
        remote = FakeRemoteHost()
        remote.prepare_error = RevitNotRunningError("Revit is not running on host revit-host.")

        with self.assertRaisesRegex(RevitNotRunningError, "Revit is not running"):
            await RevitChannel(remote).execute(Job.document_info())

    async def test_reports_activation_failure(self) -> None:
        remote = FakeRemoteHost()
        remote.activation_error = ActivationError(
            "Failed to activate the Revit window through the ActivateRevit task."
        )

        with self.assertRaisesRegex(ActivationError, "ActivateRevit"):
            await RevitChannel(remote).execute(Job.document_info())

        self.assertIsNotNone(remote.written_name)
        self.assertIn(remote.written_name, remote.deleted_names)

    async def test_reports_measured_job_pickup_timeout_and_keeps_trigger(self) -> None:
        remote = FakeRemoteHost()
        remote.trigger_taken = False
        remote.trigger_present = True
        remote.activation_attempts = 1
        remote.pickup_elapsed_seconds = 7.2

        with self.assertRaises(JobPickupTimeoutError) as raised:
            await RevitChannel(remote).execute(Job.document_info(), pickup_timeout_seconds=7)

        message = str(raised.exception)
        self.assertIn("Job was not picked up within 7.2 s", message)
        self.assertIn("Revit activation attempts: 1", message)
        self.assertIn("job file is still present", message)
        self.assertIn("may still execute later", message)
        self.assertNotIn("trigger.txt", remote.deleted_names)

    async def test_undo_response_timeout_has_action_advice(self) -> None:
        remote = FakeRemoteHost()
        remote.response_name = None
        result = await RevitChannel(remote).execute(
            Job("undo-last", {"command": "undo-last"}), timeout_seconds=9
        )
        self.assertEqual(result["errorCode"], "outcome_unknown")
        self.assertFalse(result["retryable"])
        self.assertIn(f"call revit_jobs with job_id {result['jobId']}", result["error"])
        self.assertIn(
            "The action may have executed. Inspect the model before retrying.",
            result["warnings"][0],
        )
        self.assertNotIn("increase timeout_seconds", str(result))
        self.assertRegex(result["jobId"], "^[0-9a-f]{32}$")

    async def test_cancel_read_only_refusal_returns_normal_result(self) -> None:
        from unittest.mock import AsyncMock

        from revit_model_mcp.revit_channel import ReadOnlyRefusedError

        remote = FakeRemoteHost()
        remote.cancel_job = AsyncMock(
            side_effect=ReadOnlyRefusedError("Workstation refused cancellation.")
        )
        response = await RevitChannel(remote).execute(
            Job("jobs", {"fetchJobId": "a" * 32, "requestCancellation": True})
        )
        self.assertEqual(
            response,
            {
                "success": False,
                "command": "jobs",
                "error": "read-only mode",
                "errorCode": "read_only",
            },
        )

    async def test_file_gate_cancel_refusal_is_normal_result(self) -> None:
        from unittest.mock import AsyncMock

        from revit_model_mcp.ssh_host import RemoteCommandError

        remote = FakeRemoteHost()
        remote.cancel_job = AsyncMock(
            side_effect=RemoteCommandError(1, "PowerShell: read-only mode")
        )
        job = Job("jobs", {"fetchJobId": "a" * 32, "requestCancellation": True})
        response = await RevitChannel(remote).execute(job)
        self.assertEqual(
            response,
            {
                "success": False,
                "command": "jobs",
                "error": "read-only mode",
                "errorCode": "read_only",
            },
        )
        remote.cancel_job.side_effect = RemoteCommandError(1, "Transport disconnected.")
        with self.assertRaisesRegex(RemoteCommandError, "Transport disconnected"):
            await RevitChannel(remote).execute(job)

    async def test_reports_response_timeout_for_long_command(self) -> None:
        remote = FakeRemoteHost()
        remote.response_name = None

        with self.assertRaises(ResponseTimeoutError) as raised:
            await RevitChannel(remote).execute(
                Job.view_elements("Level 1 Plan", limit=100), timeout_seconds=9
            )

        self.assertIn("The add-in picked up jobId=", str(raised.exception))
        self.assertIn("may still execute", str(raised.exception))
        self.assertIn("increase timeout_seconds", str(raised.exception))

    async def test_propagates_plugin_error_and_cleans_response(self) -> None:
        remote = FakeRemoteHost()
        remote.response_content = json.dumps(
            {
                "command": "document-info",
                "success": False,
                "message": "The add-in is busy.",
                "elapsedMs": 2,
            }
        )

        with self.assertRaises(PluginResponseError) as raised:
            await RevitChannel(remote).execute(Job.document_info())

        self.assertEqual(str(raised.exception), "The add-in is busy.")
        self.assertIn(remote.response_name, remote.deleted_names)

    async def test_retries_unparseable_response(self) -> None:
        remote = FakeRemoteHost()
        remote.finish_job = AsyncMock(side_effect=[("{broken", None), (SUCCESS_RESPONSE, None)])
        with patch("revit_model_mcp.revit_channel.asyncio.sleep", new=AsyncMock()):
            response = await RevitChannel(remote).execute(Job.document_info())
        self.assertTrue(response["success"])
        self.assertEqual(remote.finish_job.await_count, 2)

    async def test_returns_response_and_cleans_temporary_files(self) -> None:
        remote = FakeRemoteHost()

        response = await RevitChannel(remote).execute(Job.document_info(), timeout_seconds=120)

        self.assertEqual(response["data"]["viewCount"], 84)
        self.assertEqual(
            remote.events,
            [
                "prepare",
                "pickup",
                "response",
                "finish",
                "delete",
            ],
        )
        payload = json.loads(remote.written_content or "{}")
        self.assertEqual(payload["command"], "document-info")
        self.assertRegex(payload["correlationId"], r"^[0-9a-f]{32}$")
        self.assertEqual(remote.written_name, f"mcp_{payload['correlationId']}.tmp")
        self.assertEqual(remote.published_name, remote.written_name)
        self.assertIn(remote.written_name, remote.deleted_names)
        self.assertIn(remote.response_name, remote.deleted_names)
        self.assertNotIn("trigger.txt", remote.deleted_names)
        self.assertEqual(remote.pickup_timeout, DEFAULT_PICKUP_TIMEOUT_SECONDS)
        self.assertEqual(remote.response_timeout, 120)
        connection_events = remote.events
        self.assertEqual(len(connection_events), 5)
        self.assertLessEqual(len(connection_events), RELAY_CONNECTION_LIMIT)

    async def test_returns_result_when_cleanup_fails(self) -> None:
        remote = FakeRemoteHost()
        remote.delete_files = AsyncMock(side_effect=RevitChannelError("ssh dropped"))

        with self.assertLogs("revit_model_mcp.revit_channel", "WARNING") as logs:
            result = await RevitChannel(remote).execute(Job.document_info())

        self.assertEqual(result, json.loads(SUCCESS_RESPONSE))
        self.assertIn("ssh dropped", logs.output[0])
        remote.delete_files.assert_awaited_once()

    async def test_preserves_response_timeout_when_cleanup_fails(self) -> None:
        remote = FakeRemoteHost()
        remote.response_name = None
        remote.delete_files = AsyncMock(side_effect=RevitChannelError("ssh dropped"))

        with self.assertLogs("revit_model_mcp.revit_channel", "WARNING") as logs:
            with self.assertRaises(ResponseTimeoutError):
                await RevitChannel(remote).execute(Job.document_info())

        self.assertIn("ssh dropped", logs.output[0])
        remote.delete_files.assert_awaited_once()

    async def test_serializes_parallel_calls_to_the_single_trigger(
        self,
    ) -> None:
        events: list[str] = []

        class BlockingRemote(FakeRemoteHost):
            async def prepare_job(self, name: str, content: str, command: str) -> set[str]:
                events.append("prepare")
                await asyncio.sleep(0.01)
                return await super().prepare_job(name, content, command)

            async def delete_files(self, names: list[str]) -> None:
                events.append("delete")
                await super().delete_files(names)

        remote = BlockingRemote()
        channel = RevitChannel(remote)

        await asyncio.gather(
            channel.execute(Job.document_info()),
            channel.execute(Job.document_info()),
        )

        self.assertEqual(events, ["prepare", "delete", "prepare", "delete"])


class HostConfigurationTests(unittest.IsolatedAsyncioTestCase):
    async def test_batch_create_transfers_long_unicode_state_on_stdin(self) -> None:
        run_id = "a" * 32
        state = json.dumps(
            {
                "runId": run_id,
                "status": 0,
                "cancelRequested": False,
                "years": [2024, 2025, 2026],
                "parameterRules": [
                    {"category": "Walls", "parameter": "Mark"},
                    {"category": "Doors", "parameter": "Comments"},
                ],
                "models": [
                    {
                        "path": f"C:\\Models\\Проект 東京 {number:02d}\\" + "Модель " * 12 + ".rvt",
                        "status": 0,
                        "phaseTimingsMs": {},
                    }
                    for number in range(13)
                ],
            },
            ensure_ascii=False,
        )
        encoded_state = base64.b64encode(state.encode("utf-8")).decode("ascii")
        self.assertGreater(len(base64.b64encode(encoded_state.encode("utf-16le"))), 8191)

        for local in (False, True):
            with self.subTest(local=local):
                host = SshPowerShellHost("local" if local else "revit-host", local=local)
                process = FakeSshProcess(0)
                with patch(
                    "revit_model_mcp.ssh_host.asyncio.create_subprocess_exec",
                    AsyncMock(return_value=process),
                ) as start:
                    await host.batch_create(run_id, state)

                command = start.call_args.args
                script = base64.b64decode(command[-1]).decode("utf-16le")
                self.assertEqual(command[0], "powershell.exe" if local else "ssh")
                self.assertLess(len(command[-1]), 8191)
                self.assertNotIn(encoded_state, script)
                self.assertNotIn("Проект", script)
                self.assertIn("[Console]::OpenStandardInput().CopyTo($stream)", script)
                self.assertIn("[IO.File]::Move($temporary, $target)", script)
                self.assertIn("Batch run already exists.", script)
                self.assertIn("Remove-Item -LiteralPath $run", script)
                self.assertEqual(start.call_args.kwargs["stdin"], asyncio.subprocess.PIPE)
                self.assertEqual(process.input, state.encode("utf-8"))

    async def test_successful_muxed_ssh_updates_shared_last_success(self) -> None:
        host = SshPowerShellHost("revit-host")
        process = FakeSshProcess(0, stdout=b"ok")
        with (
            tempfile.TemporaryDirectory() as runtime,
            patch.dict(os.environ, {"XDG_RUNTIME_DIR": runtime, "REVIT_MCP_SSH_MUX": "1"}),
            patch(
                "revit_model_mcp.ssh_host.asyncio.create_subprocess_exec",
                AsyncMock(return_value=process),
            ),
        ):
            self.assertEqual(await host._run("'ok'"), "ok")

        self.assertIsNotNone(host._last_successful_ssh_time[0])
        self.assertIs(
            host._for_instance(instance_status())._last_successful_ssh_time,
            host._last_successful_ssh_time,
        )

    async def test_local_mode_runs_powershell_without_ssh(self) -> None:
        host = SshPowerShellHost("local", local=True)
        process = FakeSshProcess(0, stdout=b"ok")
        with patch(
            "revit_model_mcp.ssh_host.asyncio.create_subprocess_exec",
            AsyncMock(return_value=process),
        ) as start:
            result = await host._run("'ok'")
        self.assertEqual(result, "ok")
        self.assertEqual(start.call_args.args[0], "powershell.exe")
        self.assertNotIn("ssh", start.call_args.args)
        self.assertEqual(base64.b64decode(start.call_args.args[-1]).decode("utf-16le"), "'ok'")

    async def test_missing_activation_task_only_checks_trigger(self) -> None:
        host = SshPowerShellHost()
        host._published_job_file = "job_test.json"

        async def poll(script, pending, timeout, **kwargs):
            self.assertNotIn("schtasks", script(61))
            return "gone", 1, 61

        host._poll_for_change = poll
        with patch("revit_model_mcp.ssh_host.ACTIVATION_TASK", ""):
            status = await host.wait_until_trigger_is_gone(120)
        self.assertEqual(status.activation_attempts, 0)

    def test_channel_and_task_paths_escape_powershell_quotes(self) -> None:
        import os

        from revit_model_mcp.ssh_host import _ps_directory

        with patch.dict(os.environ, {"REVIT_MCP_CHANNEL_DIR": "C:\\User's channel"}):
            self.assertEqual(_ps_directory(), "'C:\\User''s channel'")
        with patch("revit_model_mcp.ssh_host.ACTIVATION_TASK", "User's task"):
            self.assertIn("'User''s task'", SshPowerShellHost()._activation_script())

    def test_powershell_quotes_each_unicode_single_quote(self) -> None:
        for quote in ("\u2018", "\u2019", "\u201a", "\u201b"):
            self.assertEqual(_ps_quote(f"before{quote}after"), f"before{quote}{quote}after")


def test_ssh_command_reuses_private_runtime_directory(monkeypatch, tmp_path):
    _mux_directory.cache_clear()
    monkeypatch.chdir(tmp_path)
    directory = Path("runtime")
    directory.mkdir(mode=0o755)
    monkeypatch.setenv("XDG_RUNTIME_DIR", str(directory))
    monkeypatch.delenv("REVIT_MCP_SSH_MUX", raising=False)
    monkeypatch.delenv("REVIT_MCP_SSH_OPTIONS", raising=False)
    host = SshPowerShellHost("revit-host")

    command = host._build_command("'ok'")

    assert command == [
        "ssh",
        "-o",
        "BatchMode=yes",
        "-o",
        "ConnectTimeout=45",
        "-T",
        "-n",
        "-a",
        "-x",
        "-o",
        "ClearAllForwardings=yes",
        "-o",
        "ForwardAgent=no",
        "-o",
        "ForwardX11=no",
        "-o",
        "PermitLocalCommand=no",
        "-o",
        "ServerAliveInterval=15",
        "-o",
        "ServerAliveCountMax=3",
        "-o",
        "ControlMaster=auto",
        "-o",
        f"ControlPath={directory}/mux-%C",
        "-o",
        "ControlPersist=600",
        "--",
        "revit-host",
        "powershell.exe",
        "-NoProfile",
        "-NonInteractive",
        "-EncodedCommand",
        base64.b64encode("'ok'".encode("utf-16le")).decode("ascii"),
    ]
    assert host._build_command("'ok'") == command
    if os.name != "nt":
        assert stat.S_IMODE(directory.stat().st_mode) == 0o700


def test_ssh_command_falls_back_to_user_cache(monkeypatch, tmp_path):
    _mux_directory.cache_clear()
    monkeypatch.chdir(tmp_path)
    monkeypatch.delenv("XDG_RUNTIME_DIR", raising=False)
    monkeypatch.delenv("REVIT_MCP_SSH_MUX", raising=False)
    monkeypatch.delenv("REVIT_MCP_SSH_OPTIONS", raising=False)
    monkeypatch.setattr("revit_model_mcp.ssh_host.tempfile.gettempdir", lambda: "/tmp")
    with patch("revit_model_mcp.ssh_host.Path.home", return_value=Path(".")):
        command = SshPowerShellHost()._build_command("'ok'")
    directory = Path(".") / ".cache" / "revit-model-mcp"
    assert f"ControlPath={directory}/mux-%C" in command
    assert directory.is_dir()
    if os.name != "nt":
        assert stat.S_IMODE(directory.stat().st_mode) == 0o700
    _mux_directory.cache_clear()


@pytest.mark.skipif(os.name == "nt", reason="Windows does not use the Unix ownership check")
def test_ssh_command_disables_mux_for_symlink(monkeypatch):
    with tempfile.TemporaryDirectory(prefix="rmm-", dir="/tmp") as root:
        directory = Path(root) / "runtime"
        target = Path(root) / "target"
        target.mkdir(mode=0o755)
        original_mode = stat.S_IMODE(target.stat().st_mode)
        directory.symlink_to(target, target_is_directory=True)
        monkeypatch.setenv("XDG_RUNTIME_DIR", str(directory))
        monkeypatch.delenv("REVIT_MCP_SSH_MUX", raising=False)
        command = SshPowerShellHost()._build_command("'ok'")
        assert "ControlMaster=auto" not in command
        assert stat.S_IMODE(target.stat().st_mode) == original_mode


@pytest.mark.skipif(not hasattr(os, "getuid"), reason="Unix user IDs are unavailable")
def test_ssh_command_disables_mux_for_foreign_owner(monkeypatch):
    with tempfile.TemporaryDirectory(prefix="rmm-", dir="/tmp") as root:
        directory = Path(root) / "runtime"
        directory.mkdir(mode=0o755)
        details = os.lstat(directory)
        original_mode = stat.S_IMODE(details.st_mode)
        monkeypatch.setenv("XDG_RUNTIME_DIR", str(directory))
        monkeypatch.delenv("REVIT_MCP_SSH_MUX", raising=False)
        with patch(
            "revit_model_mcp.ssh_host.os.lstat",
            return_value=SimpleNamespace(st_mode=details.st_mode, st_uid=os.getuid() + 1),
        ):
            command = SshPowerShellHost()._build_command("'ok'")
        assert "ControlMaster=auto" not in command
        assert stat.S_IMODE(directory.stat().st_mode) == original_mode


def test_ssh_command_shortens_socket_path_above_86_bytes(monkeypatch, tmp_path):
    monkeypatch.chdir(tmp_path)
    long_runtime = Path("x" * 42)
    monkeypatch.setenv("XDG_RUNTIME_DIR", str(long_runtime))
    monkeypatch.delenv("REVIT_MCP_SSH_MUX", raising=False)
    with patch("revit_model_mcp.ssh_host.Path.home", return_value=Path(".")):
        command = SshPowerShellHost()._build_command("'ok'")
    assert f"ControlPath={Path('.') / '.cache' / 'rmm'}/mux-%C" in command
    assert not long_runtime.exists()


def test_ssh_command_disables_forwarding_before_user_options(monkeypatch):
    monkeypatch.setenv("REVIT_MCP_SSH_MUX", "0")
    monkeypatch.setenv("REVIT_MCP_SSH_OPTIONS", "-o ForwardAgent=yes -o ForwardX11=yes")
    command = SshPowerShellHost("revit-host")._build_command("'ok'")
    assert command.index("ClearAllForwardings=yes") < command.index("ForwardAgent=yes")
    assert command.index("ForwardAgent=no") < command.index("ForwardAgent=yes")
    assert command.index("ForwardX11=no") < command.index("ForwardX11=yes")
    assert command[5:9] == ["-T", "-n", "-a", "-x"]


def test_ssh_command_can_disable_mux_and_append_options(monkeypatch):
    monkeypatch.setenv("REVIT_MCP_SSH_MUX", "0")
    monkeypatch.setenv("REVIT_MCP_SSH_OPTIONS", '-p 2222 -o "IdentityFile=/keys/revit key"')
    with patch("revit_model_mcp.ssh_host.Path.mkdir") as mkdir:
        command = SshPowerShellHost("revit-host")._build_command("'ok'")
    mkdir.assert_not_called()
    assert not any(option.startswith("Control") for option in command)
    assert command[21:28] == [
        "-p",
        "2222",
        "-o",
        "IdentityFile=/keys/revit key",
        "--",
        "revit-host",
        "powershell.exe",
    ]


def test_ssh_command_without_usable_mux_directory_is_unmuxed(tmp_path, monkeypatch):
    _mux_directory.cache_clear()
    monkeypatch.chdir(tmp_path)
    monkeypatch.setenv("XDG_RUNTIME_DIR", "runtime")
    monkeypatch.delenv("REVIT_MCP_SSH_MUX", raising=False)
    monkeypatch.delenv("REVIT_MCP_SSH_OPTIONS", raising=False)
    with patch("revit_model_mcp.ssh_host.Path.mkdir", side_effect=OSError):
        command = SshPowerShellHost("revit-host")._build_command("'ok'")
    assert "ControlMaster=auto" not in command
    _mux_directory.cache_clear()


def test_ssh_extra_options_follow_mux_options(monkeypatch, tmp_path):
    _mux_directory.cache_clear()
    monkeypatch.chdir(tmp_path)
    monkeypatch.setenv("XDG_RUNTIME_DIR", "runtime")
    monkeypatch.delenv("REVIT_MCP_SSH_MUX", raising=False)
    monkeypatch.setenv("REVIT_MCP_SSH_OPTIONS", "-o ServerAliveInterval=30")
    command = SshPowerShellHost("revit-host")._build_command("'ok'")
    assert command[24:30] == [
        "ControlPersist=600",
        "-o",
        "ServerAliveInterval=30",
        "--",
        "revit-host",
        "powershell.exe",
    ]


def test_local_command_ignores_ssh_settings(monkeypatch):
    monkeypatch.setenv("REVIT_MCP_SSH_OPTIONS", "'invalid shell quoting")
    with patch("revit_model_mcp.ssh_host.Path.mkdir") as mkdir:
        command = SshPowerShellHost(local=True)._build_command("'ok'")
    mkdir.assert_not_called()
    assert command[:4] == ["powershell.exe", "-NoProfile", "-NonInteractive", "-EncodedCommand"]
    assert "-n" not in command


def test_ssh_command_detaches_stdin_only_without_input(monkeypatch):
    monkeypatch.delenv("REVIT_MCP_SSH_OPTIONS", raising=False)
    host = SshPowerShellHost("revit-host")
    command = host._build_command("'ok'")
    assert command[command.index("-T") + 1] == "-n"
    assert command.index("-n") < command.index("revit-host")
    assert host._build_command("'ok'", takes_input=True) == [
        argument for argument in command if argument != "-n"
    ]
    assert SshPowerShellHost(local=True)._build_command("'ok'", takes_input=True) == (
        SshPowerShellHost(local=True)._build_command("'ok'")
    )


if __name__ == "__main__":
    unittest.main()


@unittest.skipUnless(
    shutil.which("pwsh"), "PowerShell is required for file selection integration tests"
)
class ResponseSelectionTests(unittest.IsolatedAsyncioTestCase):
    async def test_selects_matching_id_and_ignores_uncorrelated_tmp_and_other_ids(self):
        with tempfile.TemporaryDirectory() as directory:

            async def run_script(script, timeout_seconds=60):
                process = await asyncio.create_subprocess_exec(
                    shutil.which("pwsh"),
                    "-NoProfile",
                    "-NonInteractive",
                    "-Command",
                    script,
                    stdout=asyncio.subprocess.PIPE,
                    stderr=asyncio.subprocess.PIPE,
                )
                stdout, stderr = await process.communicate()
                self.assertEqual(process.returncode, 0, stderr.decode())
                return stdout.decode().strip()

            def publish(name, identity=None):
                body = {"command": "ping", "success": True, "partial": False, "data": "pong"}
                if identity is not None:
                    body["correlationId"] = identity
                Path(directory, name).write_text(json.dumps(body))
                return name

            for index in range(500):
                publish(f"response_20260916_120000_000_ping_old-{index}.json", f"old-{index}")
            own = publish("response_20260916_120000_000_ping_job-24.json", "job-24")
            uncorrelated = publish("response_20260916_120001_000_ping_01.json")
            publish("response_20260916_120002_000_ping_other-job.json", "other-job")
            Path(directory, "response_20260916_120003_000_ping_job-24.json.tmp").write_text(
                "{broken"
            )
            with patch.dict(os.environ, {"REVIT_MCP_CHANNEL_DIR": directory}):
                for local in (False, True):
                    host = SshPowerShellHost("local" if local else "test-host")
                    host._run = AsyncMock(side_effect=run_script)
                    self.assertEqual(
                        await host.wait_for_new_response("ping", set(), 10, "job-24"), own
                    )
                    self.assertIsNone(
                        await host.wait_for_new_response("ping", {own}, 0.05, "job-24")
                    )
                    content, artifact = await host.finish_job(own, [], False, None)
                    self.assertEqual(json.loads(content)["correlationId"], "job-24")
                    self.assertIsNone(artifact)
                Path(directory, own).unlink()
                Path(directory, uncorrelated).unlink()
                # A matching JSON id also works with an old filename.
                parsed = publish("response_20260916_120004_000_ping.json", "job-24")
                self.assertEqual(
                    await host.wait_for_new_response("ping", set(), 10, "job-24"), parsed
                )
                Path(directory, parsed).unlink()
                self.assertIsNone(await host.wait_for_new_response("ping", set(), 2, "job-24"))


def test_jobs_payload_has_no_cancellation():
    assert Job.jobs().payload == {"command": "jobs"}


def instance_status(process_id=42, title="Structural", **extra):
    return {
        "processId": process_id,
        "documentTitle": title,
        "documentPath": rf"C:\Models\{title}.rvt",
        "revitVersion": "2024",
        "updatedUtc": "2026-09-16T00:00:00Z",
        "startedUtc": "2026-09-15T23:00:00.0000000Z",
        "fileChannelVersion": 2,
        "httpPort": None,
        "addinVersion": package_version(),
        "commands": ["ping", "document-info"],
        **extra,
    }


def encode_discovery_payload(package):
    return base64.b64encode(json.dumps(package, ensure_ascii=False).encode("utf-8")).decode("ascii")


def test_ssh_heartbeat_preserves_addin_compatibility_fields():
    now = datetime.now(timezone.utc)
    status = instance_status(
        updatedUtc=now.isoformat(),
        addinVersion="0.6.0",
        protocolVersion=1,
        commands=["ping", "document-info"],
    )
    package = {
        "processes": [{"processId": 42, "revitVersion": "2024"}],
        "files": [{"name": "instance_42.json", "content": json.dumps(status)}],
    }
    instance = _parse_instance_package(package, "", now)[0]
    assert instance["addinVersion"] == "0.6.0"
    assert instance["protocolVersion"] == 1
    assert instance["commands"] == ["ping", "document-info"]
    assert instance["pluginResponding"] is False


@pytest.mark.parametrize(
    ("raw", "expected"),
    [
        (r'"\ud800"', "\ufffd"),
        (r'"a\uDFFFb"', "a\ufffdb"),
        (r'"\ud83d\ude00"', "\U0001f600"),
        (r'"\ud83d\ud83d\uDE00\ude00"', "\ufffd\U0001f600\ufffd"),
        (r'"C:\\ud800\\\ud800\n"', "C:\\ud800\\\ufffd\n"),
        (r'{"\ud800": ["\udc00"]}', {"\ufffd": ["\ufffd"]}),
    ],
)
def test_load_answer_replaces_only_broken_pairs(raw, expected):
    assert load_answer(raw) == expected
    assert load_answer(b"\xef\xbb\xbf" + raw.encode()) == expected


def test_file_channel_answers_have_no_broken_unicode():
    answer = {"command": "ping", "success": True, "data": "\ud800"}
    host = SshPowerShellHost()
    host._run = AsyncMock(
        return_value=base64.b64encode(json.dumps(answer).encode("utf-8")).decode("ascii")
    )
    assert asyncio.run(host.fetch_job("a" * 32))["data"] == "\ufffd"

    now = datetime.now(timezone.utc)
    status = {**instance_status(42, "Tower \ud800"), "updatedUtc": now.isoformat()}
    package = {
        "processes": [{"processId": 42, "revitVersion": "2026"}],
        "files": [{"name": "instance_42.json", "content": json.dumps(status)}],
    }
    assert _parse_instance_package(package, "", now)[0]["documentTitle"] == "Tower \ufffd"


class MatchesDocumentAndResolveInstanceTests(unittest.TestCase):
    def test_matches_document_searches_v3_documents_list(self):
        instance = {
            "processId": 1,
            "documentTitle": "",
            "documentPath": "",
            "documents": [
                {"title": "Structural.rvt", "path": r"C:\Models\Structural.rvt", "isActive": True},
                {
                    "title": "Architectural.rvt",
                    "path": r"C:\Models\Architectural.rvt",
                    "isActive": False,
                },
            ],
        }
        self.assertTrue(matches_document(instance, "structural"))
        self.assertTrue(matches_document(instance, "Architectural.rvt"))
        self.assertFalse(matches_document(instance, "Mechanical"))

    def test_resolve_instance_prefers_an_exact_title_or_file_name(self):
        annex = {"processId": 1, "documentTitle": "Tower annex", "documentPath": ""}
        tower = {
            "processId": 2,
            "documentTitle": "Other",
            "documentPath": "",
            "documents": [{"title": "Tower", "path": r"C:\Models\Central.rvt"}],
        }
        for reference in ("Tower", " tower.RVT ", "central", "Central.rvt"):
            with self.subTest(reference=reference):
                self.assertIs(resolve_instance([annex, tower], reference), tower)
        self.assertIs(resolve_instance([annex, tower], "annex"), annex)
        with self.assertRaisesRegex(RevitChannelError, "ambiguous.*pid 1.*pid 2"):
            resolve_instance([annex, tower], "Tow")
        with self.assertRaisesRegex(RevitChannelError, "ambiguous.*pid 2.*pid 3"):
            resolve_instance([annex, tower, {"processId": 3, "documentTitle": "TOWER"}], "Tower")

    def test_resolve_instance_keeps_sharp_s_different_like_the_add_in(self):
        first = {"processId": 1, "documentTitle": "Straße annex"}
        second = {
            "processId": 2,
            "documentTitle": "STRASSE",
            "documents": [{"title": "Straße station", "path": ""}],
        }
        with self.assertRaisesRegex(RevitChannelError, "ambiguous.*pid 1.*pid 2"):
            resolve_instance([first, second], "Straße")

    def test_resolve_instance_with_equal_titles_asks_for_an_id(self):
        first = {"processId": 1, "documentTitle": "house"}
        second = {"processId": 2, "documentTitle": "house"}
        with self.assertRaises(RevitChannelError) as error:
            resolve_instance([first, second], "house")
        message = str(error.exception)
        self.assertIn(
            "document ID from revit_documents, or process_id if this tool has it", message
        )
        self.assertNotIn("unique title", message)

    def test_resolve_instance_single_instance_always_wins(self):
        instance = {"processId": 42}
        self.assertEqual(resolve_instance([instance], None), instance)
        self.assertEqual(resolve_instance([instance], "Anything"), instance)

    def test_resolve_instance_no_document_lists_running_instances(self):
        with self.assertRaisesRegex(
            RevitChannelError, r"pid 1 \(Structural\); pid 2 \(Architectural\)"
        ):
            resolve_instance(
                [
                    {"processId": 1, "documentTitle": "Structural"},
                    {"processId": 2, "documentTitle": "Architectural"},
                ],
                None,
            )

    def test_resolve_instance_without_instances_says_none_found(self):
        with self.assertRaisesRegex(RevitChannelError, "No running Revit instance with the add-in"):
            resolve_instance([], None)


class InstanceRoutingTests(unittest.IsolatedAsyncioTestCase):
    async def test_discovery_rejects_invalid_started_utc(self):
        now = datetime.now(timezone.utc)
        host = SshPowerShellHost()
        bad = instance_status(startedUtc="2026-09-15T23:00:00\u2019; exit 1")
        host._run = AsyncMock(
            return_value=encode_discovery_payload(
                {
                    "processes": [{"processId": 42, "revitVersion": "2024"}],
                    "files": [
                        {
                            "name": "instance_42.json",
                            "content": json.dumps({**bad, "updatedUtc": now.isoformat()}),
                        }
                    ],
                }
            )
        )

        instances = await host._discover_instances()

        self.assertEqual(len(instances), 1)
        self.assertNotIn("startedUtc", instances[0])
        host._run.assert_awaited_once()

    async def test_discovery_preserves_valid_started_utc(self):
        now = datetime.now(timezone.utc)
        host = SshPowerShellHost()
        status = instance_status(startedUtc="2026-09-16T01:00:00.1234567+02:00")
        host._run = AsyncMock(
            return_value=encode_discovery_payload(
                {
                    "processes": [{"processId": 42, "revitVersion": "2024"}],
                    "files": [
                        {
                            "name": "instance_42.json",
                            "content": json.dumps({**status, "updatedUtc": now.isoformat()}),
                        }
                    ],
                }
            )
        )

        instances = await host._discover_instances()

        self.assertEqual(instances[0]["startedUtc"], status["startedUtc"])

    async def test_discovery_decodes_utf8_payload_with_cyrillic_names(self):
        host = SshPowerShellHost()
        status = instance_status(
            title="Жилой дом",
            documentPath=r"C:\Модели\Жилой дом.rvt",
            updatedUtc=datetime.now(timezone.utc).isoformat(),
        )
        host._run = AsyncMock(
            return_value=encode_discovery_payload(
                {
                    "processes": [{"processId": 42, "revitVersion": "2024"}],
                    "files": [
                        {
                            "name": "instance_42.json",
                            "content": json.dumps(status, ensure_ascii=False),
                        }
                    ],
                }
            )
        )

        instances = await host._discover_instances()

        self.assertEqual(instances[0]["documentTitle"], "Жилой дом")
        self.assertEqual(instances[0]["documentPath"], r"C:\Модели\Жилой дом.rvt")
        self.assertEqual(await host.list_revit_instances("Жилой"), instances)

    async def test_discovery_script_encodes_payload_as_base64_utf8(self):
        host = SshPowerShellHost()
        host._run = AsyncMock(return_value=encode_discovery_payload({"processes": [], "files": []}))

        await host._discover_instances()

        script = host._run.await_args.args[0]
        self.assertIn("[Text.Encoding]::UTF8.GetBytes", script)
        self.assertIn("[Convert]::ToBase64String", script)

    async def test_discovery_rejects_invalid_base64_payload(self):
        host = SshPowerShellHost()
        host._run = AsyncMock(return_value="not base64!")

        with self.assertRaisesRegex(
            ResponseParseError, "Revit instance list could not be parsed"
        ) as caught:
            await host._discover_instances()
        self.assertIsInstance(caught.exception.__cause__, binascii.Error)

    async def test_prepare_preserves_seventh_started_utc_digit(self):
        started_utc = "2026-09-15T23:00:00.1234567Z"
        host = SshPowerShellHost()._for_instance(instance_status(startedUtc=started_utc))
        host._run = AsyncMock(return_value='{"revitRunning":true,"responses":[],"published":true}')

        await host.prepare_job(
            "mcp_test.tmp", '{"command":"ping","jobId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}', "ping"
        )

        script = host._run.await_args.args[0]
        self.assertIn(f"[DateTime]::Parse('{started_utc}')", script)

    def test_rejects_started_utc_with_excess_precision(self):
        with self.assertRaisesRegex(RevitChannelError, "invalid startup identity"):
            SshPowerShellHost()._for_instance(
                instance_status(startedUtc="2026-09-15T23:00:00.12345678Z")
            )

    async def test_directed_reads_pin_pid_identity_and_directory(self):
        host = SshPowerShellHost()
        original = instance_status()
        host._discover_instances = AsyncMock(
            return_value=[original, instance_status(84, "Architectural")]
        )
        with patch.object(SshPowerShellHost, "_handshake", AsyncMock()) as handshake:
            selected, job = await host.select_job(
                Job.document_info().for_document("Structural.rvt")
            )
        handshake.assert_awaited_once()
        self.assertEqual(job.payload["targetProcessId"], 42)
        self.assertIn(r"instances\42", selected._directory)
        original["startedUtc"] = "replacement"
        host._discover_instances.return_value = [instance_status(84)]
        await host._discover_instances()
        self.assertNotEqual(selected._instance["startedUtc"], "replacement")
        self.assertIn(r"instances\42", selected._directory)
        self.assertEqual(host._directory, host._root_directory)

    async def test_explicit_pid_selects_exact_instance_and_rejects_contradiction(self):
        host = SshPowerShellHost()
        host._discover_instances = AsyncMock(
            return_value=[instance_status(42, "Structural"), instance_status(84, "Architectural")]
        )
        with patch.object(SshPowerShellHost, "_handshake", AsyncMock()):
            selected, job = await host.select_job(Job.document_info().for_process(84))
            self.assertEqual(selected._instance["processId"], 84)
            self.assertEqual(job.payload["targetProcessId"], 84)
            with self.assertRaisesRegex(RevitChannelError, "not open in Revit process 84"):
                await host.select_job(
                    Job.document_info().for_document("Structural").for_process(84)
                )
            with self.assertRaisesRegex(RevitChannelError, "absent or ambiguous"):
                await host.select_job(Job.document_info().for_process(99))
        for value in (0, -1, True, "84"):
            with self.assertRaisesRegex(RevitChannelError, "strict positive"):
                Job.document_info().for_process(value)

    async def test_zero_many_and_undirected_matches_fail_before_publish(self):
        for document, message in [
            ("Missing", "No running"),
            ("Model", "ambiguous"),
            (None, "Several Revit instances"),
        ]:
            with self.subTest(document=document):
                host = SshPowerShellHost()
                host._discover_instances = AsyncMock(
                    return_value=[instance_status(42, "Model A"), instance_status(84, "Model B")]
                )
                with patch.object(SshPowerShellHost, "prepare_job", AsyncMock()) as prepare:
                    with self.assertRaisesRegex(RevitChannelError, message):
                        await RevitChannel(host).execute(Job.document_info().for_document(document))
                prepare.assert_not_awaited()

    async def test_actions_refuse_a_unique_title_match_across_processes(self):
        host = SshPowerShellHost()
        host._discover_instances = AsyncMock(
            return_value=[instance_status(), {"processId": 84, "pluginResponding": False}]
        )
        with patch.object(SshPowerShellHost, "_handshake", AsyncMock()) as handshake:
            with self.assertRaisesRegex(RevitChannelError, "exact document ID"):
                await host.select_job(
                    Job("delete", {"command": "delete", "targetDocument": "Structural"})
                )
        handshake.assert_not_awaited()

    async def test_actions_require_one_process_without_a_document(self):
        host = SshPowerShellHost()
        host._discover_instances = AsyncMock(
            return_value=[instance_status(), {"processId": 84, "pluginResponding": False}]
        )
        with self.assertRaisesRegex(RevitChannelError, "Several Revit instances"):
            await host.select_job(Job("delete", {"command": "delete"}))

    async def test_missing_protocol_is_rejected_without_handshake(self):
        instance = instance_status()
        del instance["fileChannelVersion"]
        host = SshPowerShellHost()
        host._discover_instances = AsyncMock(return_value=[instance])
        with patch.object(SshPowerShellHost, "_handshake", AsyncMock()) as handshake:
            with self.assertRaisesRegex(RevitChannelError, "Model MCP channel is not confirmed"):
                await host.select_job(Job.ping())
            handshake.assert_not_awaited()

    def test_for_instance_requires_version_two(self):
        missing = instance_status()
        del missing["fileChannelVersion"]
        with self.assertRaisesRegex(RevitChannelError, "Model MCP channel is not confirmed"):
            SshPowerShellHost()._for_instance(missing)
        for instance in [
            instance_status(fileChannelVersion=value) for value in (None, 1, 3, "2", True)
        ]:
            with self.subTest(instance=instance):
                with self.assertRaisesRegex(RevitChannelError, "Unsupported file channel version"):
                    SshPowerShellHost()._for_instance(instance)

    async def test_pickup_requires_published_job(self):
        with self.assertRaisesRegex(RevitChannelError, "No job file was published"):
            await SshPowerShellHost().wait_until_trigger_is_gone(1)

    async def test_unconfirmed_and_unknown_protocol_rejected_before_publish(self):
        cases = [
            ({"processId": 42}, "Model MCP channel is not confirmed"),
            (instance_status(startedUtc=""), "startup identity"),
        ]
        cases += [
            (instance_status(fileChannelVersion=value), "Unsupported")
            for value in (3, 1, "2", None)
        ]
        for instance, message in cases:
            with self.subTest(instance=instance):
                host = SshPowerShellHost()
                host._discover_instances = AsyncMock(return_value=[instance])
                host._run = AsyncMock()
                with self.assertRaisesRegex(RevitChannelError, message):
                    await host.select_job(Job.ping())
                host._run.assert_not_awaited()

    async def test_identity_change_and_exited_pid_rejected(self):
        for current in (
            [],
            [instance_status(startedUtc="replacement")],
            [{"processId": 42}],
            [instance_status(fileChannelVersion=3)],
        ):
            host = SshPowerShellHost()._for_instance(instance_status())
            host._discover_instances = AsyncMock(return_value=current)
            with self.assertRaisesRegex(RevitChannelError, "identity changed"):
                await host._verify_identity()

    async def test_previously_pinned_action_does_not_switch_process(self):
        host = SshPowerShellHost()
        host._discover_instances = AsyncMock(return_value=[instance_status(84)])
        with self.assertRaisesRegex(RevitChannelError, "absent or ambiguous"):
            await host.select_job(Job("select", {"command": "select", "targetProcessId": 42}))

    async def test_discovery_keeps_busy_and_timed_out_instances(self):
        for error in (RevitChannelError("busy"), RevitChannelError("handshake timed out")):
            host = SshPowerShellHost()
            host._discover_instances = AsyncMock(
                return_value=[instance_status(), instance_status(84)]
            )
            with patch.object(SshPowerShellHost, "_handshake", AsyncMock(side_effect=error)):
                instances = await host.list_revit_instances()
            self.assertEqual([item["processId"] for item in instances], [42, 84])
            self.assertTrue(all(item["pluginResponding"] is False for item in instances))

    async def test_handshake_requires_correlation_pid_and_stable_identity(self):
        for wrong in ("correlation", "pid", "missing", "identity", None):
            with self.subTest(wrong=wrong):
                host = SshPowerShellHost()._for_instance(instance_status())
                submitted = {}

                async def prepare(name, content, command):
                    submitted.update(json.loads(content))
                    return set()

                async def finish(*args):
                    return json.dumps(
                        {
                            "command": "ping",
                            "success": True,
                            "data": "pong",
                            "correlationId": None
                            if wrong == "missing"
                            else submitted["correlationId"],
                            "responder": {"processId": 84 if wrong == "pid" else 42},
                        }
                    ), None

                host.prepare_job = AsyncMock(side_effect=prepare)
                host.wait_until_trigger_is_gone = AsyncMock(
                    return_value=JobPickupStatus(True, 0, False, 0)
                )
                host.wait_for_new_response = AsyncMock(return_value="response_ping.json")
                host.finish_job = AsyncMock(side_effect=finish)
                host.delete_files = AsyncMock()
                host._discover_instances = AsyncMock(
                    return_value=[instance_status(startedUtc="replacement")]
                    if wrong == "identity"
                    else [instance_status()]
                )
                if wrong == "correlation":
                    host.finish_job = AsyncMock(
                        return_value=(
                            json.dumps({"command": "ping", "correlationId": "late-job"}),
                            None,
                        )
                    )
                    host.wait_for_new_response.side_effect = ["late.json", None]
                    with patch("revit_model_mcp.revit_channel.asyncio.sleep", AsyncMock()):
                        with self.assertRaises(ResponseTimeoutError):
                            await host._handshake()
                    self.assertNotIn("late.json", host.delete_files.await_args.args[0])
                elif wrong:
                    with self.assertRaises(RevitChannelError):
                        await host._handshake()
                else:
                    await host._handshake()
                    self.assertEqual(submitted["targetProcessId"], 42)
                    self.assertEqual(len(submitted["correlationId"]), 32)
                    self.assertEqual(host._discover_instances.await_count, 1)

    async def test_handshake_is_bounded_and_never_deletes_pending_trigger(self):
        host = SshPowerShellHost()._for_instance(instance_status())
        host.prepare_job = AsyncMock(return_value=set())

        async def pending(timeout):
            await asyncio.sleep(10)

        host.wait_until_trigger_is_gone = pending
        host.delete_files = AsyncMock()
        with patch("revit_model_mcp.ssh_host.HANDSHAKE_TIMEOUT_SECONDS", 0.01):
            with self.assertRaisesRegex(RevitChannelError, "handshake timed out"):
                await host._handshake()
        self.assertNotIn("trigger.txt", host.delete_files.await_args.args[0])

    async def test_v2_response_selection_does_not_fall_back_to_legacy(self):
        host = SshPowerShellHost()._for_instance(instance_status())
        host._poll_for_change = AsyncMock(return_value=(None, 1, 0))
        await host.wait_for_new_response("ping", set(), 1, "fresh-id")
        script = host._poll_for_change.await_args.args[0]
        self.assertIn(r"instances\42", script)
        self.assertIn("$candidate = $matched", script)
        self.assertNotIn("$legacy", script)
        self.assertIn("$file.Name.EndsWith('_fresh-id.json')", script)
        self.assertNotIn("$response.command -eq", script)


class PowerShellIsolationTests(unittest.IsolatedAsyncioTestCase):
    async def test_real_file_operations_remain_in_selected_pid_directory(self):
        import shutil
        import tempfile
        from pathlib import Path

        executable = shutil.which("pwsh")
        if not executable:
            self.skipTest("PowerShell is not installed")
        with tempfile.TemporaryDirectory() as root:
            host = SshPowerShellHost(local=True)
            host._root_directory = "'" + root.replace("'", "''") + "'"
            scripts = []

            async def run(script, timeout_seconds=60, *, input=None):
                scripts.append(script)
                prefix = "function Get-Process { @([pscustomobject]@{Id=42}, [pscustomobject]@{Id=84}) }; "
                process = await asyncio.create_subprocess_exec(
                    executable,
                    "-NoProfile",
                    "-NonInteractive",
                    "-Command",
                    prefix + script,
                    stdin=asyncio.subprocess.PIPE
                    if input is not None
                    else asyncio.subprocess.DEVNULL,
                    stdout=asyncio.subprocess.PIPE,
                    stderr=asyncio.subprocess.PIPE,
                )
                stdout, stderr = await process.communicate(input=input)
                self.assertEqual(process.returncode, 0, stderr.decode())
                return stdout.decode().strip()

            host._run = run
            statuses = [
                instance_status(process_id, updatedUtc=datetime.now(timezone.utc).isoformat())
                for process_id in (42, 84)
            ]
            for status in statuses:
                Path(root, f"instance_{status['processId']}.json").write_text(json.dumps(status))
            first, second = [host._for_instance(status) for status in statuses]
            first_id = "a" * 32
            second_id = "b" * 32
            contender_id = "c" * 32
            await first.prepare_job(
                "one.tmp", json.dumps({"command": "ping", "jobId": first_id}), "ping"
            )
            await second.prepare_job(
                "two.tmp", json.dumps({"command": "ping", "jobId": second_id}), "ping"
            )
            self.assertTrue(Path(root, "instances", "42", f"job_{first_id}.json").exists())
            self.assertTrue(Path(root, "instances", "84", f"job_{second_id}.json").exists())
            self.assertFalse(Path(root, f"job_{first_id}.json").exists())
            await first.prepare_job(
                "contender.tmp", json.dumps({"command": "ping", "jobId": contender_id}), "ping"
            )
            self.assertTrue(Path(root, "instances", "42", f"job_{contender_id}.json").exists())
            Path(root, "instances", "42", f"job_{contender_id}.json").unlink()
            self.assertTrue((await first.wait_until_trigger_is_gone(5)).taken)
            for process_id in (42, 84):
                directory = Path(root, "instances", str(process_id))
                directory.joinpath("response_20260916_120000_000_ping_fresh.json").write_text(
                    json.dumps(
                        {
                            "command": "ping",
                            "correlationId": "fresh",
                            "data": {"fileName": "view.png"},
                        }
                    )
                )
                directory.joinpath("view.png").write_bytes(b"\x89PNG\r\n\x1a\ncontent")
                directory.joinpath("response_20260916_120001_000_ping_late.json").write_text(
                    json.dumps({"command": "ping", "correlationId": "late"})
                )
            response = await first.wait_for_new_response("ping", set(), 5, "fresh")
            self.assertEqual(response, "response_20260916_120000_000_ping_fresh.json")
            target = Path(root, "download.png")
            _, saved = await first.finish_job(response, [response], True, str(target))
            self.assertEqual(Path(saved).read_bytes(), b"\x89PNG\r\n\x1a\ncontent")
            self.assertFalse(Path(root, "instances", "42", "view.png").exists())
            self.assertTrue(Path(root, "instances", "84", "view.png").exists())
            await first.delete_files(["response_20260916_120001_000_ping_late.json"])
            self.assertTrue(
                Path(
                    root, "instances", "84", "response_20260916_120001_000_ping_late.json"
                ).exists()
            )
            self.assertTrue(
                Path(
                    root, "instances", "84", "response_20260916_120000_000_ping_fresh.json"
                ).exists()
            )
            self.assertTrue(Path(root, "instances", "84", f"job_{second_id}.json").exists())
            self.assertTrue(any("$_.Id -eq 42" in script for script in scripts))

            Path(root, "instances", "84", f"job_{second_id}.json").unlink()
            Path(root, "instances", "42", "instance_999.json").write_text(
                json.dumps(instance_status(999))
            )
            discovered = await host._discover_instances()
            self.assertEqual([item["processId"] for item in discovered], [42, 84])
            self.assertTrue(all(item["pluginResponding"] is False for item in discovered))
            published = []
            original_prepare = SshPowerShellHost.prepare_job

            async def respond(selected, name, content, command):
                known = await original_prepare(selected, name, content, command)
                payload = json.loads(content)
                process_id = selected._instance["processId"]
                directory = Path(root, "instances", str(process_id))
                published.append((process_id, payload))
                directory.joinpath(f"job_{payload['jobId']}.json").unlink()
                directory.joinpath(
                    f"response_20260917_120000_000_{command}_{payload['correlationId']}.json"
                ).write_text(
                    json.dumps(
                        {
                            "command": command,
                            "success": True,
                            "data": "pong",
                            "correlationId": payload["correlationId"],
                            "responder": {"processId": process_id},
                        }
                    )
                )
                return known

            statuses[0]["documentTitle"] = "Model A"
            statuses[1]["documentTitle"] = "Model B"
            for status in statuses:
                Path(root, f"instance_{status['processId']}.json").write_text(json.dumps(status))
            with patch.object(SshPowerShellHost, "prepare_job", respond):
                for process_id, document in ((42, "Model A"), (84, "Model B")):
                    result = await RevitChannel(host).execute(
                        Job.document_info().for_document(document)
                    )
                    self.assertEqual(result["responder"]["processId"], process_id)
            self.assertEqual(
                [(process_id, payload["command"]) for process_id, payload in published],
                [(42, "ping"), (42, "document-info"), (84, "ping"), (84, "document-info")],
            )
            self.assertEqual(len({payload["correlationId"] for _, payload in published}), 4)
            self.assertFalse(list(Path(root, "instances", "42").glob("response_20260917_*")))
            self.assertFalse(list(Path(root, "instances", "84").glob("response_20260917_*")))


def test_two_server_processes_complete_jobs_on_simulated_host(tmp_path):
    import subprocess
    import sys
    import time

    worker = r"""
import asyncio, json, pathlib, sys
from revit_model_mcp import package_version
from revit_model_mcp.revit_channel import JobPickupStatus, Job, RevitChannel
root = pathlib.Path(sys.argv[1])
class SimulatedHost:
    instance_info = {"addinVersion": package_version(), "commands": ["ping"]}
    async def select_job(self, job): return self, job
    async def prepare_job(self, name, content, command):
        self.job_id = json.loads(content)["jobId"]
        root.joinpath("job_" + self.job_id + ".json").write_text(content)
        return set()
    async def wait_until_trigger_is_gone(self, timeout_seconds):
        for _ in range(1000):
            if not root.joinpath("job_" + self.job_id + ".json").exists(): break
            await asyncio.sleep(.01)
        else: raise TimeoutError("trigger file was never removed")
        return JobPickupStatus(True, 0, False, 0)
    async def wait_for_new_response(self, command, known_names, timeout_seconds, correlation_id=None):
        name = "response_" + self.job_id + ".json"
        for _ in range(1000):
            if root.joinpath(name).exists(): return name
            await asyncio.sleep(.01)
        raise TimeoutError("response file never appeared")
    async def finish_job(self, response_name, cleanup_names, download_artifact, output_path):
        return root.joinpath(response_name).read_text(), None
    async def delete_files(self, names): pass
asyncio.run(asyncio.wait_for(RevitChannel(SimulatedHost()).execute(Job.ping()), 10))
"""
    workers = []
    try:
        for _ in range(2):
            workers.append(subprocess.Popen([sys.executable, "-c", worker, str(tmp_path)]))
        deadline = time.monotonic() + 10
        payloads = []
        while time.monotonic() < deadline:
            jobs = list(tmp_path.glob("job_*.json"))
            if len(jobs) == 2:
                try:
                    payloads = [json.loads(path.read_text()) for path in jobs]
                    break
                except json.JSONDecodeError:
                    pass
            time.sleep(0.01)
        assert len(payloads) == 2
        assert payloads[0]["clientId"] != payloads[1]["clientId"]
        for path, payload in zip(jobs, payloads):
            path.unlink()
            response = tmp_path.joinpath(f"response_{payload['jobId']}.json")
            temporary = response.with_suffix(".tmp")
            temporary.write_text(json.dumps({"command": "ping", "success": True, "data": "pong"}))
            temporary.replace(response)
        assert all(process.wait(timeout=10) == 0 for process in workers)
    finally:
        for process in workers:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=5)


@pytest.mark.parametrize("completed", [False, True])
@pytest.mark.parametrize("response_wait_times_out", [False, True])
def test_long_action_budget_boundary_preserves_result_and_job(completed, response_wait_times_out):
    async def check():
        host = FakeRemoteHost()
        host.instance_info = {
            "addinVersion": package_version(),
            "commands": ["process-models", "jobs/persisted"],
        }
        host.response_name = None

        async def expire_response_wait(command, known_names, timeout_seconds, correlation_id):
            assert host.events == ["prepare", "pickup"]
            assert timeout_seconds == 40
            assert json.loads(host.written_content)["correlationId"] == correlation_id
            # Expire only after publication and pickup, not during runner scheduling.
            clock.return_value += timeout_seconds
            if response_wait_times_out:
                raise TimeoutError
            return None

        host.wait_for_new_response = AsyncMock(side_effect=expire_response_wait)
        response = {
            "command": "process-models",
            "success": True,
            "partial": not completed,
            "message": "Done" if completed else "Command accepted and running.",
            "data": {
                "currentIndex": 2,
                "total": 4,
                "models": [{"status": "done", "result": {"files": ["a.ifc"]}}],
            },
            "verification": {"warning": "Check exported files."},
        }
        host.fetch_job = AsyncMock(return_value=response)
        with (
            patch("revit_model_mcp.revit_channel.tool_budget_seconds", return_value=40),
            patch.object(asyncio.get_running_loop(), "time", return_value=100.0) as clock,
        ):
            result = await RevitChannel(host).execute(
                Job("process-models", {"command": "process-models"})
            )
        job_id = json.loads(host.written_content)["jobId"]
        host.wait_for_new_response.assert_awaited_once()
        assert clock.return_value == 140.0
        host.fetch_job.assert_awaited_once_with(job_id)
        assert host.deleted_names == []
        if completed:
            assert result == response
        else:
            assert result["status"] == "running"
            assert result["jobId"] == job_id
            assert result["progress"] == {
                "currentIndex": 2,
                "total": 4,
                "models": [{"status": "done"}],
            }
            assert result["partial"] == [{"status": "done"}]
            assert "may already have changed" in result["message"]

    asyncio.run(check())


def test_long_action_completed_before_budget_keeps_response_shape():
    async def check():
        host = FakeRemoteHost()
        host.instance_info = {
            "addinVersion": package_version(),
            "commands": ["export", "jobs/persisted"],
        }
        response = {"command": "export", "success": True, "data": {"files": ["a.ifc"]}}
        host.response_content = json.dumps(response)
        host.fetch_job = AsyncMock()
        result = await RevitChannel(host).execute(Job("export", {"command": "export"}))
        assert result == response
        host.fetch_job.assert_not_awaited()
        assert host.deleted_names
        assert host.response_timeout <= 50

    asyncio.run(check())


def test_file_submission_accepts_correlated_waiting_approval_receipt():
    host = FakeRemoteHost()
    host.requires_identity = True
    host.instance_info = {
        "addinVersion": package_version(),
        "commands": ["pack-apply", "jobs/persisted"],
        "processId": 44,
    }

    async def finish(response_name, cleanup_names, download_artifact, output_path):
        sent = json.loads(host.written_content)
        response = {
            "command": sent["command"],
            "jobId": sent["jobId"],
            "client": {"id": sent["clientId"]},
            "correlationId": sent["correlationId"],
            "responder": {"processId": sent["targetProcessId"]},
            "success": False,
            "partial": True,
            "data": "waiting_approval",
            "elapsedMs": 0,
        }
        return json.dumps(response), None

    host.finish_job = finish
    result = asyncio.run(RevitChannel(host).execute(Job("pack-apply", {"command": "pack-apply"})))
    assert result["data"] == "waiting_approval"
    assert result["jobId"] == json.loads(host.written_content)["jobId"]


@pytest.mark.parametrize("transport", ["pipe", "http", "ssh"])
def test_pack_status_is_pollable_only_by_the_owner(transport, tmp_path, monkeypatch):
    owner = SimpleNamespace()
    with revit_client_identity(owner):
        owner_id = current_client_id()
    job_id = "a" * 32
    command = "pack-apply"
    payload = {"command": "jobs", "fetchJobId": job_id, "waitSeconds": 0}
    receipt = {"command": command, "jobId": job_id, "client": {"id": owner_id}, "success": False}
    jobs = tmp_path / "jobs"
    jobs.mkdir()

    if transport == "pipe":
        request = AsyncMock()
        connection = SimpleNamespace(hello={}, request=request)
        parent = SimpleNamespace(connection=AsyncMock(return_value=connection))
        host = PipeJobHost(parent, {}, connection)
    elif transport == "http":
        host = HttpHost("https://revit.example", "token")
        host._verified_token = host.token

        def open_request(request, timeout):
            assert request.selector == f"/jobs/{job_id}"
            assert request.get_header("X-model-mcp-client-id") == current_client_id()
            stream = io.BytesIO(json.dumps({"result": receipt}).encode())
            stream.status = 202 if receipt.get("partial") else 200
            stream.headers = {}
            return stream

        host._opener = SimpleNamespace(open=open_request)
    else:
        pwsh = shutil.which("pwsh")
        if pwsh is None:
            pytest.skip("PowerShell is not installed")
        host = SshPowerShellHost("local", local=True)
        host._directory = f"'{_ps_quote(str(tmp_path))}'"
        build = host._build_command
        monkeypatch.setattr(
            host, "_build_command", lambda script, **kwargs: [pwsh, *build(script, **kwargs)[1:]]
        )

    selected = AsyncMock(return_value=(host, Job("jobs", payload)))
    channel = RevitChannel(SimpleNamespace(select_job=selected))

    async def poll():
        cases = [
            ("accepted", {"partial": True, "data": "accepted", "elapsedMs": 0}),
            ("waiting_approval", {"partial": True, "data": "waiting_approval", "elapsedMs": 0}),
            ("denied_in_revit", {"error": "denied_in_revit"}),
            ("approval_expired", {"error": "approval_expired"}),
        ]
        for state, fields in cases:
            receipt.update(fields)
            if transport == "pipe":
                request.return_value = {"type": "status", "result": receipt}
            elif transport == "ssh":
                (jobs / f"{job_id}.json").write_text(json.dumps(receipt), encoding="utf-8")
            with revit_client_identity(owner):
                result = await channel.execute(Job("jobs", payload))
            assert result["jobId"] == job_id
            if receipt.get("partial"):
                assert result["status"] == "running"
                assert "revit_jobs" in result["message"]
                if state == "waiting_approval":
                    assert result["state"] == state
            else:
                assert result["error"] == state
                assert result["success"] is False
            with (
                revit_client_identity(SimpleNamespace()),
                pytest.raises(RevitChannelError, match="pack job is not available for this caller"),
            ):
                await channel.execute(Job("jobs", payload))
            for key in fields:
                receipt.pop(key)

        if transport == "ssh":
            (jobs / f"{job_id}.json").unlink()
            (tmp_path / f"job_{job_id}.json").write_text(
                json.dumps({"command": command, "clientId": owner_id}), encoding="utf-8"
            )
            with revit_client_identity(owner):
                assert (await channel.execute(Job("jobs", payload)))["status"] == "running"
            with (
                revit_client_identity(SimpleNamespace()),
                pytest.raises(RevitChannelError, match="pack job is not available for this caller"),
            ):
                await channel.execute(Job("jobs", payload))

    asyncio.run(poll())


def test_jobs_poll_waits_and_fetches_final_result_after_server_restart():
    async def check():
        host = FakeRemoteHost()
        progress = {
            "command": "process-models",
            "success": True,
            "partial": True,
            "message": "Command accepted and running.",
            "data": {"total": 4},
        }
        final = {
            "command": "process-models",
            "success": False,
            "partial": True,
            "message": "Cancelled before the next model.",
            "data": {"cancelled": True, "models": [{"status": "done"}]},
        }
        host.fetch_job = AsyncMock(side_effect=[progress, final])
        # A new channel has no in-memory submission record.
        result = await RevitChannel(host).execute(
            Job(
                "jobs",
                {
                    "command": "jobs",
                    "fetchJobId": "a" * 32,
                    "waitSeconds": 1,
                },
            )
        )
        assert result == final
        assert host.fetch_job.await_count == 2
        assert host.written_content is None

    asyncio.run(check())


def test_jobs_zero_wait_returns_progress_and_cancel_uses_direct_host():
    async def check():
        host = FakeRemoteHost()
        host.fetch_job = AsyncMock(
            return_value={
                "command": "process-models",
                "success": True,
                "partial": True,
                "message": "Command accepted and running.",
                "data": {"total": 4},
            }
        )
        host.cancel_job = AsyncMock(return_value={"cancelled": True})
        payload = {"command": "jobs", "fetchJobId": "a" * 32, "waitSeconds": 0}
        channel = RevitChannel(host)
        assert (await channel.execute(Job("jobs", payload)))["status"] == "running"
        assert await channel.execute(Job("jobs", {**payload, "requestCancellation": True})) == {
            "cancelled": True
        }
        host.cancel_job.assert_awaited_once_with("a" * 32)
        assert host.written_content is None

    asyncio.run(check())


@pytest.mark.parametrize("value", ["9", "201", "nan", "invalid"])
def test_invalid_tool_budget_is_rejected(value):
    from revit_model_mcp.revit_channel import tool_budget_seconds

    with patch.dict(os.environ, {"REVIT_MCP_TOOL_BUDGET_S": value}):
        with pytest.raises(RevitChannelError, match="10 and 200"):
            tool_budget_seconds()


@pytest.mark.parametrize("command", ["process-models", "execute-code", "run-tool", "tag-elements"])
@pytest.mark.parametrize("local", [False, True])
def test_file_action_fetch_and_cancel_use_retained_instance_job_files(command, local):
    async def check():
        host = SshPowerShellHost("local", local=local)
        host._directory = "selected-instance-directory"
        progress = {
            "command": command,
            "success": False,
            "partial": True,
            "message": "Command accepted and running.",
            "data": {"currentIndex": 1},
        }
        encoded = base64.b64encode(json.dumps(progress).encode()).decode()
        host._run = AsyncMock(side_effect=[encoded, encoded, ""])
        assert await host.fetch_job("a" * 32) == progress
        cancellation = await host.cancel_job("a" * 32)
        assert cancellation["cancelled"] is True
        assert "next cancellation point" in cancellation["message"]
        assert "Scripts and tagging roll back at that point or on return" in cancellation["message"]
        assert "Process-models stops before the next model" in cancellation["message"]
        assert "completed models stay committed" in cancellation["message"]
        scripts = [call.args[0] for call in host._run.await_args_list]
        assert all("selected-instance-directory" in script for script in scripts)
        assert "jobs/" + "a" * 32 + ".json" in scripts[0]
        assert "AddHours(-24)" in scripts[0]
        assert "'jobs'" in scripts[2]
        assert "a" * 32 + ".cancel" in scripts[2]
        assert "read-only" in scripts[2]
        assert "trigger.txt" not in "".join(scripts)

    asyncio.run(check())


@pytest.mark.parametrize(
    "response",
    [
        {"command": "delete", "partial": True, "message": "Command accepted and running."},
        {"command": "execute-code", "partial": False, "message": "Command accepted and running."},
        {"command": "tag-elements", "partial": True, "message": "Job has already finished."},
    ],
)
def test_file_action_cancellation_does_not_write_for_finished_or_unsupported_jobs(response):
    async def check():
        host = SshPowerShellHost("local", local=False)
        host.fetch_job = AsyncMock(return_value=response)
        host._run = AsyncMock()
        cancellation = await host.cancel_job("a" * 32)
        assert cancellation["cancelled"] is False
        host._run.assert_not_awaited()

    asyncio.run(check())


def test_budget_expires_before_pickup_without_removing_submitted_action():
    async def check():
        host = FakeRemoteHost()
        host.instance_info = {
            "addinVersion": package_version(),
            "commands": ["process-models", "jobs/persisted"],
        }

        async def pickup(_):
            clock.return_value += 1
            await asyncio.sleep(1)
            return JobPickupStatus(True, 0, False, 1)

        host.wait_until_trigger_is_gone = pickup
        with (
            patch("revit_model_mcp.revit_channel.tool_budget_seconds", return_value=0.01),
            patch.object(asyncio.get_running_loop(), "time", return_value=100.0) as clock,
        ):
            result = await RevitChannel(host).execute(
                Job("process-models", {"command": "process-models"})
            )
        assert result["status"] == "running"
        assert result["jobId"] == json.loads(host.written_content)["jobId"]
        assert host.deleted_names == []

    asyncio.run(check())


@pytest.mark.parametrize("persisted", [False, True])
def test_long_action_requires_persisted_jobs_for_background_wait(persisted):
    async def check():
        host = FakeRemoteHost()
        host.instance_info = {"addinVersion": package_version(), "commands": ["export"]}
        if persisted:
            host.instance_info["commands"].append("jobs/persisted")
        host.response_content = json.dumps({"command": "export", "success": True, "data": {}})
        with (
            patch("revit_model_mcp.revit_channel.tool_budget_seconds", return_value=10),
            patch.object(asyncio.get_running_loop(), "time", return_value=100.0),
        ):
            await RevitChannel(host).execute(Job("export", {"command": "export"}), 120)
        if persisted:
            assert host.response_timeout <= 10
        else:
            assert host.response_timeout == 120

    asyncio.run(check())


@pytest.mark.parametrize("persisted", [False, True])
def test_execute_code_below_budget_returns_running_job_when_persisted(persisted):
    async def check():
        host = FakeRemoteHost()
        host.instance_info = {"addinVersion": package_version(), "commands": ["execute-code"]}
        if persisted:
            host.instance_info["commands"].append("jobs/persisted")
        error = TimeoutError if persisted else ResponseTimeoutError
        host.wait_for_new_response = AsyncMock(side_effect=error("Poll timed out."))
        host.fetch_job = AsyncMock(side_effect=TimeoutError("Boundary fetch timed out."))
        with patch("revit_model_mcp.revit_channel.tool_budget_seconds", return_value=40):
            execute = RevitChannel(host).execute(
                Job("execute-code", {"command": "execute-code"}), 30
            )
            if persisted:
                result = await execute
                assert result["status"] == "running"
                assert result["jobId"] == json.loads(host.written_content)["jobId"]
            else:
                result = await execute
                assert result["errorCode"] == "outcome_unknown"
                assert result["retryable"] is False
                assert result["jobId"] == json.loads(host.written_content)["jobId"]

    asyncio.run(check())


def test_background_wait_never_exceeds_budget_when_clock_is_frozen():
    async def check():
        loop = asyncio.get_running_loop()
        host = FakeRemoteHost()
        host.instance_info = {
            "addinVersion": package_version(),
            "commands": ["export", "jobs/persisted"],
        }
        host.response_content = json.dumps({"command": "export", "success": True, "data": {}})
        with (
            patch("revit_model_mcp.revit_channel.tool_budget_seconds", return_value=10),
            patch.object(loop, "time", return_value=4087.907388981937),
        ):
            await RevitChannel(host).execute(Job("export", {"command": "export"}), 120)
        assert host.response_timeout <= 10

    asyncio.run(check())


@pytest.mark.parametrize("error_type", [RemoteCommandTimeoutError, RevitChannelError, TimeoutError])
def test_file_poll_boundary_error_returns_running_job(error_type):
    async def check():
        host = FakeRemoteHost()
        host.instance_info = {
            "addinVersion": package_version(),
            "commands": ["process-models", "jobs/persisted"],
        }
        host.response_content = json.dumps(
            {
                "command": "process-models",
                "success": True,
                "partial": True,
                "message": "Command accepted and running.",
                "data": {"total": 4},
            }
        )
        host.wait_for_new_response = AsyncMock(
            side_effect=[host.response_name, error_type("Poll timed out.")]
        )
        host.fetch_job = AsyncMock(side_effect=error_type("Boundary fetch timed out."))

        async def advance_poll_delay(delay):
            clock.return_value += delay

        clock = SimpleNamespace(return_value=100.0)
        channel_asyncio = SimpleNamespace(**vars(asyncio))
        channel_asyncio.get_running_loop = lambda: SimpleNamespace(time=lambda: clock.return_value)
        channel_asyncio.sleep = advance_poll_delay
        with (
            patch("revit_model_mcp.revit_channel.tool_budget_seconds", return_value=1.1),
            patch("revit_model_mcp.revit_channel.asyncio", channel_asyncio),
        ):
            result = await RevitChannel(host).execute(
                Job("process-models", {"command": "process-models"})
            )
        assert host.wait_for_new_response.await_count == 2
        assert host.wait_for_new_response.await_args.args[2] < 1
        assert result["status"] == "running"
        assert result["jobId"] == json.loads(host.written_content)["jobId"]
        assert host.deleted_names == []

    asyncio.run(asyncio.wait_for(check(), 5))


@pytest.mark.parametrize("command", ["export-view", "capture-elements"])
def test_image_read_downloads_artifact(command):
    remote = FakeRemoteHost()
    remote.instance_info = {"addinVersion": package_version(), "commands": [command]}
    response = json.dumps({"command": command, "success": True, "data": {"fileName": "view.png"}})
    remote.response_content = response
    remote.finish_job = AsyncMock(side_effect=[(response, None), (response, "/tmp/view.png")])
    result = asyncio.run(
        RevitChannel(remote).execute(Job(command, {"command": command}, "/tmp/view.png"))
    )
    assert result["data"]["localPath"] == "/tmp/view.png"
    assert remote.finish_job.await_args.args[2:] == (True, "/tmp/view.png")


def test_capture_http_rejected_before_submission():
    from revit_model_mcp.http_host import HttpHost

    host = HttpHost("http://127.0.0.1:53110", "token")
    host.select_job = AsyncMock()
    with pytest.raises(
        RevitChannelError, match="element snapshots need the local or SSH transport"
    ):
        asyncio.run(
            RevitChannel(host).execute(
                Job("capture-elements", {"command": "capture-elements", "elementIds": [1]})
            )
        )
    host.select_job.assert_not_awaited()


@pytest.mark.parametrize("command", ["export-view", "capture-elements"])
def test_image_read_commands_download_artifact(command, tmp_path):
    remote = FakeRemoteHost()
    remote.instance_info = {"addinVersion": package_version(), "commands": [command]}
    downloads = []
    target = str(tmp_path / "image.png")

    async def finish(name, cleanup_names, download_artifact, output_path):
        downloads.append(download_artifact)
        response = {
            "command": command,
            "success": True,
            "data": {"fileName": "view.png"},
            "correlationId": json.loads(remote.written_content)["correlationId"],
        }
        return json.dumps(response), target if download_artifact else None

    remote.finish_job = AsyncMock(side_effect=finish)
    result = asyncio.run(RevitChannel(remote).execute(Job(command, {"command": command}, target)))
    assert downloads == [False, True]
    assert result["data"]["localPath"] == target
    assert remote.finish_job.await_args.args[3] == target


@pytest.mark.parametrize("command", ["export-view", "capture-elements"])
@pytest.mark.parametrize("legacy_partial", [False, True])
def test_slow_image_read_commands_download_artifact(command, legacy_partial, tmp_path):
    remote = FakeRemoteHost()
    remote.instance_info = {"addinVersion": package_version(), "commands": [command]}
    target = str(tmp_path / "image.png")
    message = (
        "The 60-second limit was reached; the result is marked as partial."
        if legacy_partial
        else "The command took more than two seconds; elapsedMs reports the duration."
    )

    async def finish(name, cleanup_names, download_artifact, output_path):
        response = {
            "command": command,
            "success": not legacy_partial,
            "data": {"fileName": "view.png"},
            "elapsedMs": 70000,
            "message": message,
            "correlationId": json.loads(remote.written_content)["correlationId"],
        }
        if legacy_partial:
            response["partial"] = True
        return json.dumps(response), target if download_artifact else None

    remote.finish_job = AsyncMock(side_effect=finish)
    result = asyncio.run(RevitChannel(remote).execute(Job(command, {"command": command}, target)))
    assert result["success"] is True
    assert "partial" not in result
    assert result["message"] == message
    assert result["data"]["localPath"] == target
    assert [call.args[2] for call in remote.finish_job.await_args_list] == [False, True]
    assert remote.finish_job.await_args.args[2:] == (True, target)


@pytest.mark.parametrize(
    ("command", "data"),
    [
        ("export-view", {}),
        ("export-view", {"fileName": ""}),
        ("export-view", {"fileName": None}),
        ("capture-elements", {}),
        ("capture-elements", {"fileName": ""}),
        ("capture-elements", {"fileName": None}),
        ("document-info", {"fileName": "view.png"}),
    ],
)
def test_partial_read_without_image_file_is_not_completed(command, data, tmp_path):
    remote = FakeRemoteHost()
    remote.instance_info = {"addinVersion": package_version(), "commands": [command]}
    target = str(tmp_path / "image.png")

    async def finish(name, cleanup_names, download_artifact, output_path):
        response = {
            "command": command,
            "success": False,
            "partial": True,
            "data": data,
            "elapsedMs": 70000,
            "message": "The 60-second limit was reached; the result is marked as partial.",
            "correlationId": json.loads(remote.written_content)["correlationId"],
        }
        return json.dumps(response), None

    remote.finish_job = AsyncMock(side_effect=finish)
    result = asyncio.run(RevitChannel(remote).execute(Job(command, {"command": command}, target)))
    assert result["success"] is False
    assert result["partial"] is True
    assert "localPath" not in result["data"]
    remote.finish_job.assert_awaited_once()
    assert remote.finish_job.await_args.args[2] is False


def test_http_element_snapshots_fail_before_transport_call():
    from revit_model_mcp.http_host import HttpHost

    host = object.__new__(HttpHost)
    with pytest.raises(
        RevitChannelError, match="element snapshots need the local or SSH transport"
    ):
        asyncio.run(
            RevitChannel(host).execute(
                Job("capture-elements", {"command": "capture-elements", "elementIds": [1]})
            )
        )


@pytest.mark.parametrize(
    ("instance_info", "expected"),
    [
        (
            {"httpState": "failed", "httpReason": "Access denied."},
            {"state": "failed", "reason": "Access denied."},
        ),
        (
            {"httpState": "disabled", "httpReason": "HTTP is disabled in settings."},
            {"state": "disabled", "reason": "HTTP is disabled in settings."},
        ),
        ({"httpState": "listening"}, {"state": "listening"}),
        ({"httpState": "listening", "httpReason": None}, {"state": "listening", "reason": None}),
        ({}, None),
        ({"httpState": 503}, None),
    ],
)
def test_ping_reports_http_listener_from_instance_info(instance_info, expected):
    host = FakeRemoteHost()
    host.instance_info = {"addinVersion": package_version(), "commands": ["ping"], **instance_info}
    host.response_content = json.dumps({"command": "ping", "success": True, "data": "pong"})
    result = asyncio.run(RevitChannel(host).execute(Job.ping()))
    assert result["data"] == "pong"
    if expected is None:
        assert "httpListener" not in result
    else:
        assert result["httpListener"] == expected


def test_ssh_heartbeat_preserves_http_listener_status():
    now = datetime.now(timezone.utc)
    status = instance_status(
        updatedUtc=now.isoformat(),
        httpPort=53110,
        httpState="failed",
        httpReason="Access denied.",
    )
    package = {
        "processes": [{"processId": 42, "revitVersion": "2024"}],
        "files": [{"name": "instance_42.json", "content": json.dumps(status)}],
    }
    instance = _parse_instance_package(package, "", now)[0]
    assert instance["httpPort"] == 53110
    assert instance["httpState"] == "failed"
    assert instance["httpReason"] == "Access denied."


@pytest.mark.parametrize("command", ["export-view", "capture-elements"])
def test_existing_image_destination_fails_before_any_job_is_written(command, tmp_path):
    remote = FakeRemoteHost()
    remote.instance_info = {"addinVersion": package_version(), "commands": [command]}
    target = tmp_path / "image.png"
    target.write_bytes(b"original")
    with pytest.raises(RevitChannelError, match="Local file already exists"):
        asyncio.run(RevitChannel(remote).execute(Job(command, {"command": command}, str(target))))
    assert remote.written_name is None
    assert remote.events == []


@pytest.mark.parametrize("command", ["export-view", "capture-elements"])
def test_failed_image_download_removes_remote_files(command, tmp_path):
    remote = FakeRemoteHost()
    remote.instance_info = {"addinVersion": package_version(), "commands": [command]}
    response = json.dumps({"command": command, "success": True, "data": {"fileName": "view.png"}})
    remote.finish_job = AsyncMock(
        side_effect=[(response, None), RevitChannelError("Cannot save image: disk full")]
    )
    remote.delete_files = AsyncMock()
    with pytest.raises(RevitChannelError, match="disk full"):
        asyncio.run(
            RevitChannel(remote).execute(
                Job(command, {"command": command}, str(tmp_path / "image.png"))
            )
        )
    deleted = remote.delete_files.await_args.args[0]
    assert remote.written_name in deleted
    assert remote.response_name in deleted


@pytest.mark.parametrize(
    "failure", [FileNotFoundError("missing"), PermissionError("denied"), OSError("spawn failed")]
)
def test_transport_spawn_os_errors(failure):
    async def run():
        with patch(
            "revit_model_mcp.ssh_host.asyncio.create_subprocess_exec",
            AsyncMock(side_effect=failure),
        ):
            with pytest.raises(
                SshUnavailableError, match="Could not start the transport executable"
            ):
                await SshPowerShellHost(local=True)._run("'ok'")

    asyncio.run(run())


@pytest.mark.parametrize(
    "options",
    [
        "-o ServerAliveInterval=30 -o ServerAliveCountMax=6",
        "-oserveraliveinterval=30 -oServerAliveCountMax=6",
        '-o "ServerAliveInterval 30" -o "ServerAliveCountMax 6"',
    ],
)
def test_ssh_keepalive_user_options_replace_defaults(monkeypatch, options):
    monkeypatch.setenv("REVIT_MCP_SSH_OPTIONS", options)
    command = SshPowerShellHost("revit-host")._build_command("'ok'")
    assert "ServerAliveInterval=15" not in command
    assert "ServerAliveCountMax=3" not in command
    assert command[
        command.index("--") - len(shlex.split(options)) : command.index("--")
    ] == shlex.split(options)


@pytest.mark.anyio
@pytest.mark.parametrize("value", [None, "1", "42"])
async def test_pickup_timeout_environment_reaches_file_channel(monkeypatch, value):
    if value is None:
        monkeypatch.delenv("REVIT_MCP_PICKUP_TIMEOUT_SECONDS", raising=False)
    else:
        monkeypatch.setenv("REVIT_MCP_PICKUP_TIMEOUT_SECONDS", value)
    remote = FakeRemoteHost()
    result = await RevitChannel(remote).execute(Job.document_info())
    assert result["success"] is True
    assert remote.pickup_timeout == (int(value) if value else DEFAULT_PICKUP_TIMEOUT_SECONDS)


@pytest.mark.anyio
@pytest.mark.parametrize("value", ["", "invalid", "0", "-1", "1.5"])
async def test_invalid_pickup_timeout_environment_fails_on_first_use(monkeypatch, value):
    monkeypatch.setenv("REVIT_MCP_PICKUP_TIMEOUT_SECONDS", value)
    remote = FakeRemoteHost()
    channel = RevitChannel(remote)
    with pytest.raises(
        RevitChannelError,
        match=r"^REVIT_MCP_PICKUP_TIMEOUT_SECONDS must be a positive integer\.$",
    ):
        await channel.execute(Job.document_info())
    assert remote.events == []


@pytest.mark.anyio
async def test_explicit_internal_pickup_timeout_overrides_environment(monkeypatch):
    monkeypatch.setenv("REVIT_MCP_PICKUP_TIMEOUT_SECONDS", "42")
    remote = FakeRemoteHost()
    await RevitChannel(remote).execute(Job.document_info(), pickup_timeout_seconds=7)
    assert remote.pickup_timeout == 7


class RecordingProgressContext:
    def __init__(self, token=True, reject=False):
        self.session = SimpleNamespace(client_params=None)
        self.token = token
        self.reject = reject
        self.calls = []

    async def report_progress(self, progress, total=None, message=None):
        if self.reject:
            raise ConnectionError("session unavailable")
        if self.token:
            self.calls.append((progress, total, message))


def test_progress_reporter_rate_limit_and_final_flush():
    from revit_model_mcp.revit_channel import ProgressReporter

    async def check():
        ctx = RecordingProgressContext()
        reporter = ProgressReporter(ctx)
        await reporter.update(0, 3, "Running in Revit")
        await reporter._sender
        started = asyncio.get_running_loop().time()
        await reporter.update(1, 3, "Step 1 of 3")
        assert asyncio.get_running_loop().time() - started < 0.1
        await reporter._sender
        assert asyncio.get_running_loop().time() - started >= 0.49
        started = asyncio.get_running_loop().time()
        await reporter.update(3, 3, "Done")
        await reporter._sender
        assert asyncio.get_running_loop().time() - started < 0.1
        assert ctx.calls[-1] == (3, 3, "Done")
        reporter = ProgressReporter(ctx)
        await reporter.update(3, 3, "Still running, poll revit_jobs")
        await reporter._sender
        assert ctx.calls[-1][2] == "Still running, poll revit_jobs"

    asyncio.run(check())


def test_progress_reporter_states_models_steps_and_liveness(monkeypatch):
    from revit_model_mcp.revit_channel import ProgressReporter

    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")

    async def check():
        ctx = RecordingProgressContext()
        reporter = ProgressReporter(ctx)
        for state in ("queued", "waiting_revit", "running"):
            reporter.last_sent = float("-inf")
            await reporter.observe({"state": state, "position": 2})
            await reporter._sender
        reporter.last_sent = float("-inf")
        await reporter.observe(
            {"data": {"currentIndex": 3, "total": 12, "currentPath": r"C:\Private\Building.rvt"}}
        )
        await reporter._sender
        reporter.last_sent = float("-inf")
        await reporter.observe(
            {"data": {"steps": [], "progress": {"steps": {"completed": 17, "total": 50}}}}
        )
        await reporter._sender
        reporter.last_sent = float("-inf")
        reporter.started = asyncio.get_running_loop().time() - 12
        reporter.last_tick = reporter.started
        await reporter.tick()
        await reporter._sender
        assert [call[2] for call in ctx.calls] == [
            "Queued in Revit (position 2)",
            "Waiting for the Revit API context",
            "Running in Revit",
            "Model 3 of 12: Building.rvt",
            "Step 17 of 50",
            "Running in Revit, 12 s",
        ]
        assert ctx.calls[3][:2] == (3, 12)
        assert ctx.calls[4][:2] == (17, 50)

    asyncio.run(check())


def test_progress_reporter_interleaved_ticks_and_steps():
    from revit_model_mcp.revit_channel import ProgressReporter

    async def check():
        ctx = RecordingProgressContext()
        reporter = ProgressReporter(ctx)
        for completed in (14, 15, 29):
            reporter.last_sent = float("-inf")
            await reporter.observe({"progress": {"steps": {"completed": completed, "total": 30}}})
            await reporter._sender
            reporter.last_sent = float("-inf")
            reporter.started = reporter.last_tick = asyncio.get_running_loop().time() - 3
            await reporter.tick()
            await reporter._sender
            assert ctx.calls[-1][:2] == (completed, 30)
            assert ctx.calls[-1][2].startswith("Running in Revit,")
        await reporter.update(30, 30, "Done")
        await reporter._sender
        reporter.last_tick -= 3
        await reporter.tick()
        assert [call[0] for call in ctx.calls] == [14, 14, 15, 15, 29, 29, 30]
        assert ctx.calls[-1] == (30, 30, "Done")

    asyncio.run(check())


@pytest.mark.parametrize("initial_total", [None, 30])
def test_progress_reporter_tick_waiting_for_step_uses_latest_progress(initial_total):
    from revit_model_mcp.revit_channel import ProgressReporter

    async def check():
        ctx = RecordingProgressContext()
        reporter = ProgressReporter(ctx)
        await reporter.update(14, initial_total, "Running in Revit")
        await reporter._sender
        reporter.started = reporter.last_tick = asyncio.get_running_loop().time() - 3
        reporter.last_sent = float("-inf")
        async with reporter._lock:
            step = asyncio.create_task(reporter.update(15, 30, "Step 15 of 30"))
            await asyncio.sleep(0)
            tick = asyncio.create_task(reporter.tick())
            await asyncio.sleep(0)
            assert not step.done()
            assert not tick.done()
        await asyncio.gather(step, tick)
        await reporter._sender
        await reporter.update(30, 30, "Done")
        await reporter._sender
        assert [call[0] for call in ctx.calls] == [14, 15, 15, 30]
        assert ctx.calls[-2][:2] == (15, 30)
        assert ctx.calls[-1] == (30, 30, "Done")

    asyncio.run(check())


def test_progress_reporter_ticks_without_total_strictly_increase():
    from revit_model_mcp.revit_channel import ProgressReporter

    async def check():
        ctx = RecordingProgressContext()
        reporter = ProgressReporter(ctx)
        await reporter.observe({"state": "running"})
        await reporter._sender
        for _ in range(3):
            reporter.last_sent = float("-inf")
            reporter.last_tick -= 3
            await reporter.tick()
            await reporter._sender
        assert [call[0] for call in ctx.calls] == [0, 1, 2, 3]
        assert all(call[1] is None for call in ctx.calls)

    asyncio.run(check())


def test_progress_reporter_optional_context_token_and_broken_session(caplog):
    from revit_model_mcp.revit_channel import ProgressReporter

    async def check():
        await ProgressReporter().update(1, 1, "Done")
        ctx = RecordingProgressContext(token=False)
        reporter = ProgressReporter(ctx)
        await reporter.update(1, 1, "Done")
        await reporter._sender
        assert ctx.calls == []
        reporter = ProgressReporter(RecordingProgressContext(reject=True))
        await reporter.update(1, 1, "Done")
        await reporter._sender

    with caplog.at_level("DEBUG"):
        asyncio.run(check())
    assert "Could not send MCP progress" in caplog.text


def test_jobs_wait_reports_partial_and_terminal_progress():
    from revit_model_mcp.revit_channel import with_client_identity

    async def check():
        host = FakeRemoteHost()
        partial = {
            "command": "batch",
            "success": True,
            "partial": True,
            "message": "Command accepted and running.",
            "data": {"progress": {"steps": {"completed": 1, "total": 2}}},
        }
        final = {"command": "batch", "success": True, "data": {"steps": []}}
        host.fetch_job = AsyncMock(side_effect=[partial, final])
        ctx = RecordingProgressContext()

        @with_client_identity
        async def wait():
            return await RevitChannel(host).execute(
                Job("jobs", {"command": "jobs", "fetchJobId": "a" * 32, "waitSeconds": 2})
            )

        assert await wait(ctx=ctx) == final
        await asyncio.sleep(0.51)
        assert ctx.calls == [(1, 2, "Step 1 of 2"), (2, 2, "Done")]

    asyncio.run(check())


def test_jobs_wait_budget_reports_still_running():
    from revit_model_mcp.revit_channel import with_client_identity

    async def check():
        host = FakeRemoteHost()
        host.fetch_job = AsyncMock(
            return_value={
                "command": "process-models",
                "success": True,
                "partial": True,
                "message": "Command accepted and running.",
                "data": {"currentIndex": 3, "total": 12, "currentPath": "Building.rvt"},
            }
        )
        ctx = RecordingProgressContext()

        @with_client_identity
        async def wait():
            return await RevitChannel(host).execute(
                Job("jobs", {"command": "jobs", "fetchJobId": "b" * 32, "waitSeconds": 0})
            )

        result = await wait(ctx=ctx)
        await asyncio.sleep(0.51)
        assert result["status"] == "running"
        assert ctx.calls == [
            (3, 12, "Model 3 of 12: Building.rvt"),
            (12, 12, "Still running, poll revit_jobs"),
        ]

    asyncio.run(check())


def test_execute_reports_final_without_changing_tool_result():
    from revit_model_mcp.revit_channel import with_client_identity

    async def check():
        host = FakeRemoteHost()
        ctx = RecordingProgressContext()

        @with_client_identity
        async def execute():
            return await RevitChannel(host).execute(Job.document_info())

        result = await execute(ctx=ctx)
        await asyncio.sleep(0.51)
        assert result == json.loads(SUCCESS_RESPONSE)
        assert ctx.calls[-1] == (1, 1, "Done")
        messages = [call[2] for call in ctx.calls]
        states = [
            "Queued in Revit (position 1)",
            "Waiting for the Revit API context",
            "Running in Revit",
            "Done",
        ]
        assert messages == sorted(messages, key=states.index)

    asyncio.run(check())


@pytest.mark.parametrize(
    ("error_code", "failures", "change", "published", "attempts"),
    [
        (32, 1, None, True, 2),
        (33, 1, None, True, 2),
        (2, 1, None, True, 2),
        (32, 9, None, False, 5),
        (5, 1, None, False, 1),
        (32, 1, "processId", False, 2),
        (32, 1, "startedUtc", False, 2),
        (32, 1, "updatedUtc", False, 2),
        (32, 1, "fileChannelVersion", False, 2),
        (32, 1, "json", False, 2),
    ],
)
def test_heartbeat_retry_revalidates_before_publication(
    tmp_path, error_code, failures, change, published, attempts
):
    import subprocess

    executable = shutil.which("pwsh")
    if not executable:
        pytest.skip("PowerShell is required")
    status = instance_status(42, updatedUtc=datetime.now(timezone.utc).isoformat())
    host = SshPowerShellHost()._for_instance(status)
    host._root_directory = "'" + str(tmp_path).replace("'", "''") + "'"
    host._directory = f"(Join-Path ({host._root_directory}) 'instances/42')"
    heartbeat = dict(status)
    if change == "processId":
        heartbeat[change] = 84
    elif change in ("startedUtc", "updatedUtc"):
        heartbeat[change] = "2000-01-01T00:00:00Z"
    elif change == "fileChannelVersion":
        heartbeat[change] = 99
    Path(tmp_path, "instance_42.json").write_text(
        "{broken" if change == "json" else json.dumps(heartbeat)
    )
    captured = []

    async def run(script, **kwargs):
        captured.append(script)
        # Inject the same IOException HResult that Windows reports on sharing/replacement.
        opener = (
            """
Add-Type 'using System; using System.IO;
public static class HeartbeatProbe {
 public static int Attempts;
 public static FileStream Open(string path, FileMode mode, FileAccess access, FileShare share) {
  Attempts++;
  if (Attempts <= FAILURES) throw new IOException("transient", unchecked((int)0x80070000) | CODE);
  return File.Open(path, mode, access, share);
 }
}';
function Get-Process { [pscustomobject]@{ Id = 42 } };
try { SCRIPT } finally { [Console]::Error.WriteLine("ATTEMPTS=" + [HeartbeatProbe]::Attempts) }
""".replace("FAILURES", str(failures))
            .replace("CODE", str(error_code))
            .replace("SCRIPT", script.replace("[IO.File]::Open(", "[HeartbeatProbe]::Open("))
        )
        result = subprocess.run(
            [executable, "-NoProfile", "-NonInteractive", "-Command", opener],
            input=kwargs.get("input"),
            capture_output=True,
        )
        assert f"ATTEMPTS={attempts}" in result.stderr.decode("utf-8", errors="replace")
        if result.returncode:
            raise RevitChannelError("Heartbeat refused")
        return result.stdout.decode("utf-8", errors="replace").strip()

    host._run = run
    content = json.dumps({"command": "ping", "jobId": "a" * 32})
    if published:
        asyncio.run(host.prepare_job("test.tmp", content, "ping"))
    else:
        with pytest.raises(RevitChannelError):
            asyncio.run(host.prepare_job("test.tmp", content, "ping"))
    assert len(captured) == 1
    assert len(list(tmp_path.rglob("job_*.json"))) == int(published)


@pytest.mark.parametrize("local", [False, True])
def test_process_without_heartbeat_explains_unconfirmed_channel(local, tmp_path):
    from revit_model_mcp.pipe_host import LocalPipeHost

    host = SshPowerShellHost("local" if local else "revit-host", local=local)
    reason = "File channel disabled: Write access is granted to another principal (S-1-5-83-0)."
    host._run = AsyncMock(
        return_value=encode_discovery_payload(
            {
                "processes": [{"processId": 42, "processStartedUtc": "2026-11-02T08:00:00Z"}],
                "files": [],
                "channelLog": "2026-11-02 13:00:01.000 +05:00 [WRN] " + reason,
            }
        )
    )
    selected_host = LocalPipeHost(fallback=host, directory=tmp_path) if local else host
    with pytest.raises(RevitChannelError) as caught:
        asyncio.run(selected_host.select_job(Job.ping()))
    message = str(caught.value)
    assert message.startswith(
        "Revit process 42 is running, but the Model MCP channel is not confirmed."
    )
    assert reason in message
    assert "Unsupported file channel version" not in message
    assert message.endswith(
        "Use Repair connection permissions on the Model MCP ribbon, or see docs/transport.md#channel-permissions."
    )


@pytest.mark.parametrize("tail", [None, "", "No refusal here"])
def test_missing_refusal_log_does_not_hide_process_diagnostic(tail):
    from revit_model_mcp.ssh_host import _parse_instance_package

    instance = _parse_instance_package(
        {"processes": [{"processId": 42}], "files": [], "channelLog": tail},
        "",
        datetime.now(timezone.utc),
    )[0]
    with pytest.raises(RevitChannelError, match="Model MCP channel is not confirmed") as caught:
        SshPowerShellHost()._for_instance(instance)
    assert "Add-in log:" not in str(caught.value)
    assert (
        "The add-in log has no refusal for this process yet; startup may still be in progress, retry in a few seconds"
        in str(caught.value)
    )


def test_channel_log_extracts_latest_exact_refusal_and_redacts_paths(monkeypatch):
    from revit_model_mcp.ssh_host import _channel_refusal_line

    tail = (
        "[WRN] File channel disabled: old reason.\n[INF] Other message.\n"
        r"[WRN] File channel disabled: Check C:\Channel\private\channel.log."
        "\n[INF] Still running.\n"
    )
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "0")
    assert (
        _channel_refusal_line(tail)
        == r"File channel disabled: Check C:\Channel\private\channel.log."
    )
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    assert _channel_refusal_line(tail) == "File channel disabled: Check channel.log."


def test_channel_log_extraction_is_bounded():
    from revit_model_mcp.ssh_host import CHANNEL_LOG_TAIL_BYTES, _channel_refusal_line

    assert (
        _channel_refusal_line("File channel disabled: too old.\n" + "x" * CHANNEL_LOG_TAIL_BYTES)
        is None
    )


def test_discovery_reads_only_bounded_tail_of_newest_log_with_policy_path():
    from revit_model_mcp.ssh_host import CHANNEL_LOG_TAIL_BYTES

    host = SshPowerShellHost()
    host._run = AsyncMock(return_value=encode_discovery_payload({"files": [], "processes": []}))
    asyncio.run(host._discover_instances())
    script = host._run.call_args.args[0]
    assert "GetFolderPath('MyDocuments')" in script
    assert "GetFolderPath('CommonApplicationData')" in script
    assert "Registry64" in script
    assert "GetValue('LogDir')" in script
    assert "Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1" in script
    assert f"$stream.Length - {CHANNEL_LOG_TAIL_BYTES}" in script
    assert f"ReadBytes({CHANNEL_LOG_TAIL_BYTES})" in script
    assert "$stream.Seek($offset" in script
    assert "$stream.Dispose()" in script
    assert "Get-Content -LiteralPath $newestLog" not in script


@pytest.mark.skipif(shutil.which("pwsh") is None, reason="PowerShell is not installed")
def test_channel_log_tail_reader_selects_newest_and_skips_partial_line(tmp_path, monkeypatch):
    from revit_model_mcp.ssh_host import (
        CHANNEL_LOG_TAIL_BYTES,
        _channel_refusal_line,
        _ps_channel_log_tail_reader,
        _ps_quote,
    )

    older = tmp_path / "RevitModelMcp-20000101.log"
    older.write_text("File channel disabled: wrong file.\n")
    newest = tmp_path / "RevitModelMcp-20000102.log"
    newest.write_text(
        "File channel disabled: outside tail.\n"
        + "x" * CHANNEL_LOG_TAIL_BYTES
        + "\n[WRN] File channel disabled: newest reason.\n",
        encoding="utf-8",
    )
    os.utime(older, (1, 1))
    os.utime(newest, (2, 2))
    script = (
        _ps_channel_log_tail_reader()
        + f"Read-ChannelLogTail '{_ps_quote(str(tmp_path))}' | ConvertTo-Json -Compress"
    )
    result = subprocess.run(
        [shutil.which("pwsh"), "-NoProfile", "-NonInteractive", "-Command", script],
        capture_output=True,
        text=True,
        check=True,
        timeout=30,
    )
    assert len(result.stdout.encode("utf-8")) <= CHANNEL_LOG_TAIL_BYTES
    assert "outside tail" not in result.stdout
    assert "wrong file" not in result.stdout
    assert "xxx" not in result.stdout
    assert (
        _channel_refusal_line(json.loads(result.stdout)) == "File channel disabled: newest reason."
    )


@pytest.mark.parametrize("local", [False, True])
@pytest.mark.parametrize(
    ("timestamp", "identity", "quoted"),
    [
        ("2026-11-02 12:47:35.561 +05:00", "", False),
        ("2026-11-02 13:00:01.000 +05:00", "", True),
        ("2026-11-02 13:00:01.000 +05:00", " pid=84", False),
        ("2026-11-02 13:00:01.000 +05:00", " pid=42", True),
    ],
)
def test_channel_refusal_belongs_to_current_process(local, timestamp, identity, quoted):
    host = SshPowerShellHost("local" if local else "revit-host", local=local)
    host._run = AsyncMock(
        return_value=encode_discovery_payload(
            {
                "processes": [{"processId": 42, "processStartedUtc": "2026-11-02T08:00:00Z"}],
                "files": [],
                "channelLog": f"{timestamp} [WRN]{identity} File channel disabled: foreign writer.",
            }
        )
    )
    with pytest.raises(RevitChannelError) as caught:
        asyncio.run(host.select_job(Job.ping()))
    assert ('Add-in log: "File channel disabled: foreign writer."' in str(caught.value)) == quoted
    assert ("startup may still be in progress" in str(caught.value)) != quoted


@pytest.mark.parametrize(
    "name, quoted", [("RevitModelMcp-pid-42.log", True), ("RevitModelMcp-pid-84.log", False)]
)
def test_channel_refusal_checks_log_file_process(name, quoted):
    from revit_model_mcp.ssh_host import _channel_refusal_line

    result = _channel_refusal_line(
        {
            "name": name,
            "text": "2026-11-02 13:00:01.000 +05:00 [WRN] File channel disabled: foreign writer.",
        },
        {"processId": 42, "processStartedUtc": "2026-11-02T08:00:00Z"},
    )
    assert bool(result) == quoted


class ActionJournalRecoveryTests(unittest.IsolatedAsyncioTestCase):
    async def test_client_request_records_have_bounded_retention_without_payload(self):
        from revit_model_mcp import revit_channel

        with tempfile.TemporaryDirectory() as root:
            directory = Path(root)
            for index in range(105):
                record = directory / f"old-{index:03}.json"
                record.write_text("{}")
                os.utime(record, (time.time() - index, time.time() - index))
            expired = directory / "expired.json"
            expired.write_text("{}")
            os.utime(expired, (time.time() - 90000, time.time() - 90000))
            request_id = "c" * 32
            with patch.object(revit_channel, "_request_journal_directory", return_value=directory):
                path = revit_channel._persist_request_id(
                    Job("delete", {"jobId": request_id, "elementIds": [42]}), {"processId": 12}
                )
            self.assertEqual(len(list(directory.glob("*.json"))), 100)
            self.assertFalse(expired.exists())
            self.assertFalse((directory / "old-104.json").exists())
            saved = json.loads(path.read_text())
            self.assertEqual(saved["jobId"], request_id)
            self.assertEqual(saved["processId"], 12)
            self.assertNotIn("elementIds", saved)

    async def test_request_id_is_durable_before_send_and_survives_cancellation(self):
        from revit_model_mcp import revit_channel

        with tempfile.TemporaryDirectory() as root:
            directory = Path(root)
            remote = FakeRemoteHost()

            async def disconnect(name, content, command):
                payload = json.loads(content)
                record = json.loads((directory / (payload["jobId"] + ".json")).read_text())
                self.assertEqual(record["jobId"], payload["jobId"])
                self.assertEqual(record["command"], "delete")
                self.assertEqual(record["targetDocument"], "Model A")
                raise asyncio.CancelledError

            remote.prepare_job = AsyncMock(side_effect=disconnect)
            with patch.object(revit_channel, "_request_journal_directory", return_value=directory):
                with self.assertRaises(asyncio.CancelledError):
                    await RevitChannel(remote).execute(
                        Job("delete", {"command": "delete", "targetDocument": "Model A"}), 1
                    )
            records = list(directory.glob("*.json"))
            self.assertEqual(len(records), 1)
            self.assertRegex(json.loads(records[0].read_text())["jobId"], "^[0-9a-f]{32}$")

    async def test_transport_errors_include_persisted_request_id(self):
        from revit_model_mcp import revit_channel
        from revit_model_mcp.ssh_host import RemoteCommandNotStartedError

        for before_send in (True, False):
            with self.subTest(before_send=before_send), tempfile.TemporaryDirectory() as root:
                remote = FakeRemoteHost()
                remote.prepare_error = (
                    RemoteCommandNotStartedError("Not sent.")
                    if before_send
                    else SshUnavailableError("Reply lost.")
                )
                remote.fetch_job = AsyncMock(side_effect=RevitChannelError("Unknown."))
                with patch.object(
                    revit_channel, "_request_journal_directory", return_value=Path(root)
                ):
                    if before_send:
                        with self.assertRaises(TransportUnavailableError) as captured:
                            await RevitChannel(remote).execute(
                                Job("delete", {"command": "delete"}), 1
                            )
                        message = str(captured.exception)
                    else:
                        result = await RevitChannel(remote).execute(
                            Job("delete", {"command": "delete"}), 1
                        )
                        message = result["error"]
                request_id = json.loads(next(Path(root).glob("*.json")).read_text())["jobId"]
                self.assertIn(f"Request id {request_id}".lower(), message.lower())
                self.assertIn(f"call revit_jobs with job_id {request_id}", message)

    async def test_persistence_failure_never_sends_action(self):
        from revit_model_mcp import revit_channel

        remote = FakeRemoteHost()
        remote.prepare_job = AsyncMock()
        with patch.object(revit_channel, "_persist_request_id", side_effect=OSError("Disk full.")):
            with self.assertRaisesRegex(RevitChannelError, "the action was not sent"):
                await RevitChannel(remote).execute(Job("delete", {"command": "delete"}), 1)
        remote.prepare_job.assert_not_awaited()

    async def test_attempt_marker_distinguishes_new_and_repeated_request(self):
        for existing_id, expected in ((None, "initial"), ("a" * 32, "retry")):
            with self.subTest(attempt=expected):
                remote = FakeRemoteHost()
                remote.wait_for_new_response = AsyncMock(
                    side_effect=SshUnavailableError("Lost reply.")
                )
                remote.fetch_job = AsyncMock(side_effect=RevitChannelError("No result."))
                payload = {"command": "delete"}
                if existing_id is not None:
                    payload["jobId"] = existing_id
                await RevitChannel(remote).execute(Job("delete", payload), 1)
                self.assertEqual(json.loads(remote.written_content)["attempt"], expected)

    async def test_disconnect_before_send_remains_retryable(self):
        from revit_model_mcp.ssh_host import RemoteCommandNotStartedError

        remote = FakeRemoteHost()
        remote.prepare_error = RemoteCommandNotStartedError("Nothing was sent.")
        with self.assertRaises(TransportUnavailableError):
            await RevitChannel(remote).execute(Job("delete", {"command": "delete"}), 1)

    async def test_disconnect_after_acceptance_returns_original_id(self):
        remote = FakeRemoteHost()
        remote.prepare_error = SshUnavailableError("Connection lost after submission.")
        remote.fetch_job = AsyncMock(side_effect=RevitChannelError("Connection lost."))
        request_id = "a" * 32
        result = await RevitChannel(remote).execute(
            Job("delete", {"command": "delete", "jobId": request_id}), 1
        )
        self.assertEqual(result["errorCode"], "outcome_unknown")
        self.assertEqual(result["jobId"], request_id)
        self.assertFalse(result["retryable"])
        remote.fetch_job.assert_awaited_once_with(request_id)

    async def test_disconnect_after_commit_recovers_original_receipt(self):
        remote = FakeRemoteHost()
        remote.wait_for_new_response = AsyncMock(side_effect=SshUnavailableError("Lost reply."))
        receipt = {
            "command": "delete",
            "success": True,
            "jobId": "b" * 32,
            "data": {"changedElementIds": [42], "document": "Drawing"},
            "responder": {"processId": 12},
        }
        remote.fetch_job = AsyncMock(return_value=receipt)
        result = await RevitChannel(remote).execute(
            Job("delete", {"command": "delete", "jobId": receipt["jobId"]}), 1
        )
        self.assertEqual(result["data"], receipt["data"])
        self.assertEqual(result["responder"], receipt["responder"])
        self.assertEqual(result["jobId"], receipt["jobId"])
        self.assertEqual(len([event for event in remote.events if event == "prepare"]), 1)

    async def test_recovery_rejects_receipt_from_another_process_generation(self):
        remote = FakeRemoteHost()
        remote.instance_info = {
            "addinVersion": package_version(),
            "commands": ["delete"],
            "processId": 12,
            "instanceId": "original",
        }
        remote.wait_for_new_response = AsyncMock(side_effect=SshUnavailableError("Lost reply."))
        remote.fetch_job = AsyncMock(
            return_value={
                "command": "delete",
                "success": True,
                "responder": {"processId": 12, "instanceId": "replacement"},
            }
        )
        result = await RevitChannel(remote).execute(Job("delete", {"command": "delete"}), 1)
        self.assertEqual(result["errorCode"], "outcome_unknown")
        self.assertEqual(result["processId"], 12)
        self.assertFalse(result["retryable"])

    async def test_disconnect_during_commit_never_reports_non_execution(self):
        remote = FakeRemoteHost()
        remote.wait_for_new_response = AsyncMock(side_effect=SshUnavailableError("Lost reply."))
        remote.fetch_job = AsyncMock(side_effect=RevitChannelError("No result."))
        result = await RevitChannel(remote).execute(Job("delete", {"command": "delete"}), 1)
        self.assertEqual(result["errorCode"], "outcome_unknown")
        self.assertRegex(result["jobId"], "^[0-9a-f]{32}$")
        self.assertNotIn("did not run", result["error"])
        self.assertFalse(result["retryable"])

    async def test_changed_payload_refusal_does_not_return_original_receipt(self):
        from revit_model_mcp.revit_channel import SubmissionRefusedError

        remote = FakeRemoteHost()
        remote.prepare_error = SubmissionRefusedError("This jobId belongs to a different request.")
        remote.fetch_job = AsyncMock()
        with self.assertRaisesRegex(SubmissionRefusedError, "different request"):
            await RevitChannel(remote).execute(Job("delete", {"command": "delete"}), 1)
        remote.fetch_job.assert_not_awaited()

    async def test_before_send_failure_during_poll_does_not_make_action_retryable(self):
        from revit_model_mcp.ssh_host import RemoteCommandNotStartedError

        remote = FakeRemoteHost()
        remote.wait_for_new_response = AsyncMock(
            side_effect=RemoteCommandNotStartedError("Polling did not start.")
        )
        remote.fetch_job = AsyncMock(side_effect=RevitChannelError("Connection lost."))
        result = await RevitChannel(remote).execute(Job("delete", {"command": "delete"}), 1)
        self.assertEqual(result["errorCode"], "outcome_unknown")
        self.assertFalse(result["retryable"])
        self.assertIn("Polling did not start", result["warnings"][0])


def test_waiting_dialog_progress_and_running_result():
    from revit_model_mcp.revit_channel import (
        ProgressReporter,
        _is_intermediate_response,
        running_job,
    )

    async def check():
        ctx = RecordingProgressContext()
        reporter = ProgressReporter(ctx)
        dialog = {"dialogId": "Review", "message": "Choose an option", "buttons": []}
        response = {"partial": True, "data": {"state": "waiting_dialog", "dialog": dialog}}
        assert _is_intermediate_response(response)
        reporter.started = asyncio.get_running_loop().time() - 10
        await reporter.observe(response)
        await reporter.tick()
        await reporter._sender
        assert ctx.calls[-1][2] == "waiting for dialog Review / Choose an option"
        assert reporter.started is None
        result = running_job("abc", response)
        assert result["state"] == "waiting_dialog"
        assert result["dialog"] == dialog
        assert result["message"].startswith("waiting for dialog Review / Choose an option.")
        top_level = running_job("abc", {"state": "waiting_dialog", "dialog": dialog})
        for key in ("state", "dialog", "message"):
            assert top_level[key] == result[key]
        assert "may already have changed" in result["message"]
        reporter.last_sent = float("-inf")
        await reporter.observe({"state": "waiting_dialog", "dialog": {"dialogId": "Next"}})
        await reporter._sender
        assert ctx.calls[-1][2] == "waiting for dialog Next"

    asyncio.run(check())


@pytest.mark.parametrize("failure", ["unreachable", "timeout"])
def test_parallel_unreachable_host_shares_discovery_failure_and_deadline(failure):
    async def check():
        host = SshPowerShellHost("simulated-unreachable")
        started = asyncio.Event()
        release = asyncio.Event()
        attempts = 0

        async def discover():
            nonlocal attempts
            attempts += 1
            started.set()
            await release.wait()
            raise SshUnavailableError("Simulated unreachable host")

        host._discover_instances = discover
        channel = RevitChannel(host)
        calls = [
            asyncio.create_task(channel.execute(Job.ping(), timeout_seconds=0.1)) for _ in range(20)
        ]
        await asyncio.wait_for(started.wait(), 1)
        # Let every caller queue behind the same discovery attempt.
        await asyncio.sleep(0.01)
        if failure == "unreachable":
            release.set()
        results = await asyncio.wait_for(asyncio.gather(*calls, return_exceptions=True), 0.5)
        assert attempts == 1
        assert all(isinstance(result, RevitChannelError) for result in results)
        assert not channel._lock.locked()

        # A later call may retry discovery rather than retaining a permanent failure.
        host._discover_instances = AsyncMock(side_effect=SshUnavailableError("Retry"))
        with pytest.raises(SshUnavailableError, match="Retry"):
            await channel.execute(Job.ping(), timeout_seconds=0.1)
        host._discover_instances.assert_awaited_once()

    asyncio.run(asyncio.wait_for(check(), 2))


def test_discovery_uses_time_remaining_after_channel_lock_wait():
    async def check():
        host = SshPowerShellHost("simulated-unreachable")

        async def discover():
            await asyncio.sleep(1)

        host._discover_instances = discover
        channel = RevitChannel(host)
        await channel._lock.acquire()
        call = asyncio.create_task(channel.execute(Job.ping(), timeout_seconds=0.1))
        await asyncio.sleep(0.06)
        channel._lock.release()
        with pytest.raises(RevitChannelError, match="discovery timed out"):
            await asyncio.wait_for(call, 0.08)
        assert not channel._lock.locked()

    asyncio.run(asyncio.wait_for(check(), 2))


def test_discovery_timeout_does_not_fail_a_queued_long_timeout_caller():
    async def check():
        host = FakeRemoteHost()
        host.instance_info = {"addinVersion": package_version(), "commands": ["document-info"]}
        channel = RevitChannel(host)
        discovery_started = asyncio.Event()
        pending = asyncio.Event()
        selections = 0

        async def select(job):
            nonlocal selections
            selections += 1
            if selections == 1:
                discovery_started.set()
                await pending.wait()
            clock.return_value += 0.3
            return host, job

        host.select_job = select
        clock = SimpleNamespace(return_value=100.0)
        channel_asyncio = SimpleNamespace(**vars(asyncio))
        channel_asyncio.get_running_loop = lambda: SimpleNamespace(time=lambda: clock.return_value)
        with patch("revit_model_mcp.revit_channel.asyncio", channel_asyncio):
            await channel._lock.acquire()
            short = asyncio.create_task(channel.execute(Job.document_info(), 1.3))
            long = asyncio.create_task(channel.execute(Job.document_info(), 120))
            await asyncio.sleep(0)
            await asyncio.sleep(0)
            clock.return_value += 1.1
            channel._lock.release()
            await discovery_started.wait()
            clock.return_value += 0.3
            with pytest.raises(RevitChannelError, match="not submitted.*safe to retry"):
                await short
            result = await long
            assert result["success"] is True
            assert selections == 2
            assert host.response_timeout == 120
            assert channel._selection_generation == 0

    asyncio.run(asyncio.wait_for(check(), 2))


@pytest.mark.parametrize("discovery_seconds", [0.01, 0.1])
def test_queue_discovery_deadline_never_reduces_submitted_execution_budget(discovery_seconds):
    async def check():
        host = FakeRemoteHost()
        host.instance_info = {"addinVersion": package_version(), "commands": ["document-info"]}
        channel = RevitChannel(host)

        async def select(job):
            clock.return_value += discovery_seconds
            return host, job

        host.select_job = select
        clock = SimpleNamespace(return_value=100.0)
        channel_asyncio = SimpleNamespace(**vars(asyncio))
        channel_asyncio.get_running_loop = lambda: SimpleNamespace(time=lambda: clock.return_value)
        with patch("revit_model_mcp.revit_channel.asyncio", channel_asyncio):
            await channel._lock.acquire()
            call = asyncio.create_task(channel.execute(Job.document_info(), 2))
            await asyncio.sleep(0)
            await asyncio.sleep(0)
            clock.return_value += 1.95
            channel._lock.release()
            if discovery_seconds == 0.1:
                with pytest.raises(RevitChannelError, match="not submitted.*safe to retry"):
                    await call
                assert host.written_content is None
            else:
                result = await call
                assert result["success"] is True
                assert host.response_timeout == 2
                assert host.written_content is not None
            assert clock.return_value > 101.95

    asyncio.run(asyncio.wait_for(check(), 2))


def test_ssh_command_ends_options_before_host(monkeypatch):
    monkeypatch.setenv("REVIT_MCP_SSH_MUX", "0")
    monkeypatch.delenv("REVIT_MCP_SSH_OPTIONS", raising=False)
    command = SshPowerShellHost("revit-host")._build_command("'ok'")
    index = command.index("revit-host")
    assert command[index - 1] == "--"
    assert command[index + 1] == "powershell.exe"


@pytest.mark.parametrize(
    "options",
    [
        "-o ProxyCommand=evil",
        "-oProxyCommand=evil",
        "-o localcommand=evil",
        "-oLocalCommand=evil",
        "-o KnownHostsCommand=evil",
        "-o 'proxycommand evil'",
    ],
)
def test_ssh_options_reject_command_execution(monkeypatch, options):
    monkeypatch.setenv("REVIT_MCP_SSH_MUX", "0")
    monkeypatch.setenv("REVIT_MCP_SSH_OPTIONS", options)
    with pytest.raises(RevitChannelError, match="must not set"):
        SshPowerShellHost("revit-host")._build_command("'ok'")


_READ = Job("compile-code", {"command": "compile-code"})
_ACTION = Job("open-document", {"command": "open-document"})


@pytest.mark.parametrize("job", [_READ, _ACTION], ids=["read", "action"])
@pytest.mark.parametrize("wait", ["none", "error"])
def test_result_that_arrives_after_the_wait_is_returned_once_fetched(job, wait):
    host = FakeRemoteHost()
    host.response_name = None
    if wait == "error":
        host.wait_for_new_response = AsyncMock(side_effect=ResponseTimeoutError("No result."))
    answer = {"command": job.command, "success": True, "data": {"late": True}}
    host.fetch_job = AsyncMock(return_value=answer)
    result = asyncio.run(RevitChannel(host).execute(job, 1))
    assert result["data"] == {"late": True}
    host.fetch_job.assert_awaited_once()
    assert host.events.count("prepare") == 1


@pytest.mark.parametrize("state", ["queued", "waiting_revit", "running"])
@pytest.mark.parametrize("job", [_READ, _ACTION], ids=["read", "action"])
def test_wait_timeout_of_an_unfinished_job_returns_a_receipt(job, state):
    host = FakeRemoteHost()
    host.response_name = None
    host.fetch_job = AsyncMock(
        return_value={"command": "jobs", "success": True, "partial": True, "data": {"state": state}}
    )
    result = asyncio.run(RevitChannel(host).execute(job, 1))
    assert result["status"] == "running"
    assert result["jobId"] == json.loads(host.written_content)["jobId"]
    assert ("may already have changed" in result["message"]) is (job is _ACTION)
    # The running job still needs its files.
    assert host.deleted_names == []


def test_wait_timeout_with_a_lost_connection_keeps_the_previous_answers():
    lost = AsyncMock(side_effect=TransportUnavailableError("Connection lost."))
    host = FakeRemoteHost()
    host.response_name = None
    host.fetch_job = lost
    result = asyncio.run(RevitChannel(host).execute(_ACTION, 1))
    assert result["errorCode"] == "outcome_unknown"
    lost.assert_awaited_once()

    host = FakeRemoteHost()
    host.response_name = None
    host.fetch_job = lost
    with pytest.raises(ResponseTimeoutError, match="picked up jobId"):
        asyncio.run(RevitChannel(host).execute(_READ, 1))


def test_wait_timeout_still_checks_the_process_of_the_answer():
    host = FakeRemoteHost()
    host.instance_info = {
        "addinVersion": package_version(),
        "commands": ["open-document"],
        "processId": 12,
        "instanceId": "original",
    }
    host.response_name = None
    host.fetch_job = AsyncMock(
        return_value={
            "command": "open-document",
            "success": True,
            "responder": {"processId": 12, "instanceId": "other"},
        }
    )
    result = asyncio.run(RevitChannel(host).execute(_ACTION, 1))
    assert result["errorCode"] == "outcome_unknown"
    assert "different Revit process generation" in result["warnings"][0]


def test_handshake_does_not_take_a_running_receipt_for_an_answer(monkeypatch):
    host = SshPowerShellHost("local", local=True)
    host._instance = {"processId": 12}
    host._verify_identity = AsyncMock()
    monkeypatch.setattr(
        RevitChannel,
        "_execute_serial",
        AsyncMock(return_value={"status": "running", "jobId": "a" * 32}),
    )
    with pytest.raises(RevitChannelError, match="still running in Revit as jobId=a"):
        asyncio.run(host._handshake(1))
    host._verify_identity.assert_not_awaited()
