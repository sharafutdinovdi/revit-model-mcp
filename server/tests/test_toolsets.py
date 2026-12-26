from __future__ import annotations

import asyncio
import json
import sys
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

import pytest
from mcp.server.mcpserver.exceptions import ToolError
from mcp.types import ListToolsResult

from revit_model_mcp import server as revit_server
from revit_model_mcp import updates
from revit_model_mcp.toolsets import (
    CONTROL_TOOLS,
    PRESETS,
    RIBBON_PRESETS,
    TOOLSETS,
    apply_toolsets,
    parse_toolsets,
    select_tools,
)

# Regression guard for context growth, not a client protocol limit.
TOOLS_LIST_BUDGET_BYTES = 118_500


def _registered() -> set[str]:
    return {tool.name for tool in asyncio.run(revit_server.mcp.list_tools())}


def test_every_tool_belongs_to_exactly_one_toolset():
    members = [tool for group in TOOLSETS.values() for tool in group]
    assert len(members) == len(set(members))
    assert set(members) == _registered()


def test_default_and_all_keep_every_tool():
    for value in (None, "", "all", "core,ALL"):
        assert parse_toolsets(value) == []
        assert select_tools(value) == _registered()


def test_selection_always_includes_core():
    assert parse_toolsets("read, batch") == ["core", "read", "batch"]
    assert select_tools("code") == {*TOOLSETS["core"], *TOOLSETS["code"]}
    assert TOOLSETS["code"] == (
        "revit_execute_code",
        "revit_api_lookup",
        "revit_compile_code",
        "revit_api_versions",
        "revit_save_tool",
        "revit_get_tool",
        "revit_run_tool",
        "revit_test_tool",
        "revit_delete_tool",
    )


def test_unknown_toolset_is_rejected_with_the_valid_names():
    with pytest.raises(ValueError, match="Unknown toolset nope.*core.*cad-mep"):
        parse_toolsets("read,nope")


def test_apply_toolsets_limits_tools_list():
    server = revit_server.RevitMCPServer("toolsets-test")
    for name in ("revit_ping", "revit_move", "revit_execute_code", "revit_query_elements"):
        server.add_tool(lambda: None, name=name)
    removed = apply_toolsets(server, "read")
    assert removed == ["revit_move", "revit_execute_code"]
    assert {tool.name for tool in asyncio.run(server.list_tools())} == {
        "revit_ping",
        "revit_query_elements",
    }
    assert apply_toolsets(server, "all") == []


def test_main_applies_environment_selection(monkeypatch):
    applied = []
    monkeypatch.setattr(sys, "argv", ["revit-model-mcp"])
    monkeypatch.setenv("REVIT_MCP_TOOLSETS", "core,read")
    with (
        patch.object(revit_server, "apply_toolsets", lambda _server, value: applied.append(value)),
        patch.object(updates, "check_for_updates"),
        patch.object(revit_server.mcp, "run"),
    ):
        revit_server.main()
        monkeypatch.setattr(sys, "argv", ["revit-model-mcp", "--toolsets", "code"])
        revit_server.main()
    assert applied == ["core,read", "code"]


def test_main_rejects_unknown_toolset(monkeypatch, capsys):
    monkeypatch.setattr(sys, "argv", ["revit-model-mcp", "--toolsets", "nope"])
    with pytest.raises(SystemExit) as stop:
        revit_server.main()
    assert stop.value.code == 2
    assert "Unknown toolset nope" in capsys.readouterr().err


def test_tools_list_stays_within_size_budget():
    tools = asyncio.run(revit_server.mcp.list_tools())
    payload = [tool.model_dump(mode="json", by_alias=True, exclude_none=True) for tool in tools]
    size = len(json.dumps(payload, separators=(",", ":"), ensure_ascii=False).encode("utf-8"))
    assert size < TOOLS_LIST_BUDGET_BYTES, f"tools/list is {size} bytes"


def test_schemas_carry_no_generated_titles():
    for tool in asyncio.run(revit_server.mcp.list_tools()):
        for name, schema in tool.input_schema.get("properties", {}).items():
            assert not isinstance(schema.get("title"), str) or name == "title", (tool.name, name)


@pytest.mark.parametrize(
    ("preset", "groups"),
    [
        ("preset:audit", ("core", "read", "documents")),
        ("preset:edit", ("core", "read", "actions", "documents", "views-sheets")),
        ("preset:families", ("core", "read", "family", "documents", "code")),
        ("preset:sheets", ("core", "read", "views-sheets", "documents", "export")),
        ("preset:batch", ("core", "read", "batch", "documents", "code", "export")),
    ],
)
def test_presets_include_task_prerequisites(preset, groups):
    assert select_tools(preset) == {tool for group in groups for tool in TOOLSETS[group]}
    assert select_tools(preset) <= _registered()


def test_presets_combine_with_groups_and_other_presets():
    assert parse_toolsets(" PRESET:AUDIT,actions,preset:families,read ") == [
        "core",
        "read",
        "documents",
        "actions",
        "family",
        "code",
    ]
    assert select_tools("preset:audit,preset:families") == select_tools("preset:families")
    assert select_tools("all,preset:audit") == _registered()
    with pytest.raises(ValueError, match="preset:audit.*preset:batch"):
        parse_toolsets("preset:missing")


def test_server_recommends_presets_and_switching():
    instructions = revit_server.mcp.instructions
    for preset in PRESETS:
        assert preset in instructions
    assert "restart" in instructions
    assert "REVIT_MCP_TOOLSETS or --toolsets" in instructions


@pytest.mark.parametrize("selection", ["all", "core,read", *PRESETS, *RIBBON_PRESETS])
def test_documented_schema_sizes(selection):
    groups = ",".join(RIBBON_PRESETS.get(selection, (selection,)))
    selected = [
        tool
        for tool in asyncio.run(revit_server.mcp.list_tools())
        if tool.name in (select_tools(groups) | CONTROL_TOOLS)
    ]
    tools = [tool.model_dump(mode="json", by_alias=True, exclude_none=True) for tool in selected]
    compact = {"separators": (",", ":"), "ensure_ascii": False}
    baseline = sum(len(json.dumps(tool, **compact).encode("utf-8")) for tool in tools)
    wire = len(
        ListToolsResult(tools=selected)
        .model_dump_json(by_alias=True, exclude_none=True)
        .encode("utf-8")
    )
    assert wire <= TOOLS_LIST_BUDGET_BYTES
    row = f"| `{selection}` | {len(tools)} | {baseline:,} | {baseline // 4:,} | {wire:,} |"
    print(row)
    documentation = Path(__file__).resolve().parents[2] / "docs" / "tools.md"
    assert row in documentation.read_text(encoding="utf-8")


def test_stale_call_refused_and_discoverable_from_always_listed_tool():
    async def scenario():
        server = revit_server.RevitMCPServer("live-toolsets-test")
        server._toolset_cache_ttl = 0  # each call must observe the switch at once
        calls = []
        enabled = ["actions", "read"]

        async def instances():
            return [
                {"processId": 1, "instanceId": "first", "enabledToolsets": enabled},
                {"processId": 2, "instanceId": "second", "enabledToolsets": ["actions", "read"]},
            ]

        async def move() -> str:
            calls.append("moved")
            return "moved"

        server.add_tool(move, name="revit_move")
        context = SimpleNamespace(method="tools/call", protocol_version="2026-07-28")

        async def call(_):
            return await server.call_tool("revit_move", {})

        with patch.object(server, "_toolset_instances", instances):
            await server._refresh_toolsets(context, call)
            enabled[:] = ["read"]
            with pytest.raises(
                ToolError, match="actions.*switched off.*My tools > What AI can use"
            ):
                await server._refresh_toolsets(context, call)
        assert calls == ["moved"]
        assert "actions" in server.toolset_summary()["disabledToolsets"]
        tools = {tool.name: tool for tool in await revit_server.mcp.list_tools()}
        assert "revit_list_tools" in CONTROL_TOOLS
        description = tools["revit_list_tools"].description
        assert "disabled sets" in description and "My tools > What AI can use" in description
        assert "revit_get_tool" in description

    asyncio.run(scenario())


def test_ribbon_settings_list_the_same_tools_as_the_server() -> None:
    catalogue = Path(__file__).parents[2] / "src/RevitModelMcp.Addin/Catalogue/Toolsets.json"
    data = json.loads(catalogue.read_text(encoding="utf-8-sig"))
    always_on = set(TOOLSETS["core"]) | set(CONTROL_TOOLS)
    expected = {name: set(tools) - always_on for name, tools in TOOLSETS.items()}
    expected[data["alwaysOn"]] = always_on
    assert {item["name"]: set(item["tools"]) for item in data["sets"]} == expected
    assert set(data["controls"]) == set(CONTROL_TOOLS)
    manifest = Path(__file__).parents[2] / "docs/tool-manifest.json"
    # Read only means "never changes the model": each of these writes only its own report file.
    never_changes_model = {"revit_model_health", "revit_model_audit"} | {
        tool["name"]
        for tool in json.loads(manifest.read_text(encoding="utf-8"))["tools"]
        if tool["access"] == "read_only"
    }
    assert {item["name"]: item["access"] for item in data["sets"]} == {
        name: "read_only" if tools <= never_changes_model else "modifying"
        for name, tools in expected.items()
    }
