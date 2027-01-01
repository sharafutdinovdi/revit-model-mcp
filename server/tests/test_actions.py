import json
import math
import os
import sys
import time
from unittest.mock import AsyncMock, patch

import pytest
from mcp import Client, StdioServerParameters
from mcp.client.stdio import stdio_client
from mcp.server import MCPServer
from mcp.server.mcpserver.exceptions import ToolError

from revit_model_mcp import server as revit_server
from revit_model_mcp.actions import (
    UpdateFilters,
    _send_action,
    millimeters_to_feet,
    query_filter_payload,
    redact_model_paths,
    register_actions,
)
from revit_model_mcp.revit_channel import (
    Job,
    JobPickupStatus,
    RevitChannel,
    parse_response,
)

ACTION_TOOLS = {
    "revit_set_read_only",
    "revit_cancel_job",
    "revit_process_models",
    "revit_execute_code",
    "revit_save_tool",
    "revit_list_tools",
    "revit_get_tool",
    "revit_run_tool",
    "revit_test_tool",
    "revit_delete_tool",
    "revit_select",
    "revit_show",
    "revit_isolate",
    "revit_override_graphics",
    "revit_move",
    "revit_rotate",
    "revit_copy",
    "revit_mirror",
    "revit_change_type",
    "revit_update_parameters",
    "revit_place_family",
    "revit_load_family",
    "revit_place_families",
    "revit_create_wall",
    "revit_create_mep_run",
    "revit_link_cad",
    "revit_walls_from_cad",
    "revit_create_view",
    "revit_duplicate_view",
    "revit_apply_view_template",
    "revit_create_sheet",
    "revit_place_views_on_sheet",
    "revit_tag_elements",
    "revit_create_schedule",
    "revit_set_parameter",
    "revit_delete",
    "revit_run_actions",
    "revit_export_nwc",
    "revit_export",
    "revit_edit_families",
    "revit_align_link_datums",
    "revit_open_document",
    "revit_activate_document",
    "revit_activate_view",
    "revit_close_views",
    "revit_new_document",
    "revit_close_document",
    "revit_save_document",
    "revit_sync_document",
    "revit_set_view_visibility",
    "revit_remove_links",
    "revit_undo_last",
}


SESSION_TOOLS = {
    "revit_list_tools",
    "revit_get_tool",
    "revit_activate_view",
    "revit_activate_document",
    "revit_select",
    "revit_show",
    "revit_isolate",
    "revit_close_views",
}


@pytest.mark.parametrize("read_only", [None, "0", "1", "true"])
def test_stdio_action_tools_listed_regardless_of_read_only(read_only):
    import asyncio

    async def check():
        env = os.environ.copy()
        env.pop(revit_server.LEGACY_READ_ONLY_VARIABLE, None)
        if read_only is not None:
            env[revit_server.LEGACY_READ_ONLY_VARIABLE] = read_only
        parameters = StdioServerParameters(command="revit-model-mcp", args=[], env=env)
        async with Client(stdio_client(parameters), read_timeout_seconds=10) as client:
            result = await client.list_tools()
        tools = {tool.name: tool for tool in result.tools}
        assert ACTION_TOOLS.issubset(tools)
        for name in ACTION_TOOLS:
            tool = tools[name]
            assert ("timeout_seconds" in tool.input_schema["properties"]) is (
                name
                in {
                    "revit_export_nwc",
                    "revit_edit_families",
                    "revit_align_link_datums",
                    "revit_execute_code",
                    "revit_run_tool",
                    "revit_test_tool",
                    "revit_export",
                    "revit_process_models",
                    "revit_load_family",
                    "revit_place_families",
                    "revit_link_cad",
                    "revit_walls_from_cad",
                }
            )
            assert tool.annotations.read_only_hint is (name in SESSION_TOOLS)
            assert tool.title and len(tool.title) <= 40
            assert tool.annotations.title == tool.title
            assert tool.annotations.destructive_hint is (name not in SESSION_TOOLS)
        return tools

    asyncio.run(check())


def test_stdio_legacy_variable_does_not_block_execution():
    import asyncio

    async def check():
        env = os.environ.copy()
        env[revit_server.LEGACY_READ_ONLY_VARIABLE] = "1"
        parameters = StdioServerParameters(
            command=sys.executable,
            args=[
                "-c",
                "from unittest.mock import AsyncMock; "
                "from revit_model_mcp import server; "
                "server.create_host = lambda *_: AsyncMock("
                "list_revit_instances=AsyncMock(return_value=[{'processId': 42}])); "
                "server.RevitChannel.execute = AsyncMock(return_value={'success': True}); "
                "server.main()",
            ],
            env=env,
        )
        async with Client(stdio_client(parameters), read_timeout_seconds=10) as client:
            listed = await client.list_tools()
            assert "revit_select" in {tool.name for tool in listed.tools}
            result = await client.call_tool("revit_select", {"element_ids": []})
        assert result.structured_content["success"] is True
        assert "read-only mode" not in str(result)

    asyncio.run(check())


@pytest.mark.parametrize(
    "name,arguments",
    [
        ("revit_activate_document", {"document": "Tower"}),
        ("revit_activate_view", {"view": "Level 1"}),
        ("revit_close_views", {}),
        ("revit_new_document", {}),
    ],
)
def test_session_actions_refused_in_read_only_mode(name, arguments):
    import asyncio

    server, execute, _ = action_server(read_only=True)
    result = asyncio.run(server.call_tool(name, arguments))
    assert "read-only mode" in str(result)
    execute.assert_awaited_once()


def test_session_action_mappings():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(server.call_tool("revit_activate_document", {"document": "Tower"}))
    assert execute.await_args.args[0].payload["command"] == "activate-document"
    asyncio.run(
        server.call_tool(
            "revit_activate_view",
            {"view": "3D", "document": "Tower", "activate_document": True, "view_type": "ThreeD"},
        )
    )
    assert execute.await_args.args[0].payload["activateDocument"] is True
    assert execute.await_args.args[0].payload["viewType"] == "ThreeD"
    assert execute.await_args.args[0].payload["zoom"] == "fit"
    asyncio.run(server.call_tool("revit_close_views", {"views": ["3D"], "keep_active": False}))
    assert execute.await_args.args[0].payload["keepActive"] is False
    asyncio.run(
        server.call_tool(
            "revit_new_document", {"template": r"C:\\T.rft", "kind": "family", "name": "Door"}
        )
    )
    assert execute.await_args.args[0].payload["kind"] == "family"
    assert execute.await_args.args[0].payload["name"] == "Door"
    asyncio.run(
        server.call_tool(
            "revit_open_document",
            {"path": r"C:\\M.rvt", "audit": True, "worksets": {"close": ["*Link*"]}},
        )
    )
    assert execute.await_args.args[0].payload["worksetsClose"] == ["*Link*"]
    assert execute.await_args.args[0].payload["audit"] is True


def action_server(read_only=False):
    server = MCPServer("actions-test")
    execute = AsyncMock(return_value={"success": True, "data": {}, "activeView": "Level 1"})
    host = AsyncMock()
    host.list_revit_instances.return_value = [{"processId": 42}]
    if read_only:

        async def refused(job, *_args):
            return {
                "success": False,
                "command": job.command,
                "error": "read-only mode",
                "errorCode": "read_only",
            }

        execute.side_effect = refused
    register_actions(server, execute, lambda: host)
    return server, execute, host


def test_execute_code_maps_arguments_and_respects_read_only():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(server.call_tool("revit_execute_code", {"code": "return 42;"}))
    job = execute.await_args.args[0]
    assert job.command == "execute-code"
    assert job.payload["code"] == "return 42;"
    assert job.payload["transaction"] == "auto"
    assert job.payload["dryRun"] is False
    assert execute.await_args.args[1] == 600
    assert job.payload["maxSeconds"] is None
    asyncio.run(server.call_tool("revit_execute_code", {"code": "return 42;", "max_seconds": 2}))
    assert execute.await_args.args[0].payload["maxSeconds"] == 2
    assert job.payload["profile"] is False
    asyncio.run(server.call_tool("revit_execute_code", {"code": "return 42;", "profile": True}))
    assert execute.await_args.args[0].payload["profile"] is True

    execute.reset_mock()
    result = asyncio.run(
        server.call_tool(
            "revit_execute_code",
            {"code": "return 42;", "transaction": "none", "dry_run": True},
        )
    )
    assert result.structured_content["success"] is True
    assert execute.await_args.args[0].payload["transaction"] == "auto"
    assert execute.await_args.args[0].payload["dryRun"] is True
    blocked, blocked_execute, _ = action_server(read_only=True)
    result = asyncio.run(blocked.call_tool("revit_execute_code", {"code": "return 42;"}))
    assert "read-only mode" in str(result)
    blocked_execute.assert_awaited_once()


def test_process_models_maps_steps_code_exports_and_save():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_process_models",
            {
                "paths": [r"C:\Models\A.rvt"],
                "open": {"mode": "detached", "worksets": {"close": ["*Link*"]}, "audit": True},
                "steps": [
                    {
                        "action": "set_parameter",
                        "args": {"element_id": 1, "parameter": "Mark", "value": "done"},
                    }
                ],
                "code": {"code": "return 1;"},
                "exports": [{"format": "ifc", "output_dir": r"C:\Out\{model}"}],
                "save": {"mode": "output_dir", "output_dir": r"C:\Saved"},
            },
        )
    )
    job = execute.await_args.args[0]
    assert job.command == "process-models"
    assert execute.await_args.args[1] == 14400
    process = job.payload["process"]
    assert process["open"]["worksetsClose"] == ["*Link*"]
    assert process["open"]["audit"] is True
    assert process["steps"][0]["command"] == "set-parameter"
    assert process["code"] == {"code": "return 1;", "transaction": "auto"}
    assert process["exports"][0]["format"] == "ifc"
    assert process["save"] == {
        "mode": "output_dir",
        "outputDir": r"C:\Saved",
        "compact": True,
        "overwrite": False,
    }


def test_process_models_confirmation_flow_and_validation():
    import asyncio

    server, execute, _ = action_server()
    execute.side_effect = [
        {"success": True, "data": {"needsConfirmation": True, "confirmToken": "token"}},
        {"success": True, "data": {"models": []}},
    ]
    arguments = {"paths": [r"C:\Models\A.rvt"], "save": {"mode": "in_place"}}
    preview = asyncio.run(server.call_tool("revit_process_models", arguments))
    assert "needsConfirmation" in str(preview)
    asyncio.run(server.call_tool("revit_process_models", {**arguments, "confirm_token": "token"}))
    assert execute.await_count == 2
    assert execute.await_args.args[0].payload["process"]["confirmToken"] == "token"

    for invalid in (
        {},
        {"paths": ["relative.rvt"]},
        {"paths": [r"C:\Models\A.rvt"], "folder": r"C:\Models"},
        {"paths": [r"C:\Models\A.rvt"], "save": {"mode": "output_dir", "output_dir": r"C:\Models"}},
        {
            "paths": [r"C:\Models\A.rvt"],
            "open": {"mode": "local_copy"},
            "save": {"mode": "in_place"},
        },
    ):
        with pytest.raises(Exception):
            asyncio.run(server.call_tool("revit_process_models", invalid))
    assert execute.await_count == 2

    blocked, blocked_execute, _ = action_server(read_only=True)
    response = asyncio.run(blocked.call_tool("revit_process_models", arguments))
    assert "read-only mode" in str(response)
    blocked_execute.assert_awaited_once()


def test_process_models_redacts_nested_paths():
    with patch.dict(os.environ, {"REVIT_MCP_REDACT_PATHS": "1"}):
        result = redact_model_paths(
            {
                "data": {
                    "models": [
                        {
                            "path": r"C:\Models\A.rvt",
                            "saved": r"C:\Out\A.rvt",
                            "dialogsDismissed": [r"Opened C:\Models\A.rvt"],
                            "code": {"log": [r"Read C:\Models\A.rvt"]},
                        }
                    ]
                }
            }
        )
    model = result["data"]["models"][0]
    assert model["path"] == "A.rvt"
    assert model["saved"] == "A.rvt"
    assert "C:\\Models" not in str(model)


def test_document_action_mapping_and_confirmation_shape():
    import asyncio

    server, execute, _ = action_server()
    execute.return_value = {
        "success": True,
        "data": {
            "needsConfirmation": True,
            "confirmationText": "Synchronize Tower with central.",
            "confirmToken": "random-token",
        },
    }
    first = asyncio.run(
        server.call_tool("revit_sync_document", {"document": "Tower", "comment": "grids"})
    )
    assert "confirmationText" in str(first)
    payload = execute.await_args.args[0].payload
    assert payload["command"] == "sync-document"
    assert payload["targetDocument"] == "Tower"
    assert payload["comment"] == "grids"
    assert payload["confirmToken"] is None
    asyncio.run(
        server.call_tool(
            "revit_sync_document",
            {"document": "Tower", "comment": "grids", "confirm_token": "random-token"},
        )
    )
    assert execute.await_args.args[0].payload["confirmToken"] == "random-token"

    asyncio.run(
        server.call_tool(
            "revit_open_document",
            {"path": "RSN://srv/AR/House.rvt", "worksets": {"open": ["A"]}},
        )
    )
    assert execute.await_args.args[0].payload["worksets"] == "open"
    assert execute.await_args.args[0].payload["worksetsOpen"] == ["A"]


def test_view_visibility_and_link_removal_argument_mapping():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_set_view_visibility",
            {
                "view": "NWC 3D",
                "hide_categories_by_type": ["annotation"],
                "worksets": {"hide_mask": ["HVAC*"], "show_mask": []},
                "template_mode": "duplicate_view",
                "dry_run": True,
            },
        )
    )
    payload = execute.await_args.args[0].payload
    assert payload["command"] == "set-view-visibility"
    assert payload["hideCategoriesByType"] == ["annotation"]
    assert payload["worksets"] == {"hideMask": ["HVAC*"], "showMask": []}
    assert payload["templateMode"] == "duplicate_view"
    assert payload["dryRun"] is True

    asyncio.run(
        server.call_tool(
            "revit_remove_links",
            {
                "links": "*",
                "kinds": ["revit", "image"],
                "include_imported_cad": True,
            },
        )
    )
    payload = execute.await_args.args[0].payload
    assert payload["command"] == "remove-links"
    assert payload["links"] == ["*"]
    assert payload["kinds"] == ["revit", "image"]
    assert payload["includeImportedCad"] is True


def test_document_action_response_paths_are_redacted_when_enabled():
    import asyncio

    server, execute, _ = action_server()
    execute.return_value = {
        "success": True,
        "data": {
            "title": "Tower",
            "path": r"C:\Models\Tower_local.rvt",
            "centralPath": r"RSN://srv/AR/Tower.rvt",
            "confirmationText": r"Save to C:\Models\Tower_local.rvt now?",
        },
        "summary": r"Saved C:\Models\Tower_local.rvt",
    }
    with patch.dict(os.environ, {"REVIT_MCP_REDACT_PATHS": "1"}):
        result = asyncio.run(
            server.call_tool("revit_close_document", {"document": "Tower", "confirm_token": "tok"})
        )
    data = result.structured_content["data"]
    assert data["path"] == "Tower_local.rvt"
    assert data["centralPath"] == "Tower.rvt"
    assert data["confirmationText"] == "Save to Tower_local.rvt now?"
    assert result.structured_content["summary"] == "Saved Tower_local.rvt"


@pytest.mark.parametrize(
    ("message", "expected"),
    [
        ('Save "C:\\Models\\Tower.rvt" now.', 'Save "Tower.rvt" now.'),
        ("Saved C:\\Models\\Tower.rvt and closed it.", "Saved Tower.rvt and closed it."),
        (r"Open \\host\share\Tower.rvt next.", "Open Tower.rvt next."),
        ("Open //host/share/Tower.rvt next.", "Open Tower.rvt next."),
        (r'Open "\\host\my share\Tower.rvt" next.', 'Open "Tower.rvt" next.'),
        (
            "See https://example.com/a/b.html for help.",
            "See https://example.com/a/b.html for help.",
        ),
        ("Open RSN://srv/AR/Tower.rvt next.", "Open Tower.rvt next."),
        ("Open C:/Models/Tower.rvt next.", "Open Tower.rvt next."),
        (
            'Save "C:\\My Models\\Tower North.rvt" now.',
            'Save "Tower North.rvt" now.',
        ),
        ("Failed at C:\\Models\\Tower.rvt\nRetry now.", "Failed at Tower.rvt\nRetry now."),
        (
            r"Copy C:\Models\Tower.rvt to \\host\share\Copy.rvt today.",
            "Copy Tower.rvt to Copy.rvt today.",
        ),
        ("The document is ready.", "The document is ready."),
        # The same cases as in CommandResponseJsonSerializerTests.cs.
        ("https://host/a/b", "https://host/a/b"),
        ("file:///a/b.rvt", "file:///a/b.rvt"),
        (r"C:\a\b.rvt", "b.rvt"),
        (r"\\srv\share\x.rvt", "x.rvt"),
        (
            r"C:\Models\A.rvt; rollback unverified for D:\Models\B.rvt",
            "A.rvt; rollback unverified for B.rvt",
        ),
        (r"C:\Models\A.rvt and \\srv\share\B.rvt", "A.rvt and B.rvt"),
        (r"C:\Clients, Inc\A.rvt, RSN://srv/Clients/B.rvt", "A.rvt, B.rvt"),
        (r"C:\O'Brien; Sons, Inc\A.rvt", "A.rvt"),
        (r"C:\\Clients, Inc\\A.rvt", "A.rvt"),
        (r"\\?\C:\Clients, Inc\A.rvt", "A.rvt"),
        (r"Cannot open C:\Smith, Jones\Private\Tower.rvt", "Cannot open Tower.rvt"),
        (
            "Synchronize 'Tower' with central C:\\Central, A\\Tower.rvt\nComment 'Levels 1/2 done', relinquish all",
            "Synchronize 'Tower' with central Tower.rvt\nComment 'Levels 1/2 done', relinquish all",
        ),
        (r"Cannot open C:\Smith; Jones\O'Brien\Tower.rvt.", "Cannot open Tower.rvt."),
        (r"Cannot open 'C:\O'Brien, Inc\Tower.rvt', skipped", "Cannot open 'Tower.rvt', skipped"),
        (r'Cannot open "C:\Smith, Jones\Tower.rvt", skipped', 'Cannot open "Tower.rvt", skipped'),
        (r"Cannot open C:\\Smith, Jones\\Tower.rvt", "Cannot open Tower.rvt"),
        (r"Cannot open \\?\C:\Smith, Jones\Tower.rvt", "Cannot open Tower.rvt"),
        (r"Cannot open C:\'24 Projects\Private\Tower.rvt", "Cannot open Tower.rvt"),
        (r"Cannot open C:\, old\; new\Tower.rvt", "Cannot open Tower.rvt"),
        (
            r"Saved C:\Models\A.rvt; rollback unverified (1/2 elements).",
            "Saved A.rvt; rollback unverified (1/2 elements).",
        ),
        (
            r"C:\Models\A.rvt; rollback unverified (1/2 elements).",
            "A.rvt; rollback unverified (1/2 elements).",
        ),
        (
            "Saved C:/Smith, Jones/A.rvt; rollback unverified (1/2 elements).",
            "Saved A.rvt; rollback unverified (1/2 elements).",
        ),
        ("Saved RSN://srv/AR/A.rvt; view/sheet skipped", "Saved A.rvt; view/sheet skipped"),
        (r"Saved 'C:\Models\A.rvt'; view/sheet skipped", "Saved 'A.rvt'; view/sheet skipped"),
        (r"Exported to C:\Smith\Out; 1/2 views done", "Exported to Out; 1/2 views done"),
        (r"Cannot open C:\v1.2; final\Private\Tower.rvt", "Cannot open Tower.rvt"),
        ("Cannot open C:/Smith, 2024/01/Tower.rvt", "Cannot open Tower.rvt"),
        (r"Cannot open C:\Smith; 1/2 done\Private\Tower.rvt", "Cannot open Tower.rvt"),
        (r"path=/\\srv\Smith, Jones\Tower.rvt", "path=/Tower.rvt"),
        (r"Drive C:\ is full", "Drive  is full"),
        (r"Drive 'C:\' is full", r"Drive 'C:\' is full"),
        (
            r"Copied C:\Smith, Jones\A.rvt, \\srv\Smith, Jones\B.rvt and RSN://srv/Smith, Jones/C.rvt",
            "Copied A.rvt, B.rvt and C.rvt",
        ),
        (
            r"Copied C:\Smith, Jones\A.rvt, see https://host/a/b",
            "Copied A.rvt, see https://host/a/b",
        ),
    ],
)
def test_response_message_paths_are_redacted_when_enabled(message, expected):
    response = {"data": {"confirmationText": message}}
    with patch.dict(os.environ, {"REVIT_MCP_REDACT_PATHS": "1"}):
        assert redact_model_paths(response)["data"]["confirmationText"] == expected


@pytest.mark.parametrize(
    "text",
    [
        "Log " + "\\" * 8000 + '"',
        "Log " + "/" * 8000 + '"',
        "Log " + "\\\\/" * 3000 + '"',
        "Log C:" + "\\" * 8000 + '"',
        "Log C:\\a" + "\\" * 8000 + '"',
        "Log C:\\" + "a, " * 3000,
    ],
)
def test_long_separator_runs_are_redacted_fast(text):
    with patch.dict(os.environ, {"REVIT_MCP_REDACT_PATHS": "1"}):
        started = time.monotonic()
        redact_model_paths({"message": text})
        assert time.monotonic() - started < 0.5


def test_response_message_fields_are_redacted_at_any_depth():
    response = {
        "summary": r"Saved C:\Models\Tower.rvt.",
        "data": {
            "error": r"Failed at C:\Models\Tower.rvt",
            "message": r"Read C:/Models/Tower.rvt",
            "warning": r"Check \\host\share\Tower.rvt",
            "warnings": [r"Missing C:\Models\Tower.rvt"],
            "parameterValue": r"C:\Models\Tower.rvt",
        },
    }
    with patch.dict(os.environ, {"REVIT_MCP_REDACT_PATHS": "1"}):
        result = redact_model_paths(response)
    assert result == {
        "summary": "Saved Tower.rvt.",
        "data": {
            "error": "Failed at Tower.rvt",
            "message": "Read Tower.rvt",
            "warning": "Check Tower.rvt",
            "warnings": ["Missing Tower.rvt"],
            "parameterValue": r"C:\Models\Tower.rvt",
        },
    }


def test_response_message_paths_are_unchanged_when_redaction_is_off():
    response = {"summary": r"Saved C:\Models\Tower.rvt"}
    with patch.dict(os.environ, {"REVIT_MCP_REDACT_PATHS": "0"}):
        assert redact_model_paths(response) is response


def test_export_folder_is_redacted_when_enabled():
    response = {"data": {"folder": r"C:\Models\exports\2026", "files": [{"name": "Doors.csv"}]}}
    with patch.dict(os.environ, {"REVIT_MCP_REDACT_PATHS": "1"}):
        assert redact_model_paths(response) == {
            "data": {"folder": "2026", "files": [{"name": "Doors.csv"}]}
        }


def test_nwc_export_defaults_and_options_reach_channel():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(server.call_tool("revit_export_nwc", {"path": "C:\\x\\a.nwc"}))
    payload = execute.await_args.args[0].payload
    assert execute.await_args.args[1] == 1800
    assert payload == {
        "command": "export-nwc",
        "targetProcessId": 42,
        "path": "C:\\x\\a.nwc",
        "overwrite": False,
        "dryRun": False,
        "confirmToken": None,
    }


def test_cad_actions_map_arguments_and_timeouts():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_link_cad",
            {
                "path": r"C:\Plans\Floor.dwg",
                "view": 12,
                "link": False,
                "layers": ["Walls"],
                "dry_run": True,
            },
        )
    )
    assert execute.await_args.args[1] == 600
    assert execute.await_args.args[0].payload == {
        "command": "link-cad",
        "targetProcessId": 42,
        "path": r"C:\Plans\Floor.dwg",
        "view": "12",
        "level": None,
        "cadLink": False,
        "origin": "internal",
        "units": "auto",
        "layers": ["Walls"],
        "dryRun": True,
    }
    asyncio.run(
        server.call_tool(
            "revit_walls_from_cad",
            {"cad_id": 17, "layers": ["Walls"], "level": "Level 1", "min_length_mm": 500},
        )
    )
    assert execute.await_args.args[0].payload == {
        "command": "walls-from-cad",
        "targetProcessId": 42,
        "cadId": 17,
        "layers": ["Walls"],
        "level": "Level 1",
        "wallType": None,
        "heightMm": 3000,
        "minThicknessMm": 80,
        "maxThicknessMm": 700,
        "minLengthMm": 500,
        "maxGapMm": 3000,
        "join": True,
        "dryRun": False,
    }


@pytest.mark.parametrize("max_gap_mm", [-1, float("inf"), float("nan")])
def test_walls_from_cad_rejects_invalid_gap(max_gap_mm):
    import asyncio

    server, execute, _ = action_server()
    with pytest.raises((ToolError, ValueError)):
        asyncio.run(
            server.call_tool(
                "revit_walls_from_cad",
                {
                    "cad_id": 17,
                    "layers": ["Walls"],
                    "level": "L1",
                    "max_gap_mm": max_gap_mm,
                },
            )
        )
    execute.assert_not_awaited()


def test_file_export_maps_targets_options_and_timeout():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_export",
            {
                "format": "pdf",
                "sheets": ["A1"],
                "all_sheets": True,
                "output_dir": r"C:\Exports",
                "options": {"combine": False},
                "overwrite": True,
                "dry_run": True,
                "timeout_seconds": 600,
            },
        )
    )
    assert execute.await_args.args[1] == 600
    assert execute.await_args.args[0].payload == {
        "command": "export",
        "targetProcessId": 42,
        "format": "pdf",
        "views": None,
        "sheets": ["A1"],
        "sheetSet": None,
        "allSheets": True,
        "folder": r"C:\Exports",
        "options": {"combine": False},
        "overwrite": True,
        "dryRun": True,
        "confirmToken": None,
    }


@pytest.mark.parametrize("process_models", [False, True])
@pytest.mark.parametrize(
    "options,message",
    [
        ({"site_placement": 1}, "Supported keys:"),
        ({"SitePlacement": "1"}, "Supported keys:"),
        ({"IFCFileType": "IfcZIP"}, "Supported keys:"),
        ({"combine": False}, "Supported keys:"),
        ({"ActivePhaseId": "123"}, "Supported keys:"),
        ({"UseActiveViewGeometry": True}, "Supported keys:"),
        ({"version": "IFC9"}, "Supported IFC version values:"),
        ({"space_boundaries": 3}, "Supported IFC space_boundaries values:"),
        ({"space_boundaries": True}, "Supported IFC space_boundaries values:"),
        ({"export_base_quantities": "true"}, "Supported IFC export_base_quantities values:"),
        ({"split_walls_by_level": 1}, "Supported IFC split_walls_by_level values:"),
        ({"file_name": 123}, "IFC file_name must be a string."),
    ],
)
def test_ifc_refuses_unapplied_or_invalid_options_before_submission(
    process_models, options, message
):
    import asyncio

    server, execute, _ = action_server()
    export = {"format": "ifc", "options": options}
    name = "revit_process_models" if process_models else "revit_export"
    arguments = (
        {"paths": [r"C:\Models\sample.rvt"], "exports": [export]}
        if process_models
        else {**export, "dry_run": True}
    )
    with pytest.raises((ToolError, ValueError), match=message):
        asyncio.run(server.call_tool(name, arguments))
    execute.assert_not_awaited()


@pytest.mark.parametrize("process_models", [False, True])
@pytest.mark.parametrize("version", ["IFC2x3CV2", "IFC4RV", "IFC4x3"])
def test_ifc_applied_options_reach_the_exporter_unchanged(process_models, version):
    import asyncio

    server, execute, _ = action_server()
    options = {
        "version": version,
        "file_name": "sample",
        "export_base_quantities": False,
        "space_boundaries": 2,
        "split_walls_by_level": False,
    }
    export = {"format": "ifc", "views": ["{3D}"], "options": options}
    name = "revit_process_models" if process_models else "revit_export"
    arguments = (
        {"paths": [r"C:\Models\sample.rvt"], "exports": [export]} if process_models else export
    )
    asyncio.run(server.call_tool(name, arguments))
    payload = execute.await_args.args[0].payload
    if process_models:
        payload = payload["process"]["exports"][0]
    assert payload["options"] == options
    assert payload["views"] == ["{3D}"]


def test_nwc_xml_and_explicit_false_reach_channel():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_export_nwc",
            {
                "path": "C:\\x\\a.nwc",
                "settings_xml": "C:\\x\\settings.xml",
                "export_links": False,
            },
        )
    )
    payload = execute.await_args.args[0].payload
    assert payload["settingsXml"] == "C:\\x\\settings.xml"
    assert payload["exportLinks"] is False
    assert "parameters" not in payload


def test_nwc_export_overrides_reach_channel():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_export_nwc",
            {
                "path": "C:\\x\\a.nwc",
                "scope": "selection",
                "element_ids": [1],
                "coordinates": "internal",
                "parameters": "none",
                "export_element_ids": False,
                "convert_element_properties": True,
                "export_parts": True,
                "export_room_as_attribute": False,
                "export_room_geometry": False,
                "convert_lights": True,
                "convert_linked_cad_formats": False,
                "export_links": True,
                "export_urls": False,
                "divide_file_into_levels": False,
                "find_missing_materials": False,
                "faceting_factor": 5,
                "overwrite": True,
                "dry_run": True,
                "timeout_seconds": 900,
            },
        )
    )
    payload = execute.await_args.args[0].payload
    assert execute.await_args.args[1] == 900
    assert payload["elementIds"] == [1]
    assert payload["coordinates"] == "internal"
    assert payload["parameters"] == "none"
    for key in (
        "exportElementIds",
        "exportRoomAsAttribute",
        "exportRoomGeometry",
        "convertLinkedCadFormats",
        "exportUrls",
        "divideFileIntoLevels",
        "findMissingMaterials",
    ):
        assert payload[key] is False
    for key in ("convertElementProperties", "exportParts", "convertLights", "exportLinks"):
        assert payload[key] is True
    assert payload["facetingFactor"] == 5
    assert payload["overwrite"] is True
    assert payload["dryRun"] is True


def test_align_link_datums_payload_and_timeout():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_align_link_datums",
            {
                "link": "AR.rvt : 1",
                "kinds": ["grids"],
                "name_map": {"A": "A1"},
                "level_offset_mm": 150,
                "dry_run": True,
                "timeout_seconds": 600,
            },
        )
    )
    job = execute.await_args.args[0]
    assert job.command == "align-link-datums"
    assert job.payload["nameMap"] == {"A": "A1"}
    assert job.payload["dryRun"] is True
    assert execute.await_args.args[1] == 600


def test_undo_last_sends_command_without_extra_arguments():
    import asyncio

    server, execute, host = action_server()
    asyncio.run(server.call_tool("revit_undo_last", {"document": "Model"}))
    job = execute.await_args.args[0]
    assert job.command == "undo-last"
    assert job.payload["targetDocument"] == "Model"
    host.list_revit_instances.assert_awaited_once()


def test_undo_last_passes_workstation_read_only_refusal():
    import asyncio

    server, execute, host = action_server(read_only=True)
    result = asyncio.run(server.call_tool("revit_undo_last", {}))
    assert "read-only mode" in str(result)
    execute.assert_awaited_once()
    host.list_revit_instances.assert_awaited_once()


def test_align_link_datums_rejects_invalid_timeout():
    import asyncio

    server, execute, _ = action_server()
    with pytest.raises(Exception):
        asyncio.run(
            server.call_tool("revit_align_link_datums", {"link": "AR.rvt", "timeout_seconds": 0})
        )
    execute.assert_not_awaited()


def test_compare_link_datums_is_read_only():
    import asyncio

    from revit_model_mcp import server as revit_server

    channel = AsyncMock(return_value={"success": True})
    with patch.object(revit_server, "channel") as mock_channel:
        mock_channel.execute = channel
        asyncio.run(revit_server.revit_compare_link_datums("AR.rvt", name_map={"A": "A1"}))
    job = channel.await_args.args[0]
    assert job.command == "compare-link-datums"
    assert job.payload["nameMap"] == {"A": "A1"}


@pytest.mark.parametrize("timeout_seconds", [None, 900])
def test_action_response_timeout_reaches_channel(timeout_seconds):
    import asyncio

    _, execute, host = action_server()
    timeout = {} if timeout_seconds is None else {"timeout_seconds": timeout_seconds}
    asyncio.run(_send_action(execute, lambda: host, "select", elementIds=[1], **timeout))
    execute.assert_awaited_once()
    assert execute.await_args.args[1:] == (timeout_seconds or 120, None)


@pytest.mark.parametrize(
    "name,arguments,payload",
    [
        ("revit_select", {"element_ids": []}, {"elementIds": []}),
        ("revit_show", {"element_ids": [1]}, {"elementIds": [1], "select": True}),
        ("revit_isolate", {"element_ids": [], "reset": True}, {"elementIds": [], "reset": True}),
        (
            "revit_override_graphics",
            {"element_ids": [1]},
            {
                "elementIds": [1],
                "color": "#FF0000",
                "viewScope": "active",
                "views": None,
                "halftoneOthers": False,
                "lineWeight": None,
                "fill": True,
                "transparency": 0,
                "reset": False,
                "dryRun": False,
            },
        ),
        (
            "revit_override_graphics",
            {"element_ids": [1], "views": [23, "Section A"], "reset": True},
            {
                "elementIds": [1],
                "color": "#FF0000",
                "viewScope": "list",
                "views": ["23", "Section A"],
                "halftoneOthers": False,
                "lineWeight": None,
                "fill": True,
                "transparency": 0,
                "reset": True,
                "dryRun": False,
            },
        ),
        (
            "revit_move",
            {"element_ids": [1], "dx_mm": 304.8, "dy_mm": -50},
            {"elementIds": [1], "dxMm": 304.8, "dyMm": -50.0, "dzMm": 0},
        ),
        (
            "revit_rotate",
            {"element_ids": [1], "angle_deg": 45},
            {"elementIds": [1], "angleDeg": 45.0, "centerMm": None},
        ),
        (
            "revit_copy",
            {"element_ids": [1], "dx_mm": 100, "dy_mm": 0, "count": 2},
            {"elementIds": [1], "dxMm": 100.0, "dyMm": 0.0, "dzMm": 0, "count": 2},
        ),
        (
            "revit_mirror",
            {"element_ids": [1], "axis": "x", "point_mm": [0, 0]},
            {"elementIds": [1], "axis": "x", "pointMm": [0.0, 0.0], "copy": True},
        ),
        (
            "revit_change_type",
            {"element_ids": [1], "type_name": "Basic"},
            {"elementIds": [1], "typeName": "Basic", "family": None},
        ),
        (
            "revit_update_parameters",
            {
                "filters": {"categories": ["Walls"], "level": "L1"},
                "parameter": "Mark",
                "value": "A",
            },
            {
                "queryFilters": {"categories": ["Walls"], "level": "L1"},
                "parameter": "Mark",
                "value": "A",
                "parameterId": None,
                "maxElements": 5000,
                "includeTypeParameters": False,
            },
        ),
        (
            "revit_place_family",
            {"family": "Desk", "type_name": None, "x_mm": 100, "y_mm": 200, "level": "Level 1"},
            {
                "family": "Desk",
                "typeName": None,
                "xMm": 100.0,
                "yMm": 200.0,
                "level": "Level 1",
                "rotationDeg": 0,
            },
        ),
        (
            "revit_create_wall",
            {"start_mm": [0, 0], "end_mm": [2000, 0], "level": "Level 1", "wall_type": None},
            {
                "startMm": [0.0, 0.0],
                "endMm": [2000.0, 0.0],
                "level": "Level 1",
                "wallType": None,
                "heightMm": 3000,
            },
        ),
        (
            "revit_set_parameter",
            {"element_id": 1, "parameter": "Comments", "value": ""},
            {"elementId": 1, "parameter": "Comments", "value": ""},
        ),
        (
            "revit_set_parameter",
            {"element_id": 1, "parameter": "Mark", "parameter_id": "ALL_MODEL_MARK", "value": 12},
            {"elementId": 1, "parameter": "Mark", "parameterId": "ALL_MODEL_MARK", "value": 12},
        ),
        (
            "revit_set_parameter",
            {"element_id": 1, "parameter": "Area", "parameter_id": "123", "value": 2.5},
            {"elementId": 1, "parameter": "Area", "parameterId": "123", "value": 2.5},
        ),
        (
            "revit_delete",
            {"element_ids": [1, 2]},
            {"elementIds": [1, 2], "confirmToken": None},
        ),
    ],
)
@pytest.mark.parametrize("dry_run", [False, True])
@pytest.mark.parametrize(
    "document_arguments",
    [{}, {"document": None}, {"document": "Tower"}, {"targetDocument": "Tower"}],
)
def test_action_arguments_reach_channel_in_millimeters(
    name, arguments, payload, dry_run, document_arguments
):
    import asyncio

    server, execute, _ = action_server()
    if name not in {"revit_select", "revit_show", "revit_isolate"}:
        if dry_run:
            arguments = {**arguments, "dry_run": True}
        payload = {**payload, "dryRun": dry_run}
    asyncio.run(server.call_tool(name, {**arguments, **document_arguments}))
    execute.assert_awaited_once()
    job = execute.await_args.args[0]
    command = name.removeprefix("revit_").replace("_", "-")
    assert job.command == command
    if "Tower" in document_arguments.values():
        payload = {**payload, "targetDocument": "Tower"}
    else:
        assert "targetDocument" not in job.payload
    assert job.payload == {"command": command, **payload, "targetProcessId": 42}


@pytest.mark.parametrize(
    "name,arguments,expected",
    [
        (
            "revit_load_family",
            {"paths": [r"C:\Families\Chair.rfa"]},
            {
                "paths": [r"C:\Families\Chair.rfa"],
                "overwrite": False,
                "overwriteParameterValues": False,
            },
        ),
        (
            "revit_place_families",
            {
                "placements": [
                    {"family": "Chair", "type_name": "A", "x_mm": 1, "y_mm": 2, "level": "L1"}
                ]
            },
            {
                "placements": [
                    {
                        "family": "Chair",
                        "typeName": "A",
                        "xMm": 1.0,
                        "yMm": 2.0,
                        "zMm": 0.0,
                        "level": "L1",
                        "rotationDeg": 0.0,
                    }
                ]
            },
        ),
        (
            "revit_place_families",
            {"at_rooms": {"family": "Chair", "type_name": "A", "level": "L1"}},
            {
                "atRooms": {
                    "family": "Chair",
                    "typeName": "A",
                    "level": "L1",
                    "zMm": 0.0,
                    "rotationDeg": 0.0,
                }
            },
        ),
    ],
)
def test_bulk_family_payloads(name, arguments, expected):
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(server.call_tool(name, arguments))
    payload = execute.await_args.args[0].payload
    for key, value in expected.items():
        assert payload[key] == value
    assert payload["dryRun"] is False


def test_bulk_placement_options_reach_channel():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_place_families",
            {
                "placements": [
                    {
                        "family": "Chair",
                        "type_name": "A",
                        "x_mm": 100,
                        "y_mm": 200,
                        "z_mm": 300,
                        "level": "L1",
                        "host_id": 42,
                        "parameters": {"Mark": "C1"},
                    }
                ],
                "load": [r"C:\Families\Chair.rfa"],
                "stop_on_error": False,
                "timeout_seconds": 600,
            },
        )
    )
    job = execute.await_args.args[0]
    assert job.payload["placements"][0]["hostId"] == 42
    assert job.payload["placements"][0]["zMm"] == 300.0
    assert job.payload["placements"][0]["parameters"] == {"Mark": "C1"}
    assert job.payload["load"] == [r"C:\Families\Chair.rfa"]
    assert job.payload["stopOnError"] is False
    assert execute.await_args.args[1] == 600


def test_batch_accepts_load_family_step():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_run_actions",
            {"steps": [{"action": "load_family", "args": {"paths": [r"C:\Families\Chair.rfa"]}}]},
        )
    )
    step = execute.await_args.args[0].payload["steps"][0]
    assert step["command"] == "load-family"
    assert step["paths"] == [r"C:\Families\Chair.rfa"]
    assert step["overwriteParameterValues"] is False


def test_batch_accepts_override_graphics_step():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_run_actions",
            {
                "steps": [
                    {"action": "override_graphics", "args": {"element_ids": [42], "views": [17]}}
                ]
            },
        )
    )
    step = execute.await_args.args[0].payload["steps"][0]
    assert step["command"] == "override-graphics"
    assert step["viewScope"] == "list"
    assert step["views"] == ["17"]


@pytest.mark.parametrize(
    "name,arguments",
    [
        ("revit_load_family", {"paths": []}),
        ("revit_load_family", {"paths": ["x"] * 101}),
        ("revit_place_families", {}),
        ("revit_place_families", {"placements": [], "at_rooms": {"family": "A", "type_name": "B"}}),
        (
            "revit_place_families",
            {
                "placements": [
                    {"family": "A", "type_name": "B", "x_mm": 0, "y_mm": 0, "level": "L"}
                ]
                * 2001
            },
        ),
        (
            "revit_place_families",
            {
                "placements": [
                    {"family": "A", "type_name": "B", "x_mm": math.inf, "y_mm": 0, "level": "L"}
                ]
            },
        ),
    ],
)
def test_bulk_family_limits(name, arguments):
    import asyncio

    server, execute, _ = action_server()
    with pytest.raises(Exception):
        asyncio.run(server.call_tool(name, arguments))
    execute.assert_not_awaited()


@pytest.mark.parametrize(
    "name,arguments",
    [
        ("revit_select", {"element_ids": [0]}),
        ("revit_select", {"element_ids": [True]}),
        ("revit_select", {"element_ids": [1.5]}),
        ("revit_select", {"element_ids": [2**63]}),
        ("revit_show", {"element_ids": []}),
        ("revit_delete", {"element_ids": []}),
        ("revit_isolate", {"element_ids": []}),
        ("revit_override_graphics", {"element_ids": [], "views": "all"}),
        ("revit_override_graphics", {"element_ids": [1], "color": "red"}),
        ("revit_override_graphics", {"element_ids": [1], "line_weight": 17}),
        ("revit_override_graphics", {"element_ids": [1], "transparency": 101}),
        ("revit_move", {"element_ids": [1], "dx_mm": math.inf, "dy_mm": 0}),
        ("revit_move", {"element_ids": [1], "dx_mm": 0}),
        ("revit_rotate", {"element_ids": [1], "angle_deg": math.inf}),
        ("revit_copy", {"element_ids": [1], "dx_mm": 1, "dy_mm": 0, "count": 101}),
        ("revit_mirror", {"element_ids": [1], "axis": "z", "point_mm": [0, 0]}),
        ("revit_change_type", {"element_ids": [1], "type_name": ""}),
        (
            "revit_update_parameters",
            {"filters": {}, "parameter": "Mark", "value": "A", "max_elements": 20001},
        ),
        (
            "revit_create_wall",
            {"start_mm": [0], "end_mm": [1, 2], "level": "Level 1", "wall_type": None},
        ),
        (
            "revit_create_wall",
            {"start_mm": [0, 0], "end_mm": [0, 0], "level": "Level 1", "wall_type": None},
        ),
        (
            "revit_create_wall",
            {
                "start_mm": [0, 0],
                "end_mm": [1, 2],
                "level": "Level 1",
                "wall_type": None,
                "height_mm": -1,
            },
        ),
        (
            "revit_place_family",
            {"family": " ", "type_name": None, "x_mm": 0, "y_mm": 0, "level": "Level 1"},
        ),
        ("revit_set_parameter", {"element_id": 1, "parameter": " ", "value": "x"}),
        (
            "revit_set_parameter",
            {"element_id": 1, "parameter": "Mark", "parameter_id": " ", "value": 1},
        ),
        (
            "revit_set_parameter",
            {"element_id": 1, "parameter": "Mark", "parameter_id": "0", "value": 1},
        ),
        (
            "revit_set_parameter",
            {"element_id": 1, "parameter": "Mark", "parameter_id": "invalid", "value": 1},
        ),
        ("revit_set_parameter", {"element_id": 1, "parameter": "Mark", "value": True}),
        ("revit_set_parameter", {"element_id": 1, "parameter": "Mark", "value": math.inf}),
    ],
)
def test_invalid_arguments_never_reach_channel(name, arguments):
    import asyncio

    server, execute, host = action_server()
    with pytest.raises(Exception):
        asyncio.run(server.call_tool(name, arguments))
    execute.assert_not_awaited()
    host.list_revit_instances.assert_not_awaited()


@pytest.mark.parametrize(
    "instances,message",
    [
        ([], "No running Revit instance with the add-in"),
        ([{"processId": 1}, {"processId": 2}], "Several Revit instances"),
    ],
)
def test_actions_require_one_revit_instance(instances, message):
    import asyncio

    server, execute, host = action_server()
    host.list_revit_instances.return_value = instances
    with pytest.raises(Exception, match=message):
        asyncio.run(server.call_tool("revit_select", {"element_ids": [1]}))
    execute.assert_not_awaited()


@pytest.mark.parametrize("value,expected", [(0, 0), (304.8, 1), (-609.6, -2), (1, 1 / 304.8)])
def test_mm_conversion(value, expected):
    assert millimeters_to_feet(value) == pytest.approx(expected)


@pytest.mark.parametrize("value", [math.nan, math.inf, -math.inf])
def test_mm_conversion_rejects_non_finite(value):
    with pytest.raises(ValueError):
        millimeters_to_feet(value)


@pytest.mark.parametrize(
    "payload",
    [
        {"command": "move", "elementIds": [1], "dxMm": 10, "dyMm": 0},
        {"command": "delete", "elementIds": [1]},
        {"command": "select", "elementIds": [1]},
        {"command": "isolate", "elementIds": [], "reset": True},
        {"command": "batch", "steps": [{"command": "delete", "elementIds": [1]}]},
    ],
)
@pytest.mark.parametrize(
    "document,error",
    [
        ("Model A", None),
        ("Missing", "The addressed document 'Missing' is not open."),
        (
            "Model",
            "The document reference 'Model' is ambiguous (2 open documents match); "
            "use a more specific substring.",
        ),
    ],
)
def test_addressed_action_channel_preserves_target_and_response(payload, document, error):
    import asyncio

    command = payload["command"]
    job = Job(command, {**payload, "targetProcessId": 42}).for_document(document)
    response = {"command": command, "success": error is None, "activeView": "Model B Plan"}
    if error is None:
        response["data"] = {}
    else:
        response["error"] = error
    host = AsyncMock()
    host.requires_identity = False
    from revit_model_mcp import package_version

    host.instance_info = {"addinVersion": package_version(), "commands": [command]}
    host.select_job.return_value = (host, job)
    host.prepare_job.return_value = set()
    host.wait_until_trigger_is_gone.return_value = JobPickupStatus(True, 0, False, 0)
    host.wait_for_new_response.return_value = "response_action.json"
    host.finish_job.return_value = (json.dumps(response), None)

    result = asyncio.run(RevitChannel(host).execute(job))

    sent = json.loads(host.prepare_job.await_args.args[1])
    correlation_id = sent.pop("correlationId")
    assert len(correlation_id) == 32
    assert len(sent.pop("jobId")) == 32
    assert len(sent.pop("clientId")) == 32
    assert sent.pop("clientName") == "unknown"
    assert sent.pop("attempt") == "initial"
    assert host.wait_for_new_response.await_args.args[3] == correlation_id
    assert sent == {
        **payload,
        "targetProcessId": 42,
        "targetDocument": document,
    }
    assert result == (response if error is None else {**response, "errorCode": "action_failed"})


def test_action_failure_preserves_gate_message_view_and_suggestions():
    response = {
        "command": "place-family",
        "success": False,
        "error": "Family not loaded",
        "activeView": "Level 1",
        "data": {"closestFamilies": ["Office Desk (Furniture)"]},
    }
    assert parse_response(json.dumps(response), "place-family") == {
        **response,
        "errorCode": "action_failed",
    }
    response = {
        "command": "move",
        "success": False,
        "error": "actions disabled on the workstation",
        "activeView": "Level 1",
    }
    assert parse_response(json.dumps(response), "move") == {
        **response,
        "errorCode": "action_failed",
    }


@pytest.mark.parametrize("view_opened", [True, False])
@pytest.mark.parametrize("success", [True, False])
def test_show_response_preserves_view_opened_and_dialogs(view_opened, success):
    response = {
        "command": "show",
        "success": success,
        "activeView": "Level 5 Plan",
        "viewOpened": view_opened,
        "dialogsSuppressed": ["Continue?"],
        "data": {"count": 1},
    }
    if not success:
        response["error"] = "Show failed after opening view"
    assert parse_response(json.dumps(response), "show") == (
        response if success else {**response, "errorCode": "action_failed"}
    )


@pytest.mark.parametrize(
    "steps",
    [
        [],
        [{"action": "select", "args": {"element_ids": []}}] * 51,
        [{"action": "unknown", "args": {}}],
        [{"action": "show", "args": {"element_ids": [1]}}],
        [{"action": "batch", "args": {"steps": []}}],
        [{"action": "move", "args": {"element_ids": [1], "dx_mm": 1, "dy_mm": 0, "typo": 2}}],
        [{"action": "move", "args": {"element_ids": [True], "dx_mm": 1, "dy_mm": 0}}],
        [{"action": "move", "args": {"element_ids": [1], "dx_mm": math.inf, "dy_mm": 0}}],
        [{"action": "move", "args": {"element_ids": [1], "dx_mm": 1}}],
        [
            {
                "action": "set_parameter",
                "args": {"element_id": 1, "parameter": "Mark", "parameter_id": " ", "value": 1},
            }
        ],
        [
            {
                "action": "set_parameter",
                "args": {"element_id": 1, "parameter": "Mark", "parameter_id": "0", "value": 1},
            }
        ],
        [
            {
                "action": "set_parameter",
                "args": {"element_id": 1, "parameter": "Mark", "value": True},
            }
        ],
        [{"action": "isolate", "args": {"element_ids": []}}],
        [{"action": "delete", "args": {"element_ids": list(range(1, 502))}}],
        [
            {
                "action": "create_wall",
                "args": {"start_mm": [0, 0], "end_mm": [0, 0], "level": "01", "wall_type": None},
            }
        ],
    ],
)
def test_batch_invalid_steps_never_reach_channel(steps):
    import asyncio

    server, execute, host = action_server()
    with pytest.raises(Exception):
        asyncio.run(server.call_tool("revit_run_actions", {"steps": steps}))
    execute.assert_not_awaited()
    host.list_revit_instances.assert_not_awaited()


@pytest.mark.parametrize("dry_run", [False, True])
@pytest.mark.parametrize(
    "document_arguments",
    [{}, {"document": None}, {"document": "Tower"}, {"targetDocument": "Tower"}],
)
def test_batch_payload_and_annotations(dry_run, document_arguments):
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_run_actions",
            {
                "steps": [
                    {"action": "move", "args": {"element_ids": [1], "dx_mm": 10, "dy_mm": 0}},
                    {
                        "action": "set_parameter",
                        "args": {
                            "element_id": 1,
                            "parameter": "Comments",
                            "parameter_id": "123",
                            "value": 7,
                        },
                    },
                ],
                "dry_run": dry_run,
                **document_arguments,
            },
        )
    )
    payload = execute.await_args.args[0].payload
    if "Tower" in document_arguments.values():
        document_payload = {"targetDocument": "Tower"}
    else:
        document_payload = {}
        assert "targetDocument" not in payload
    assert payload == {
        "command": "batch",
        "targetProcessId": 42,
        **document_payload,
        "dryRun": dry_run,
        "steps": [
            {
                "command": "move",
                "elementIds": [1],
                "dxMm": 10,
                "dyMm": 0,
                "dzMm": 0,
                "dryRun": False,
            },
            {
                "command": "set-parameter",
                "elementId": 1,
                "parameter": "Comments",
                "parameterId": "123",
                "value": 7,
                "dryRun": False,
            },
        ],
    }
    tools = asyncio.run(server.list_tools())
    tool = next(tool for tool in tools if tool.name == "revit_run_actions")
    assert tool.annotations.read_only_hint is False
    assert tool.annotations.destructive_hint is True
    assert tool.annotations.idempotent_hint is False


def test_update_parameters_batch_uses_query_filter_names():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_run_actions",
            {
                "steps": [
                    {
                        "action": "update_parameters",
                        "args": {
                            "filters": {
                                "categories": ["Walls"],
                                "level": "Level 1",
                                "type_name": "Basic",
                                "area_scheme": "Gross",
                                "parameter_filters": [
                                    {"parameter": "Mark", "operator": "not_empty"}
                                ],
                            },
                            "parameter": "Comments",
                            "value": "Reviewed",
                        },
                    }
                ]
            },
        )
    )
    step = execute.await_args.args[0].payload["steps"][0]
    assert step["command"] == "update-parameters"
    assert step["queryFilters"] == {
        "categories": ["Walls"],
        "level": "Level 1",
        "type": "Basic",
        "areaScheme": "Gross",
        "parameterFilters": [{"parameter": "Mark", "operator": "not_empty"}],
    }
    assert step["parameter"] == "Comments"
    assert step["value"] == "Reviewed"
    assert step["maxElements"] == 5000
    assert step["includeTypeParameters"] is False


def test_update_parameters_normalizes_filters_and_type_opt_in():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_update_parameters",
            {
                "filters": {
                    "categories": [" Walls ", "walls"],
                    "parameter_filters": [{"parameter": " Mark ", "operator": " NOT_EMPTY "}],
                },
                "parameter": "Comments",
                "value": "Reviewed",
                "include_type_parameters": True,
            },
        )
    )
    payload = execute.await_args.args[0].payload
    assert payload["queryFilters"] == {
        "categories": ["Walls"],
        "parameterFilters": [{"parameter": "Mark", "operator": "not_empty"}],
    }
    assert payload["includeTypeParameters"] is True


def test_update_parameters_rejects_invalid_parameter_filters():
    with pytest.raises(ValueError, match="requires parameter and operator"):
        query_filter_payload(UpdateFilters(parameter_filters=[{"parameter": "Mark"}]))


def test_in_process_action_titles():
    import asyncio

    server = MCPServer("action-titles")
    register_actions(server, AsyncMock(), lambda: AsyncMock())
    tools = asyncio.run(server.list_tools())
    assert {tool.name for tool in tools} == ACTION_TOOLS
    for tool in tools:
        assert tool.title and len(tool.title) <= 40
        assert tool.annotations.title == tool.title
        assert tool.annotations.read_only_hint is (tool.name in SESSION_TOOLS)
        assert tool.annotations.destructive_hint is (tool.name not in SESSION_TOOLS)


def test_edit_families_maps_discriminated_operations_and_defaults():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_edit_families",
            {
                "families": ["Door"],
                "operations": [
                    {
                        "op": "add_shared_parameters",
                        "parameters": [{"name": "Tag", "group": "Data"}],
                    },
                    {"op": "remove_parameters", "names": ["Old"]},
                    {"op": "purge"},
                    {"op": "set_shared", "shared": True},
                ],
            },
        )
    )
    job = execute.await_args.args[0]
    assert job.command == "edit-families"
    assert job.payload["overwriteParameterValues"] is False
    assert job.payload["stopOnError"] is True
    assert job.payload["dryRun"] is False
    assert job.payload["operations"][0]["replaceFamilyParameter"] is False
    assert job.payload["operations"][0]["parameters"][0]["instance"] is True
    assert job.payload["operations"][1]["includeShared"] is False
    assert execute.await_args.args[1] == 1800


def test_edit_families_rejects_unknown_op_and_empty_names():
    import asyncio

    server, execute, _ = action_server()
    for operations in ([{"op": "unknown"}], [{"op": "remove_parameters", "names": []}]):
        with pytest.raises(Exception):
            asyncio.run(server.call_tool("revit_edit_families", {"operations": operations}))
    execute.assert_not_awaited()


def test_document_lifecycle_explicit_pid_precedes_document_and_rejects_contradiction():
    import asyncio

    server, execute, host = action_server()
    host.list_revit_instances.return_value = [
        {"processId": 42, "documentTitle": "Tower"},
        {"processId": 84, "documentTitle": "Depot"},
    ]
    asyncio.run(
        server.call_tool("revit_open_document", {"path": r"C:\models\new.rvt", "processId": 84})
    )
    assert execute.await_args.args[0].payload["targetProcessId"] == 84
    execute.reset_mock()
    with pytest.raises(Exception, match="Document 'Tower' is not open in Revit process 84"):
        asyncio.run(
            server.call_tool("revit_close_document", {"document": "Tower", "process_id": 84})
        )
    execute.assert_not_awaited()
    with pytest.raises(Exception):
        asyncio.run(
            server.call_tool("revit_open_document", {"path": r"C:\models\new.rvt", "process_id": 0})
        )
    execute.assert_not_awaited()


def test_view_and_sheet_action_mapping():
    import asyncio

    server, execute, _ = action_server()
    cases = [
        (
            "revit_create_view",
            {"kind": "section", "box": {"min_mm": [0, 0, 0], "max_mm": [100, 100, 100]}},
            "create-view",
            "box",
        ),
        (
            "revit_duplicate_view",
            {"view": "Level 1", "mode": "dependent"},
            "duplicate-view",
            "mode",
        ),
        (
            "revit_apply_view_template",
            {"views": ["Level 1"], "template": "Plan"},
            "apply-view-template",
            "views",
        ),
        ("revit_create_sheet", {"number": "A101", "name": "Plan"}, "create-sheet", "titleBlock"),
        (
            "revit_place_views_on_sheet",
            {"sheet": "A101", "views": [{"view": "Level 1", "x_mm": 10, "y_mm": 20}]},
            "place-views-on-sheet",
            "placements",
        ),
    ]
    for tool, arguments, command, key in cases:
        asyncio.run(server.call_tool(tool, arguments))
        payload = execute.await_args.args[0].payload
        assert payload["command"] == command
        assert key in payload
        if command == "create-view":
            assert payload["box"] == {"minMm": [0.0, 0.0, 0.0], "maxMm": [100.0, 100.0, 100.0]}
        if command == "place-views-on-sheet":
            assert payload["placements"] == [{"view": "Level 1", "xMm": 10.0, "yMm": 20.0}]


@pytest.mark.parametrize("sheet", [3327617, "3327617", "A101", "Ground floor plan"])
def test_place_views_on_sheet_accepts_sheet_references(sheet):
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_place_views_on_sheet",
            {
                "sheet": sheet,
                "views": [{"view": "Level 1"}],
            },
        )
    )
    assert execute.await_args.args[0].payload["sheet"] == str(sheet)


def test_tag_elements_mapping_and_validation():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_tag_elements",
            {"view": "Level 1", "categories": ["Doors"], "leader": True, "tag_type": "Door Tag"},
        )
    )
    payload = execute.await_args.args[0].payload
    assert payload["command"] == "tag-elements"
    assert payload["view"] == "Level 1"
    assert payload["categories"] == ["Doors"]
    assert payload["elementIds"] is None
    assert payload["leader"] is True
    assert payload["orientation"] == "horizontal"
    assert payload["typeName"] == "Door Tag"
    assert payload["maxElements"] == 500
    assert payload["skipTagged"] is True
    assert payload["dryRun"] is False
    asyncio.run(
        server.call_tool(
            "revit_tag_elements",
            {"view": 123, "element_ids": [5, 6], "max_elements": 20, "dry_run": True},
        )
    )
    payload = execute.await_args.args[0].payload
    assert payload["view"] == "123"
    assert payload["elementIds"] == [5, 6]
    assert payload["dryRun"] is True
    assert payload["maxElements"] == 20
    execute.reset_mock()
    for invalid in (
        {"view": "Level 1"},
        {"view": "Level 1", "categories": ["Doors"], "element_ids": [1]},
        {"view": "Level 1", "categories": []},
        {"view": "Level 1", "element_ids": [0]},
        {"view": "Level 1", "categories": ["Doors"], "orientation": "diagonal"},
    ):
        with pytest.raises(Exception):
            asyncio.run(server.call_tool("revit_tag_elements", invalid))
    execute.assert_not_awaited()
    blocked, blocked_execute, _ = action_server(read_only=True)
    result = asyncio.run(
        blocked.call_tool("revit_tag_elements", {"view": "Level 1", "categories": ["Doors"]})
    )
    assert "read-only mode" in str(result)
    blocked_execute.assert_awaited_once()


def test_create_schedule_mapping_and_validation():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_create_schedule",
            {
                "category": "Doors",
                "fields": ["Mark", "Level"],
                "name": "Door list",
                "filters": [
                    {"field": "Level", "operator": "equal", "value": "Level 1"},
                    {"field": "Width", "operator": "greater_than", "value": 900},
                    {"field": "Mark", "operator": "has_value"},
                    {"field": "Fire Rating", "operator": "equal", "value": True},
                ],
                "sort": [{"field": "Level", "header": True}, {"field": "Mark", "descending": True}],
                "itemized": False,
                "area_scheme_id": 77,
            },
        )
    )
    payload = execute.await_args.args[0].payload
    assert payload["areaSchemeId"] == 77
    assert payload["command"] == "create-schedule"
    assert payload["category"] == "Doors"
    assert payload["scheduleFields"] == ["Mark", "Level"]
    assert payload["name"] == "Door list"
    assert payload["itemized"] is False
    assert payload["scheduleFilters"] == [
        {"field": "Level", "operator": "equal", "value": "Level 1"},
        {"field": "Width", "operator": "greater_than", "value": "900"},
        {"field": "Mark", "operator": "has_value", "value": None},
        {"field": "Fire Rating", "operator": "equal", "value": "1"},
    ]
    assert payload["scheduleSort"] == [
        {
            "field": "Level",
            "descending": False,
            "header": True,
            "footer": False,
            "blankLine": False,
        },
        {"field": "Mark", "descending": True, "header": False, "footer": False, "blankLine": False},
    ]
    execute.reset_mock()
    for invalid in (
        {"category": "Doors", "fields": []},
        {
            "category": "Doors",
            "fields": ["Mark"],
            "filters": [{"field": "Mark", "operator": "equal"}],
        },
        {
            "category": "Doors",
            "fields": ["Mark"],
            "filters": [{"field": "Mark", "operator": "has_value", "value": "x"}],
        },
        {
            "category": "Doors",
            "fields": ["Mark"],
            "filters": [{"field": "Mark", "operator": "like", "value": "x"}],
        },
        {"category": "", "fields": ["Mark"]},
        {"category": "Areas", "fields": ["Name"], "area_scheme_id": 0},
        {"category": "Areas", "fields": ["Name"], "area_scheme_id": "x"},
    ):
        with pytest.raises(Exception):
            asyncio.run(server.call_tool("revit_create_schedule", invalid))
    execute.assert_not_awaited()
    blocked, blocked_execute, _ = action_server(read_only=True)
    result = asyncio.run(
        blocked.call_tool("revit_create_schedule", {"category": "Doors", "fields": ["Mark"]})
    )
    assert "read-only mode" in str(result)
    blocked_execute.assert_awaited_once()


def test_create_view_batch_mapping_and_validation():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_run_actions",
            {
                "steps": [
                    {"action": "create_view", "args": {"kind": "floor_plan", "level": "Level 1"}}
                ]
            },
        )
    )
    assert execute.await_args.args[0].payload["steps"][0]["command"] == "create-view"
    with pytest.raises((ToolError, ValueError)):
        asyncio.run(server.call_tool("revit_create_view", {"kind": "section"}))


@pytest.mark.parametrize(
    "bounds", [{}, {"element_ids": [1]}, {"box": {"min_mm": [0, 0, 0], "max_mm": [100, 100, 100]}}]
)
def test_create_view_3d_defaults_and_optional_bounds(bounds):
    import asyncio

    from revit_model_mcp.actions import ActionStep

    server, execute, _ = action_server()
    asyncio.run(server.call_tool("revit_create_view", {"kind": "3d", **bounds}))
    payload = execute.await_args.args[0].payload
    assert payload["displayStyle"] == "shaded"
    assert payload["detailLevel"] == "fine"
    assert payload["elementIds"] == bounds.get("element_ids")
    assert (payload["box"] is None) == ("box" not in bounds)
    step = ActionStep(action="create_view", args={"kind": "3d", **bounds})
    assert step.payload()["displayStyle"] == "shaded"
    assert step.payload()["detailLevel"] == "fine"


def test_create_view_explicit_styles_and_plan_defaults():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_create_view",
            {
                "kind": "3d",
                "display_style": "consistent_colors",
                "detail_level": "medium",
            },
        )
    )
    assert execute.await_args.args[0].payload["displayStyle"] == "consistent_colors"
    assert execute.await_args.args[0].payload["detailLevel"] == "medium"
    asyncio.run(server.call_tool("revit_create_view", {"kind": "floor_plan", "level": "L1"}))
    assert execute.await_args.args[0].payload["displayStyle"] is None
    assert execute.await_args.args[0].payload["detailLevel"] is None


@pytest.mark.parametrize(
    "arguments",
    [
        {"kind": "section"},
        {"kind": "floor_plan"},
        {"kind": "3d", "box": {"min_mm": [0, 0, 0], "max_mm": [1, 1, 1]}, "element_ids": [1]},
        {"kind": "drafting", "element_ids": [1]},
        {"kind": "3d", "display_style": "wireframe"},
        {"kind": "3d", "detail_level": "undefined"},
        {"kind": "3d", "element_ids": []},
        {"kind": "3d", "box": {"min_mm": [0, 0, 0], "max_mm": [0, 1, 1]}},
    ],
)
def test_create_view_validation_is_clean_tool_error(arguments):
    import asyncio

    server, execute, _ = action_server()
    with pytest.raises(ToolError) as error:
        asyncio.run(server.call_tool("revit_create_view", arguments))
    assert "Traceback" not in str(error.value)
    execute.assert_not_awaited()


def test_create_mep_run_maps_points_sizes_and_batch():
    import asyncio

    server, execute, _ = action_server()
    arguments = {
        "kind": "duct",
        "points_mm": [[0, 0], [1000, 0], [1000, 1000, 3000]],
        "level": "Level 1",
        "width_mm": 400,
        "height_mm": 200,
        "connect_to": 42,
        "dry_run": True,
    }
    asyncio.run(server.call_tool("revit_create_mep_run", arguments))
    payload = execute.await_args.args[0].payload
    assert payload["command"] == "create-mep-run"
    assert payload["pointsMm"] == arguments["points_mm"]
    assert payload["widthMm"] == 400
    assert payload["heightMm"] == 200
    assert payload["connectTo"] == 42
    assert payload["dryRun"] is True

    asyncio.run(
        server.call_tool(
            "revit_run_actions", {"steps": [{"action": "create_mep_run", "args": arguments}]}
        )
    )
    assert execute.await_args.args[0].payload["steps"][0]["command"] == "create-mep-run"


@pytest.mark.parametrize(
    "arguments",
    [
        {"kind": "duct", "points_mm": [[0, 0]], "level": "L1"},
        {"kind": "pipe", "points_mm": [[0, 0], [0, 0]], "level": "L1"},
        {"kind": "conduit", "points_mm": [[0, 0], [100, 0]], "level": "L1", "width_mm": 10},
        {"kind": "cable_tray", "points_mm": [[0, 0], [100, 0]], "level": "L1", "diameter_mm": 10},
        {
            "kind": "duct",
            "points_mm": [[0, 0], [100, 0]],
            "level": "L1",
            "width_mm": 10,
            "diameter_mm": 10,
        },
    ],
)
def test_create_mep_run_rejects_invalid_geometry_and_sizes(arguments):
    import asyncio

    server, execute, _ = action_server()
    with pytest.raises((ToolError, ValueError)):
        asyncio.run(server.call_tool("revit_create_mep_run", arguments))
    execute.assert_not_awaited()


def test_batch_actions_and_process_models_schema_match():
    import asyncio

    from revit_model_mcp.actions import _BATCH_FIELDS, ActionStep

    actions = set(_BATCH_FIELDS)
    assert set(ActionStep.model_json_schema()["properties"]["action"]["enum"]) == actions
    assert {"override_graphics", "create_mep_run"} <= actions
    server, _, _ = action_server()
    tools = asyncio.run(server.list_tools())
    for name in ("revit_run_actions", "revit_process_models"):
        schema = next(tool.input_schema for tool in tools if tool.name == name)
        assert set(schema["$defs"]["ActionStep"]["properties"]["action"]["enum"]) == actions


@pytest.mark.parametrize(
    "zoom,mode,ids",
    [("fit", "fit", None), ("none", "none", None), ([42, 43, 42], "elements", [42, 43])],
)
def test_activate_view_zoom_mapping(zoom, mode, ids):
    import asyncio

    server, execute, _ = action_server()
    result = asyncio.run(server.call_tool("revit_activate_view", {"view": "L1", "zoom": zoom}))
    assert not result.is_error
    payload = execute.await_args.args[0].payload
    assert payload["zoom"] == mode
    assert payload.get("zoomElementIds") == ids


@pytest.mark.parametrize("zoom", ["invalid", [], [0], [-1], [True], [1.5], ["42"]])
def test_activate_view_rejects_invalid_zoom(zoom):
    import asyncio

    server, execute, _ = action_server()
    with pytest.raises(ToolError):
        asyncio.run(server.call_tool("revit_activate_view", {"view": "L1", "zoom": zoom}))
    execute.assert_not_awaited()


def test_activate_view_element_zoom_refused_in_read_only_mode():
    import asyncio

    server, execute, _ = action_server(read_only=True)
    result = asyncio.run(server.call_tool("revit_activate_view", {"view": "L1", "zoom": [42]}))
    assert "read-only mode" in str(result)
    execute.assert_awaited_once()


def test_cancel_action_job_maps_polling_request_and_read_only_gate():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(server.call_tool("revit_cancel_job", {"job_id": "a" * 32, "process_id": 42}))
    job = execute.await_args.args[0]
    assert job.command == "jobs"
    assert job.payload["fetchJobId"] == "a" * 32
    assert job.payload["requestCancellation"] is True
    assert job.payload["targetProcessId"] == 42
    blocked, blocked_execute, _ = action_server(read_only=True)
    result = asyncio.run(blocked.call_tool("revit_cancel_job", {"job_id": "a" * 32}))
    assert "read-only mode" in str(result)
    blocked_execute.assert_awaited_once()


def test_process_progress_current_path_is_redacted():
    with patch.dict(os.environ, {"REVIT_MCP_REDACT_PATHS": "1"}):
        assert redact_model_paths({"progress": {"currentPath": r"C:\Private\Model.rvt"}}) == {
            "progress": {"currentPath": "Model.rvt"}
        }
        assert redact_model_paths({"message": r"Model 3 of 12: C:\Private\Model.rvt"}) == {
            "message": "Model 3 of 12: Model.rvt"
        }


@pytest.mark.parametrize(
    ("tool_name", "expected_text"),
    [
        ("revit_update_parameters", ["skipped.inGroup", "dry_run", "Group members"]),
        ("revit_set_parameter", ["Group members", "clear message", "dry_run"]),
        *(
            (name, ["skipped.pinned", "skipped.hosted", "skipped.constrained"])
            for name in ("revit_move", "revit_rotate", "revit_mirror")
        ),
        ("revit_walls_from_cad", ["unjoinedEnds", "unjoinedReasons", "dry_run"]),
        *(
            (name, ["skipped.inGroup", "dry_run", "every element"])
            for name in (
                "revit_move",
                "revit_rotate",
                "revit_copy",
                "revit_mirror",
                "revit_change_type",
            )
        ),
    ],
)
def test_preflight_tool_descriptions(tool_name, expected_text):
    import asyncio

    server = MCPServer("preflight-descriptions")
    register_actions(server, AsyncMock(), lambda: AsyncMock())
    tools = asyncio.run(server.list_tools())
    description = next(tool.description for tool in tools if tool.name == tool_name)
    for text in expected_text:
        assert text in description


def test_mirror_batch_step_keeps_copy_arg():
    from revit_model_mcp.actions import ActionStep

    base = {"element_ids": [1], "axis": "x", "point_mm": [0, 0]}
    assert ActionStep(action="mirror", args=base).args["copy"] is True
    assert ActionStep(action="mirror", args={**base, "copy": False}).args["copy"] is False


def test_actions_import_emits_no_user_warning():
    import subprocess
    import sys

    result = subprocess.run(
        [sys.executable, "-W", "error::UserWarning", "-c", "import revit_model_mcp.actions"],
        check=False,
    )
    assert result.returncode == 0


CONFIRMED_TOOL_CALLS = {
    "revit_delete": {"element_ids": [1, 2]},
    "revit_remove_links": {"links": ["Link A"]},
    "revit_execute_code": {"code": "return 42;"},
    "revit_export": {"format": "pdf", "all_sheets": True, "overwrite": True},
    "revit_export_nwc": {"path": "C:\\out\\model.nwc", "overwrite": True},
}


@pytest.mark.parametrize("tool", CONFIRMED_TOOL_CALLS)
def test_confirmation_token_is_mapped_into_payload(tool):
    import asyncio

    server, execute, _ = action_server()
    arguments = CONFIRMED_TOOL_CALLS[tool]
    asyncio.run(server.call_tool(tool, arguments))
    assert execute.await_args.args[0].payload["confirmToken"] is None
    asyncio.run(server.call_tool(tool, {**arguments, "confirm_token": "tok-1"}))
    assert execute.await_args.args[0].payload["confirmToken"] == "tok-1"


@pytest.mark.parametrize("tool", ["revit_remove_links", "revit_execute_code", "revit_delete"])
def test_confirmation_two_step_flow_repeats_arguments(tool):
    import asyncio

    server, execute, _ = action_server()
    execute.side_effect = [
        {
            "success": True,
            "data": {
                "needsConfirmation": True,
                "confirmationText": "Confirm.",
                "confirmToken": "tok-2",
            },
        },
        {"success": True, "data": {}, "activeView": "Level 1"},
    ]
    arguments = CONFIRMED_TOOL_CALLS[tool]
    asyncio.run(server.call_tool(tool, arguments))
    asyncio.run(server.call_tool(tool, {**arguments, "confirm_token": "tok-2"}))
    first = execute.await_args_list[0].args[0].payload
    second = execute.await_args_list[1].args[0].payload
    assert first["confirmToken"] is None
    assert second["confirmToken"] == "tok-2"
    assert {k: v for k, v in first.items() if k != "confirmToken"} == {
        k: v for k, v in second.items() if k != "confirmToken"
    }


def test_confirmation_tools_describe_confirm_token():
    import asyncio

    server, _, _ = action_server()
    tools = {tool.name: tool.description for tool in asyncio.run(server.list_tools())}
    for name in CONFIRMED_TOOL_CALLS:
        assert "confirm_token" in tools[name], name
    assert "confirm_token" in tools["revit_process_models"]
    assert 'transaction="none" is refused' in tools["revit_execute_code"]


@pytest.mark.parametrize(
    "name,arguments,command",
    [
        ("revit_select", {"element_ids": [1]}, "select"),
        ("revit_cancel_job", {"job_id": "a" * 32}, "jobs"),
    ],
)
def test_read_only_action_result_has_error_code(name, arguments, command):
    import asyncio

    server, execute, host = action_server(read_only=True)
    result = asyncio.run(server.call_tool(name, arguments))
    assert result.is_error is False
    assert result.structured_content == {
        "success": False,
        "command": command,
        "error": "read-only mode",
        "errorCode": "read_only",
        **({"processId": 42} if command != "jobs" else {}),
    }
    execute.assert_awaited_once()
    if name == "revit_cancel_job":
        host.list_revit_instances.assert_not_awaited()
    else:
        host.list_revit_instances.assert_awaited_once()


def test_process_models_dry_run_forces_auto_transaction_and_warns():
    import asyncio

    server, execute, _ = action_server()
    execute.return_value["warnings"] = ["existing warning"]
    result = asyncio.run(
        server.call_tool(
            "revit_process_models",
            {
                "paths": [r"C:\Models\A.rvt"],
                "code": {"code": "return 1;", "transaction": "none"},
                "dry_run": True,
            },
        )
    )
    process = execute.await_args.args[0].payload["process"]
    assert process["code"]["transaction"] == "auto"
    assert process["dryRun"] is True
    assert result.structured_content["warnings"] == [
        "existing warning",
        "dry_run forced transaction=auto",
    ]


@pytest.mark.parametrize(
    "output",
    [
        {"save": {"mode": "output_dir", "output_dir": r"C:\Out"}},
        {"exports": [{"format": "ifc"}]},
        {"exports": [{"format": "ifc", "output_dir": r"C:\Out\{model}"}]},
    ],
)
def test_process_models_refuses_output_name_collisions_before_submission(output):
    import asyncio

    server, execute, _ = action_server()
    with pytest.raises(ToolError, match="Sources share a model name") as error:
        asyncio.run(
            server.call_tool(
                "revit_process_models",
                {
                    "paths": [r"C:\First\Model.rvt", "D:/Second/MODEL.RVT"],
                    **output,
                },
            )
        )
    assert '"Model"' in str(error.value)
    assert r"C:\First\Model.rvt" in str(error.value)
    assert "D:/Second/MODEL.RVT" in str(error.value)
    execute.assert_not_awaited()


def test_process_models_accepts_distinct_output_names():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_process_models",
            {
                "paths": [r"C:\First\A.rvt", r"D:\Second\B.rvt"],
                "save": {"mode": "output_dir", "output_dir": r"C:\Out"},
            },
        )
    )
    execute.assert_awaited_once()


@pytest.mark.anyio
async def test_action_discovery_returns_retryable_transport_failure(monkeypatch):
    from types import SimpleNamespace

    from revit_model_mcp.revit_channel import SshUnavailableError

    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    host = SimpleNamespace(
        list_revit_instances=AsyncMock(
            side_effect=SshUnavailableError(r"Lost C:\Private\Tower.rvt")
        )
    )
    execute = AsyncMock()
    result = await _send_action(execute, lambda: host, "move")
    assert result["success"] is False
    assert result["command"] == "move"
    assert result["errorCode"] == "transport_unavailable"
    assert result["retryable"] is True
    assert "Private" not in result["error"]
    execute.assert_not_awaited()


def test_set_read_only_is_core_and_locks_without_confirmation():
    import asyncio

    from revit_model_mcp.toolsets import TOOLSETS

    server, execute, _ = action_server()
    tools = {tool.name: tool for tool in asyncio.run(server.list_tools())}
    assert "revit_set_read_only" in TOOLSETS["core"]
    assert tools["revit_set_read_only"].input_schema["required"] == ["enabled"]
    assert set(tools["revit_set_read_only"].input_schema["properties"]) == {
        "enabled",
        "confirm_token",
    }
    result = asyncio.run(server.call_tool("revit_set_read_only", {"enabled": True}))
    assert result.structured_content["success"] is True
    job = execute.await_args.args[0]
    assert job.command == "set-read-only"
    assert job.payload["enabled"] is True
    assert job.payload["confirmToken"] is None


def test_set_read_only_unlock_forwards_confirmation_and_summary():
    import asyncio

    server, execute, _ = action_server()
    preview = {
        "success": True,
        "data": {
            "needsConfirmation": True,
            "confirmationText": "Turn off read-only for all Revit versions of this Windows user on this PC? The assistant will be able to change models.",
            "confirmToken": "workstation-token",
            "summary": "Needs confirmation to turn off read-only.",
        },
    }
    execute.return_value = preview
    result = asyncio.run(server.call_tool("revit_set_read_only", {"enabled": False}))
    assert result.structured_content == preview
    assert execute.await_args.args[0].payload["confirmToken"] is None
    execute.return_value = {
        "success": True,
        "data": {"summary": "Read-only turned off for this Windows user."},
    }
    result = asyncio.run(
        server.call_tool(
            "revit_set_read_only", {"enabled": False, "confirm_token": "workstation-token"}
        )
    )
    assert execute.await_args.args[0].payload["confirmToken"] == "workstation-token"
    assert execute.await_args.args[0].payload["enabled"] is False
    assert (
        result.structured_content["data"]["summary"]
        == "Read-only turned off for this Windows user."
    )


@pytest.mark.parametrize("enabled", [True, False])
def test_set_read_only_preserves_workstation_policy_refusal(enabled):
    import asyncio

    server, execute, _ = action_server()
    refused = {
        "success": False,
        "command": "set-read-only",
        "errorCode": "policy_blocked",
        "error": "Read-only is enforced by workstation policy; ask your administrator.",
    }
    execute.return_value = refused
    result = asyncio.run(server.call_tool("revit_set_read_only", {"enabled": enabled}))
    assert result.structured_content == refused


def test_set_read_only_uses_one_instance_for_the_shared_workstation_lock():
    import asyncio

    server, execute, host = action_server()
    host.list_revit_instances.return_value = [{"processId": 100}, {"processId": 42}]
    asyncio.run(server.call_tool("revit_set_read_only", {"enabled": True}))
    assert execute.await_args.args[0].payload["targetProcessId"] == 42


@pytest.mark.parametrize(
    ("tool", "arguments", "command"),
    [
        (
            "revit_save_tool",
            {
                "name": "my_tool",
                "description": "Count",
                "parameters": {"type": "object"},
                "code": "return 1;",
            },
            "save-tool",
        ),
        ("revit_run_tool", {"name": "my_tool", "args": {"count": 2}}, "run-tool"),
    ],
)
@pytest.mark.parametrize(
    "selectors",
    [{}, {"document": "Depot"}, {"process_id": 84}, {"targetDocument": "Depot", "processId": 84}],
)
def test_my_tools_confirmation_round_trip(tool, arguments, command, selectors):
    import asyncio

    if tool == "revit_save_tool" and selectors:
        selectors = {"processId": 84} if "processId" in selectors else {"process_id": 84}
    if tool == "revit_run_tool" and selectors.get("document"):
        selectors = {**selectors, "process_id": 84}

    server, execute, host = action_server()
    host.list_revit_instances.return_value = (
        [{"processId": 42, "documentTitle": "Tower"}, {"processId": 84, "documentTitle": "Depot"}]
        if selectors
        else [{"processId": 42}]
    )
    arguments = {**arguments, **selectors}
    execute.side_effect = [
        {
            "success": True,
            "data": {
                "needsConfirmation": True,
                "confirmToken": "review-token",
                "summary": "Review",
                "tool": {"revision": "a" * 64, "code": "return 1;"},
            },
        },
        {"success": True, "data": {"summary": "Done"}},
    ]
    first = asyncio.run(server.call_tool(tool, arguments))
    assert "review-token" in str(first)
    assert execute.await_args.args[0].command == command
    preview = execute.await_args.args[0].payload.copy()
    assert preview["confirmToken"] is None
    assert preview["targetProcessId"] == (84 if selectors else 42)
    if "document" in selectors or "targetDocument" in selectors:
        assert preview["targetDocument"] == "Depot"
    asyncio.run(server.call_tool(tool, {**arguments, "confirm_token": "review-token"}))
    confirmed = execute.await_args.args[0].payload.copy()
    assert confirmed.pop("confirmToken") == "review-token"
    preview.pop("confirmToken")
    assert confirmed == preview
    assert execute.await_count == 2


@pytest.mark.parametrize(
    ("tool", "arguments"),
    [
        ("revit_list_tools", {}),
        ("revit_get_tool", {"name": "my_tool"}),
        ("revit_delete_tool", {"name": "my_tool"}),
    ],
)
def test_my_tools_catalog_routes_without_model_target(tool, arguments):
    import asyncio

    server, execute, host = action_server()
    host.list_revit_instances.return_value = [{"processId": 84}, {"processId": 42}]
    result = asyncio.run(server.call_tool(tool, arguments))
    assert result.structured_content["success"] is True
    assert execute.await_args.args[0].payload["targetProcessId"] == 42
    assert "targetDocument" not in execute.await_args.args[0].payload


@pytest.mark.parametrize("issuing_process_available", [True, False])
def test_delete_tool_confirmation_stays_on_issuing_process(issuing_process_available):
    import asyncio

    server, execute, host = action_server()
    host.list_revit_instances.return_value = [{"processId": 84}, {"processId": 42}]
    execute.return_value = {
        "success": True,
        "data": {"needsConfirmation": True, "confirmToken": "delete-token"},
    }
    first = asyncio.run(server.call_tool("revit_delete_tool", {"name": "my_tool"}))
    assert first.structured_content["data"]["confirmToken"] == "delete-token"
    preview = execute.await_args.args[0].payload.copy()
    assert preview["command"] == "delete-tool"
    assert preview["targetProcessId"] == 42
    assert preview.pop("confirmToken") is None
    host.list_revit_instances.return_value = [
        {"processId": 21},
        *([{"processId": 42}] if issuing_process_available else []),
        {"processId": 84},
    ]
    execute.reset_mock()
    execute.return_value = {"success": True, "data": {"summary": "Deleted saved tool my_tool."}}
    confirmation = server.call_tool(
        "revit_delete_tool", {"name": "my_tool", "confirm_token": "delete-token"}
    )
    if not issuing_process_available:
        with pytest.raises(ToolError, match="selected Revit process is absent"):
            asyncio.run(confirmation)
        execute.assert_not_awaited()
        return
    result = asyncio.run(confirmation)
    assert result.structured_content["success"] is True
    confirmed = execute.await_args.args[0].payload.copy()
    assert confirmed.pop("confirmToken") == "delete-token"
    assert confirmed == preview


@pytest.mark.parametrize(
    ("tool", "arguments"),
    [
        (
            "revit_save_tool",
            {
                "name": "my_tool",
                "description": "Count",
                "parameters": {"type": "object"},
                "code": "return 1;",
            },
        ),
        ("revit_run_tool", {"name": "my_tool", "args": {}}),
    ],
)
@pytest.mark.parametrize("selector", [{"document": "Depot"}, {"process_id": 84}])
def test_my_tools_route_to_selected_instance(tool, arguments, selector):
    import asyncio

    if tool == "revit_save_tool":
        selector = {"process_id": 84}
    if tool == "revit_run_tool" and selector.get("document"):
        selector = {**selector, "process_id": 84}

    server, execute, host = action_server()
    host.list_revit_instances.return_value = [
        {"processId": 42, "documentTitle": "Tower"},
        {"processId": 84, "documentTitle": "Depot"},
    ]
    with pytest.raises(ToolError, match="document|process_id"):
        asyncio.run(server.call_tool(tool, arguments))
    execute.assert_not_awaited()
    result = asyncio.run(server.call_tool(tool, {**arguments, **selector}))
    assert result.structured_content["success"] is True
    assert execute.await_args.args[0].payload["targetProcessId"] == 84
    execute.reset_mock()
    with pytest.raises(ToolError):
        asyncio.run(server.call_tool(tool, {**arguments, "process_id": 0}))
    if tool == "revit_run_tool":
        with pytest.raises(ToolError, match="Document 'Tower' is not open in Revit process 84"):
            asyncio.run(
                server.call_tool(tool, {**arguments, "document": "Tower", "process_id": 84})
            )
    execute.assert_not_awaited()


@pytest.mark.parametrize(
    "tool",
    [
        "revit_save_tool",
        "revit_list_tools",
        "revit_get_tool",
        "revit_run_tool",
        "revit_delete_tool",
    ],
)
def test_my_tools_follow_execute_code_policy(tool):
    import asyncio

    arguments = {
        "revit_save_tool": {
            "name": "my_tool",
            "description": "Count",
            "parameters": {"type": "object"},
            "code": "return 1;",
        },
        "revit_list_tools": {},
        "revit_get_tool": {"name": "my_tool"},
        "revit_run_tool": {"name": "my_tool", "args": {}},
        "revit_delete_tool": {"name": "my_tool"},
    }[tool]
    server, execute, host = action_server()
    for policy in [{"ExecuteCode": "off"}, {"ToolDeny": ["revit_execute_code"]}]:
        with patch("revit_model_mcp.policy.load_policy", return_value=policy):
            result = asyncio.run(server.call_tool(tool, arguments))
        assert "Blocked by organization policy" in str(result)
    execute.assert_not_awaited()
    host.list_revit_instances.assert_not_awaited()


def test_my_tools_read_only_and_discovery_annotations():
    import asyncio

    server, execute, _ = action_server()
    with patch("revit_model_mcp.policy.load_policy", return_value={"ReadOnly": True}):
        for tool, arguments in [
            ("revit_run_tool", {"name": "my_tool", "args": {}, "dry_run": True}),
            (
                "revit_save_tool",
                {
                    "name": "my_tool",
                    "description": "Count",
                    "parameters": {"type": "object"},
                    "code": "return 1;",
                },
            ),
            ("revit_delete_tool", {"name": "my_tool"}),
        ]:
            result = asyncio.run(server.call_tool(tool, arguments))
            assert "policy_blocked" in str(result)
        execute.assert_not_awaited()
        asyncio.run(server.call_tool("revit_list_tools", {}))
        asyncio.run(server.call_tool("revit_get_tool", {"name": "my_tool"}))
    assert execute.await_count == 2
    tools = {tool.name: tool for tool in asyncio.run(server.list_tools())}
    for name in ["revit_save_tool", "revit_run_tool"]:
        properties = tools[name].input_schema["properties"]
        assert "process_id" in properties
        assert properties["process_id"]["default"] is None
        assert properties["process_id"]["anyOf"] == [
            {"exclusiveMinimum": 0, "type": "integer"},
            {"type": "null"},
        ]
    assert "document" in tools["revit_run_tool"].input_schema["properties"]
    assert "document" not in tools["revit_save_tool"].input_schema["properties"]
    for name in ["revit_list_tools", "revit_get_tool", "revit_delete_tool"]:
        assert not {"document", "process_id"} & tools[name].input_schema["properties"].keys()
    for name in ["revit_list_tools", "revit_get_tool"]:
        assert tools[name].annotations.read_only_hint is True
        assert tools[name].annotations.destructive_hint is False
    for name in ["revit_save_tool", "revit_run_tool", "revit_test_tool", "revit_delete_tool"]:
        assert tools[name].annotations.read_only_hint is False
        assert "confirm_token" in tools[name].input_schema["properties"]
    assert (
        tools["revit_save_tool"].input_schema["properties"]["name"]["pattern"]
        == "^[a-z][a-z0-9_]{2,47}$"
    )


def test_my_tools_maps_typed_args_and_enforces_utf8_source_limit():
    import asyncio

    server, execute, _ = action_server()
    asyncio.run(
        server.call_tool(
            "revit_run_tool",
            {
                "name": "my_tool",
                "args": {"label": "ok", "count": 2, "size": 1.5, "enabled": True},
                "dry_run": True,
            },
        )
    )
    payload = execute.await_args.args[0].payload
    assert json.loads(payload["toolArgs"]) == {
        "label": "ok",
        "count": 2,
        "size": 1.5,
        "enabled": True,
    }
    assert payload["dryRun"] is True
    execute.reset_mock()
    with pytest.raises(ToolError, match="256 KB"):
        asyncio.run(
            server.call_tool(
                "revit_save_tool",
                {
                    "name": "my_tool",
                    "description": "Count",
                    "parameters": {"type": "object"},
                    "code": "é" * 131073,
                },
            )
        )
    execute.assert_not_awaited()


@pytest.mark.parametrize("command", ["get-tool", "save-tool", "list-tools"])
def test_my_tools_redaction_preserves_definition_previews(command):
    definition = {
        "code": r'return @"\\server\share\file.txt";',
        "description": r"Review C:\Private\file.txt",
        "parameters": json.dumps({"description": r"C:\Private\file.txt"}),
    }
    data = {"tools": [definition]} if command == "list-tools" else {"tool": definition}
    response = {
        "command": command,
        "data": {**data, "summary": r"Model C:\Private\Model.rvt"},
        "progress": {"currentPath": r"C:\Private\Model.rvt"},
        "returnValue": {"tool": {"path": r"C:\Private\Model.rvt"}},
    }
    with patch.dict(os.environ, {"REVIT_MCP_REDACT_PATHS": "1"}):
        redacted = redact_model_paths(response)
    assert redacted["data"] == {**data, "summary": "Model Model.rvt"}
    assert redacted["progress"]["currentPath"] == "Model.rvt"
    assert redacted["returnValue"]["tool"]["path"] == "Model.rvt"


@pytest.mark.parametrize("dry_run", [True, False])
def test_my_tools_first_session_challenge_is_forwarded_for_read_and_dry_run(dry_run):
    import asyncio

    server, execute, _ = action_server()
    challenge = {
        "success": True,
        "data": {
            "needsConfirmation": True,
            "confirmToken": "session-review",
            "confirmationText": "Run count_tool, mode read, revision abc, saved today. Validated args: {}",
        },
    }
    execute.side_effect = [challenge, {"success": True, "data": {"returnValue": 2}}]
    arguments = {"name": "count_tool", "args": {}, "dry_run": dry_run}
    first = asyncio.run(server.call_tool("revit_run_tool", arguments))
    assert "session-review" in str(first)
    asyncio.run(
        server.call_tool("revit_run_tool", {**arguments, "confirm_token": "session-review"})
    )
    assert execute.await_args.args[0].payload["confirmToken"] == "session-review"
    assert execute.await_args.args[0].payload["dryRun"] is dry_run


def test_my_tools_invalid_catalog_entries_and_delete_are_forwarded():
    import asyncio

    server, execute, _ = action_server()
    execute.return_value = {
        "success": True,
        "data": {
            "tools": [{"name": "valid_tool"}],
            "invalid": [{"name": "broken_tool", "reason": "revision not approved"}],
        },
    }
    result = asyncio.run(server.call_tool("revit_list_tools", {}))
    assert "valid_tool" in str(result)
    assert "broken_tool" in str(result)
    assert "revision not approved" in str(result)
    execute.return_value = {"success": True, "data": {"needsConfirmation": True}}
    asyncio.run(server.call_tool("revit_delete_tool", {"name": "broken_tool"}))
    assert execute.await_args.args[0].command == "delete-tool"
    assert execute.await_args.args[0].payload["name"] == "broken_tool"


@pytest.mark.parametrize("tool", ["revit_execute_code", "revit_run_tool"])
@pytest.mark.parametrize("dry_run", [False, True])
def test_group_mode_preserves_transaction_and_confirmation(tool, dry_run):
    import asyncio

    server, execute, _ = action_server()
    arguments = (
        {"code": "return 1;"} if tool == "revit_execute_code" else {"name": "test_tool", "args": {}}
    )
    arguments.update(transaction="group", dry_run=dry_run, confirm_token="reviewed")
    asyncio.run(server.call_tool(tool, arguments))
    payload = execute.await_args.args[0].payload
    assert payload["transaction"] == "group"
    assert payload["dryRun"] is dry_run
    assert payload["confirmToken"] == "reviewed"


@pytest.mark.parametrize("tool", ["revit_execute_code", "revit_run_tool"])
def test_code_rejects_unknown_transaction_mode(tool):
    import asyncio

    server, execute, _ = action_server()
    arguments = (
        {"code": "return 1;"} if tool == "revit_execute_code" else {"name": "test_tool", "args": {}}
    )
    with pytest.raises(ToolError):
        asyncio.run(server.call_tool(tool, {**arguments, "transaction": "invalid"}))
    execute.assert_not_awaited()


@pytest.mark.parametrize("reported_by", ["processId", "responder"])
def test_delete_tool_confirmation_from_revit_jobs_stays_on_issuing_process(
    monkeypatch, reported_by
):
    import asyncio

    from revit_model_mcp import server as revit_server

    token = f"token-{reported_by}"
    process = {"processId": 42} if reported_by == "processId" else {"responder": {"processId": 42}}
    execute = AsyncMock(
        return_value={
            "command": "delete-tool",
            "success": True,
            "data": {"needsConfirmation": True, "confirmToken": token},
            **process,
        }
    )
    host = AsyncMock()
    host.list_revit_instances.return_value = [{"processId": 21}, {"processId": 42}]
    monkeypatch.setattr(revit_server.channel, "execute", execute)
    monkeypatch.setattr(revit_server, "host", host)
    asyncio.run(revit_server.revit_jobs(job_id="a" * 32))
    asyncio.run(
        revit_server.mcp.call_tool("revit_delete_tool", {"name": "my_tool", "confirm_token": token})
    )
    assert execute.await_args.args[0].payload["targetProcessId"] == 42
