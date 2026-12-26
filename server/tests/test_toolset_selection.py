from __future__ import annotations

import asyncio
from contextlib import asynccontextmanager
from types import SimpleNamespace

import pytest
from mcp import ClientSession
from mcp.client.subscriptions import listen
from mcp.shared.memory import create_client_server_memory_streams
from mcp.shared.subscriptions import ToolsListChanged
from mcp.types import ToolListChangedNotification

from revit_model_mcp import server as revit_server
from revit_model_mcp.revit_channel import ResponseTimeoutError, TransportUnavailableError
from revit_model_mcp.toolsets import TOOLSETS, apply_toolsets


@asynccontextmanager
async def _connect(
    monkeypatch,
    *,
    enabled=None,
    environment=None,
    modern=False,
    metadata=True,
    ping_error=None,
    cache_ttl=0,
):
    app = revit_server.RevitMCPServer(
        "Toolset test",
        instructions="Original instructions.",
        tools=revit_server.mcp._tool_manager.list_tools(),
    )
    apply_toolsets(app, environment)
    app._toolset_cache_ttl = cache_ttl  # 0: every call observes a switch at once
    revit = SimpleNamespace(
        enabled=enabled,
        reachable=True,
        metadata=metadata,
        ping_error=ping_error,
        started="first",
        commands=[],
        notifications=[],
    )

    async def list_revit_instances():
        if not revit.reachable:
            raise TransportUnavailableError("Revit registration is unavailable.")
        instance = {"processId": 42, "startedUtc": revit.started}
        if revit.metadata and revit.enabled is not None:
            instance["enabledToolsets"] = revit.enabled
        return [instance]

    async def execute(job, _timeout, _pickup_timeout=None):
        revit.commands.append(job.command)
        if job.command == "ping" and revit.ping_error is not None:
            raise revit.ping_error
        result = {"command": job.command, "success": True}
        if job.command == "ping":
            result["data"] = "pong"
            if revit.enabled is not None:
                result["enabledToolsets"] = revit.enabled
        else:
            result["data"] = []
        return result

    async def on_message(message):
        if isinstance(message, ToolListChangedNotification):
            revit.notifications.append(message.method)

    monkeypatch.setattr(revit_server, "channel", SimpleNamespace(execute=execute))
    monkeypatch.setattr(
        revit_server, "host", SimpleNamespace(list_revit_instances=list_revit_instances)
    )
    server = app._lowlevel_server
    async with create_client_server_memory_streams() as (client_streams, server_streams):
        task = asyncio.create_task(
            server.run(*server_streams, server.create_initialization_options())
        )
        try:
            async with ClientSession(
                *client_streams, message_handler=on_message, read_timeout_seconds=10
            ) as client:
                initialized = await (client.discover() if modern else client.initialize())
                yield client, revit, initialized
        finally:
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)


async def _listed(client):
    return {tool.name for tool in (await client.list_tools()).tools}


@pytest.mark.parametrize(
    ("environment", "enabled", "expected_groups", "size"),
    [
        ("preset:audit", ["read", "export"], ("read",), 32),
        ("preset:sheets", ["actions", "views-sheets", "export"], ("views-sheets", "export"), 45),
    ],
)
def test_profile_intersection_retains_controls(
    monkeypatch, environment, enabled, expected_groups, size
):
    async def check():
        async with _connect(monkeypatch, enabled=enabled, environment=environment) as (
            client,
            revit,
            initialized,
        ):
            controls = {
                *TOOLSETS["core"],
                "revit_save_tool",
                "revit_list_tools",
                "revit_get_tool",
                "revit_run_tool",
                "revit_delete_tool",
            }
            listed = await _listed(client)
            assert len(listed) == size
            expected = {tool for group in expected_groups for tool in TOOLSETS[group]}
            assert listed == controls | expected
            assert initialized.capabilities.tools.list_changed is True
            disabled = sorted(set(TOOLSETS) - set(enabled) - {"core"})
            assert initialized.instructions.splitlines() == [
                "Original instructions.",
                f"Switched-off toolsets: {', '.join(disabled)}. Enable them in My tools > What AI can use in Revit.",
            ]
            assert revit.notifications == []

    asyncio.run(check())


@pytest.mark.parametrize("ping_error", [None, TimeoutError(), ResponseTimeoutError("No reply.")])
def test_first_contact_without_a_selection_lists_all_tools(monkeypatch, ping_error):
    async def check():
        async with _connect(monkeypatch, metadata=False, ping_error=ping_error) as (
            client,
            revit,
            initialized,
        ):
            assert initialized.instructions == "Original instructions."
            assert len(await _listed(client)) == 97
            assert revit.notifications == []

    asyncio.run(check())


def test_selection_timeout_and_missing_field_keep_the_last_catalogue(monkeypatch):
    async def check():
        async with _connect(monkeypatch, enabled=[]) as (client, revit, _):
            assert len(await _listed(client)) == 19
            revit.reachable = False
            assert len(await _listed(client)) == 19
            revit.reachable = True
            revit.metadata = False
            revit.ping_error = ResponseTimeoutError("No reply.")
            assert len(await _listed(client)) == 19
            revit.ping_error = None
            revit.enabled = None
            assert len(await _listed(client)) == 19
            assert revit.notifications == []

            revit.started = "second"
            assert len(await _listed(client)) == 97

    asyncio.run(check())


def test_registration_updates_selection_without_a_revit_thread_reply(monkeypatch):
    async def check():
        async with _connect(
            monkeypatch, enabled=list(TOOLSETS), ping_error=ResponseTimeoutError("Modal window.")
        ) as (client, revit, _):
            assert len(await _listed(client)) == 97
            revit.enabled = ["read", "documents", "views-sheets", "export", "code"]
            assert len(await _listed(client)) == 69
            response = await client.call_tool("revit_move", {})
            assert response.is_error
            assert "actions toolset is switched off" in response.content[0].text
            assert revit.commands == []
            assert revit.notifications == ["notifications/tools/list_changed"]

    asyncio.run(check())


def test_calls_refresh_selection_and_refuse_before_reaching_revit(monkeypatch):
    async def check():
        async with _connect(monkeypatch, enabled=["views-sheets"]) as (client, revit, _):
            revit.enabled = ["read"]
            for _ in range(2):
                response = await client.call_tool("revit_list_views", {})
                assert response.is_error
                assert response.content[0].text == (
                    "The views-sheets toolset is switched off. "
                    "Enable it in My tools > What AI can use in Revit."
                )
            assert "list-views" not in revit.commands
            assert revit.notifications == ["notifications/tools/list_changed"]

            revit.enabled = ["views-sheets"]
            assert not (await client.call_tool("revit_list_views", {})).is_error
            assert revit.commands.count("list-views") == 1
            assert revit.notifications == ["notifications/tools/list_changed"] * 2

    asyncio.run(check())


def test_calls_within_the_cache_ttl_skip_the_instance_lookup_until_listing(monkeypatch):
    async def check():
        async with _connect(monkeypatch, enabled=["views-sheets"], cache_ttl=60) as (
            client,
            revit,
            _,
        ):
            lookups = []
            real = revit_server.host.list_revit_instances

            async def counted():
                lookups.append(1)
                return await real()

            revit_server.host.list_revit_instances = counted
            await client.list_tools()
            assert len(lookups) == 1
            for _ in range(3):
                assert not (await client.call_tool("revit_list_views", {})).is_error
            assert len(lookups) == 1

            revit.enabled = ["read"]
            await client.list_tools()
            assert len(lookups) == 2
            assert (await client.call_tool("revit_list_views", {})).is_error
            assert len(lookups) == 2

    asyncio.run(check())


def test_ping_detects_changes_once_and_ignores_order(monkeypatch):
    async def check():
        async with _connect(monkeypatch, enabled=[]) as (client, revit, _):
            revit.enabled = ["export", "read"]
            ping = await client.call_tool("revit_ping", {})
            assert not ping.is_error
            assert ping.structured_content["enabledToolsets"] == ["export", "read"]
            assert revit.commands == ["ping"]
            revit.enabled = ["read", "export"]
            await asyncio.gather(client.send_ping(), client.send_ping())
            assert revit.notifications == ["notifications/tools/list_changed"]

            revit.enabled = ["family"]
            await asyncio.gather(client.send_ping(), client.send_ping())
            assert revit.notifications == ["notifications/tools/list_changed"] * 2

    asyncio.run(check())


def test_modern_discovery_and_subscription_report_selection(monkeypatch):
    async def check():
        async with _connect(monkeypatch, enabled=[], modern=True) as (client, revit, discovered):
            assert discovered.capabilities.tools.list_changed is True
            assert "Switched-off toolsets: actions" in discovered.instructions
            async with listen(client, tools_list_changed=True) as subscription:
                revit.enabled = ["export"]
                assert len(await _listed(client)) == 23
                assert isinstance(await asyncio.wait_for(anext(subscription), 3), ToolsListChanged)

    asyncio.run(check())
