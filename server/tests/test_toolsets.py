from __future__ import annotations

import asyncio
import json
import sys
from pathlib import Path
from unittest.mock import patch

import pytest
from mcp.types import ListToolsResult

from revit_model_mcp import server as revit_server
from revit_model_mcp.toolsets import (
    PRESETS,
    TOOLSETS,
    apply_toolsets,
    parse_toolsets,
    select_tools,
)

# Regression guard for context growth, not a client protocol limit.
TOOLS_LIST_BUDGET_BYTES = 111_000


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
        "revit_save_tool",
        "revit_list_tools",
        "revit_get_tool",
        "revit_run_tool",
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
        patch.object(revit_server, "check_for_updates"),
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


@pytest.mark.parametrize("selection", ["preset:local", " PRESET:LOCAL, preset:local "])
def test_local_preset_lists_exact_inspection_tools(selection, monkeypatch):
    server = revit_server.mcp
    monkeypatch.setattr(server._tool_manager, "_tools", server._tool_manager._tools.copy())
    apply_toolsets(server, selection)
    tools = asyncio.run(server.list_tools())
    assert {tool.name for tool in tools} == {
        "revit_documents",
        "revit_document_info",
        "revit_aggregate_elements",
        "revit_query_elements",
        "revit_list_warnings",
        "revit_model_health",
        "revit_list_sheets",
        "revit_list_views",
        "revit_links_status",
        "revit_element_details",
        "revit_list_catalog",
        "revit_parameter_fill_check",
        "revit_ping",
        "revit_list_instances",
        "revit_ui_state",
        "revit_model_snapshot",
        "revit_shared_coordinates",
        "revit_list_relations",
        "revit_model_audit",
        "revit_schedule_data",
    }
    assert {tool.name for tool in tools if tool.annotations.read_only_hint is not True} == {
        "revit_model_health",
        "revit_model_audit",
    }
    assert all(tool.annotations.destructive_hint is False for tool in tools)
    assert parse_toolsets(selection) == ["preset:local"]


@pytest.mark.parametrize(
    "other", [name for name in (*TOOLSETS, *PRESETS) if name != "preset:local"]
)
def test_local_preset_combinations_preserve_union_and_core(other):
    expected = select_tools("preset:local") | select_tools(other)
    for value in (f"preset:local,{other}", f"{other},preset:local"):
        assert select_tools(value) == expected
        assert parse_toolsets(value)[0] == "core"
    assert select_tools("preset:local,all") == _registered()


@pytest.mark.parametrize("value", ["preset:local,nope", "preset:missing,preset:local"])
def test_local_preset_keeps_unknown_name_errors(value):
    with pytest.raises(ValueError, match="Unknown toolset .*Valid toolsets: all, core"):
        parse_toolsets(value)


def test_server_recommends_presets_and_switching():
    instructions = revit_server.mcp.instructions
    for preset in PRESETS:
        assert preset in instructions
    assert "restart" in instructions
    assert "REVIT_MCP_TOOLSETS or --toolsets" in instructions


@pytest.mark.parametrize("selection", ["all", "core,read", *PRESETS])
def test_documented_schema_sizes(selection):
    selected = [
        tool
        for tool in asyncio.run(revit_server.mcp.list_tools())
        if tool.name in select_tools(selection)
    ]
    tools = [tool.model_dump(mode="json", by_alias=True, exclude_none=True) for tool in selected]
    compact = {"separators": (",", ":"), "ensure_ascii": False}
    baseline = sum(len(json.dumps(tool, **compact).encode("utf-8")) for tool in tools)
    wire = len(
        ListToolsResult(tools=selected)
        .model_dump_json(by_alias=True, exclude_none=True)
        .encode("utf-8")
    )
    row = f"| `{selection}` | {len(tools)} | {baseline:,} | {baseline // 4:,} | {wire:,} |"
    print(row)
    documentation = Path(__file__).resolve().parents[2] / "docs" / "tools.md"
    assert row in documentation.read_text(encoding="utf-8")
