from __future__ import annotations

import asyncio
import base64
import json
import logging
import os
import re
import runpy
import subprocess
import sys
import tomllib
import unittest
from datetime import datetime, timezone
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import AsyncMock, patch
from zipfile import ZipFile

import pytest
from mcp import Client, StdioServerParameters
from mcp.client.stdio import stdio_client
from mcp.server.mcpserver.exceptions import ToolError
from test_revit_channel import FakeRemoteHost, instance_status

from revit_model_mcp import package_version, updates
from revit_model_mcp import server as revit_server
from revit_model_mcp.pipe_host import LocalPipeHost
from revit_model_mcp.revit_channel import Job, RevitChannel, parse_response
from revit_model_mcp.ssh_host import SshPowerShellHost

MCP_DIRECTORY = Path(__file__).resolve().parents[1]
REPOSITORY_ROOT = MCP_DIRECTORY.parent
EXPECTED_TOOLS = {
    "revit_api_lookup",
    "revit_api_versions",
    "revit_compile_code",
    "revit_model_audit",
    "revit_issue_register",
    "revit_capture_elements",
    "revit_build_report",
    "revit_audit_report",
    "revit_jobs",
    "revit_model_health",
    "revit_model_snapshot",
    "revit_links_status",
    "revit_shared_coordinates",
    "revit_parameter_fill_check",
    "revit_ping",
    "revit_document_info",
    "revit_documents",
    "revit_ui_state",
    "revit_list_views",
    "revit_list_sheets",
    "revit_view_summary",
    "revit_view_info",
    "revit_export_view",
    "revit_schedule_data",
    "revit_view_elements",
    "revit_element_details",
    "revit_view_warnings",
    "revit_list_catalog",
    "revit_aggregate_elements",
    "revit_query_elements",
    "revit_list_warnings",
    "revit_list_relations",
    "revit_list_instances",
    "revit_family_audit",
    "revit_compare_link_datums",
    "revit_nwc_settings_check",
    "revit_batch_start",
    "revit_batch_status",
    "revit_batch_cancel",
    "revit_export_pack",
    "revit_diff_packs",
    "revit_catalog_packs",
    "revit_batch_fetch",
}
ACTION_TOOL_NAMES = {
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
    "revit_install_pack",
    "revit_remove_pack",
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


def test_schedule_data_maps_paging_to_read_job():
    job = Job.schedule_data("Doors", max_rows=25, offset=10)
    assert job.payload == {"command": "schedule-data", "view": "Doors", "limit": 25, "offset": 10}


def encode_discovery_payload(package):
    return base64.b64encode(json.dumps(package, ensure_ascii=False).encode("utf-8")).decode("ascii")


def test_bundle_tool_description_is_dedented():
    tool_manifest_entry = runpy.run_path(str(REPOSITORY_ROOT / "build" / "bundle_manifest.py"))[
        "tool_manifest_entry"
    ]
    tool = SimpleNamespace(
        name="example",
        description="First line.\n\n    Second line.\n    \n    Third line.",
    )
    assert tool_manifest_entry(tool) == {
        "name": "example",
        "description": "First line.\n\nSecond line.\n\nThird line.",
    }


def test_addressing_is_described_on_the_parameters():
    import asyncio

    tools = {tool.name: tool for tool in asyncio.run(revit_server.mcp.list_tools())}
    for name in ("revit_ui_state", "revit_document_info"):
        properties = tools[name].input_schema["properties"]
        assert "process_id" in properties
        assert "process_id" not in tools[name].description
    document = tools["revit_document_info"].input_schema["properties"]["document"]
    assert "several Revit instances" in document["description"]
    assert "document" not in tools["revit_ui_state"].input_schema["properties"]


def test_bundle_manifest_matches_tool_registry():
    import asyncio

    manifest = json.loads((REPOSITORY_ROOT / "bundle" / "manifest.json").read_text())
    tools = asyncio.run(revit_server.mcp.list_tools())
    tool_manifest_entry = runpy.run_path(str(REPOSITORY_ROOT / "build" / "bundle_manifest.py"))[
        "tool_manifest_entry"
    ]
    expected = [tool_manifest_entry(tool) for tool in tools]
    assert manifest["tools"] == expected, (
        "Bundle tools differ from the server registry. Regenerate with "
        "cd server && uv run python ../build/bundle_manifest.py"
    )


def test_parameter_names_follow_the_contract():
    import asyncio

    tools = asyncio.run(revit_server.mcp.list_tools())
    retired = {"response_timeout_s", "wait_s", "save_to", "saveTo", "dest_dir"}
    for tool in tools:
        properties = set(tool.input_schema.get("properties", {}))
        assert not properties & retired, f"{tool.name} uses a retired parameter name"
    by_name = {tool.name: set(tool.input_schema["properties"]) for tool in tools}
    assert "wait_seconds" in by_name["revit_jobs"]
    assert "output_dir" in by_name["revit_batch_fetch"]
    assert "output_dir" in by_name["revit_export"]
    assert "output_path" in by_name["revit_export_view"]
    assert "timeout_seconds" in by_name["revit_family_audit"]
    assert "timeout_seconds" in by_name["revit_execute_code"]
    assert "revit_run_actions" in by_name
    assert "revit_batch" not in by_name


def test_smithery_bundle_keeps_desktop_contents_and_adds_schemas(tmp_path):
    import asyncio

    source = tmp_path / "desktop"
    source.mkdir()
    manifest = json.loads((REPOSITORY_ROOT / "bundle" / "manifest.json").read_text())
    manifest["version"] = "9.9.9"
    manifest_path = tmp_path / "manifest.json"
    manifest_path.write_text(json.dumps(manifest))
    (source / "manifest.json").write_text(json.dumps(manifest))
    (source / "icon.png").write_bytes(b"icon")
    archive = tmp_path / "smithery.mcpb"

    bundle_manifest = runpy.run_path(str(REPOSITORY_ROOT / "build" / "bundle_manifest.py"))
    generate = bundle_manifest["main"]
    with (
        patch(
            "sys.argv", ["bundle_manifest.py", "--smithery", str(archive), "--from", str(source)]
        ),
        patch.dict(generate.__globals__, {"MANIFEST_PATH": manifest_path}),
    ):
        generate()

    registry = asyncio.run(revit_server.mcp.list_tools())
    with ZipFile(archive) as bundle:
        assert set(bundle.namelist()) == {"manifest.json", "icon.png"}
        assert bundle.read("icon.png") == b"icon"
        published = json.loads(bundle.read("manifest.json"))
    assert published["version"] == "9.9.9"
    assert published["tools"] == [
        {**bundle_manifest["tool_manifest_entry"](tool), "inputSchema": tool.input_schema}
        for tool in registry
    ]


EXPECTED_PARAMETERS = {
    "revit_api_versions": ["query", "from_year", "to_year", "limit", "offset"],
    "revit_compile_code": [
        "code",
        "transaction",
        "include_warnings",
        "target_years",
        "timeout_seconds",
        "document",
    ],
    "revit_api_lookup": [
        "query",
        "kind",
        "limit",
        "offset",
        "include_inherited",
        "include_obsolete",
        "detail",
        "timeout_seconds",
        "document",
    ],
    "revit_model_audit": [
        "rules",
        "rules_inline",
        "compare_with",
        "save",
        "capture_evidence",
        "timeout_seconds",
        "document",
        "snapshots_dir",
        "batch_models",
        "camera_coordinate_base",
    ],
    "revit_audit_report": ["audit", "output", "format"],
    "revit_model_health": ["timeout_seconds", "document", "output_path"],
    "revit_activate_view": ["view", "document", "activate_document", "view_type", "zoom"],
    "revit_model_snapshot": [
        "parameter_rules",
        "timeout_seconds",
        "document",
    ],
    "revit_build_report": ["snapshots_dir", "output_path", "previous_dir", "findings"],
    "revit_ping": ["timeout_seconds", "document"],
    "revit_jobs": [
        "job_id",
        "wait_seconds",
        "timeout_seconds",
        "document",
    ],
    "revit_document_info": ["timeout_seconds", "document"],
    "revit_documents": ["include_linked", "timeout_seconds", "document"],
    "revit_ui_state": [],
    "revit_list_catalog": [
        "section",
        "name_contains",
        "limit",
        "timeout_seconds",
        "document",
        "offset",
    ],
    "revit_aggregate_elements": [
        "group_by",
        "sum_field",
        "categories",
        "family",
        "type_name",
        "level",
        "view",
        "workset",
        "phase",
        "area_scheme",
        "parameter_filters",
        "timeout_seconds",
        "document",
    ],
    "revit_query_elements": [
        "categories",
        "family",
        "type_name",
        "level",
        "view",
        "workset",
        "phase",
        "area_scheme",
        "parameter_filters",
        "fields",
        "offset",
        "limit",
        "sort_field",
        "sort_direction",
        "include_geometry",
        "timeout_seconds",
        "document",
        "link",
        "unique_id",
    ],
    "revit_list_sheets": ["include_unplaced_views", "offset", "limit", "document"],
    "revit_list_views": [
        "view_type",
        "name_contains",
        "timeout_seconds",
        "document",
    ],
    "revit_view_summary": ["view", "timeout_seconds", "document"],
    "revit_view_info": ["view", "timeout_seconds", "document"],
    "revit_issue_register": ["output_path", "project", "issues", "pixel_size", "document"],
    "revit_capture_elements": [
        "element_ids",
        "pixel_size",
        "padding_mm",
        "mode",
        "output_path",
        "document",
        "camera_coordinate_base",
    ],
    "revit_export_view": ["view", "pixel_size", "output_path", "document"],
    "revit_schedule_data": ["schedule", "max_rows", "offset", "document"],
    "revit_view_elements": [
        "view",
        "categories",
        "offset",
        "limit",
        "timeout_seconds",
        "document",
    ],
    "revit_element_details": [
        "element_id",
        "timeout_seconds",
        "document",
        "link",
        "unique_id",
    ],
    "revit_view_warnings": ["view", "timeout_seconds", "document"],
    "revit_list_warnings": [
        "warning_text",
        "include_elements",
        "timeout_seconds",
        "document",
    ],
    "revit_list_relations": [
        "relation",
        "source_id",
        "source_name",
        "timeout_seconds",
        "document",
    ],
    "revit_list_instances": ["document"],
    "revit_family_audit": ["families", "detail", "timeout_seconds", "document"],
    "revit_nwc_settings_check": [
        "settings_xml",
        "timeout_seconds",
        "document",
    ],
}

UNADDRESSED_TOOLS = {
    "revit_api_versions",
    "revit_list_instances",
    "revit_batch_start",
    "revit_batch_status",
    "revit_batch_cancel",
    "revit_batch_fetch",
    "revit_build_report",
    "revit_audit_report",
}
EXPECTED_PARAMETERS = {
    name: parameters if name in UNADDRESSED_TOOLS else [*parameters, "process_id"]
    for name, parameters in EXPECTED_PARAMETERS.items()
}


class RecordingChannel:
    def __init__(self) -> None:
        self.calls = []

    async def execute(self, job, timeout_seconds, pickup_timeout_seconds=300):
        self.calls.append((job, timeout_seconds, pickup_timeout_seconds))
        return {"command": job.command, "payload": job.payload}


class ServerTests(unittest.IsolatedAsyncioTestCase):
    async def test_ping_reports_versions_and_update_state(self) -> None:
        channel = RecordingChannel()
        with (
            patch.object(revit_server, "channel", channel),
            patch.object(
                updates,
                "update_status",
                return_value={"latestKnownVersion": "0.7.0", "updateCheck": "disabled"},
            ),
        ):
            result = await revit_server._execute(Job.ping(), 120, None)
        self.assertEqual(result["serverVersion"], package_version())
        self.assertEqual(result["latestKnownVersion"], "0.7.0")
        self.assertEqual(result["updateCheck"], "disabled")

    async def test_api_lookup_maps_defaults_and_addressing(self) -> None:
        channel = RecordingChannel()
        with patch.object(revit_server, "channel", channel):
            await revit_server.mcp.call_tool("revit_api_lookup", {"query": "Element"})
            await revit_server.mcp.call_tool(
                "revit_api_lookup",
                {
                    "query": "Element.Id",
                    "kind": "member",
                    "limit": 100,
                    "include_inherited": True,
                    "include_obsolete": False,
                    "document": "Background",
                    "process_id": 42,
                    "timeout_seconds": 60,
                },
            )
        job, timeout, _ = channel.calls[0]
        self.assertEqual(job.command, "api-lookup")
        self.assertEqual(
            job.payload,
            {
                "command": "api-lookup",
                "query": "Element",
                "kind": "search",
                "limit": 25,
                "includeInherited": False,
                "includeObsolete": True,
            },
        )
        self.assertEqual(timeout, 120)
        job, timeout, _ = channel.calls[1]
        self.assertEqual(
            job.payload,
            {
                "command": "api-lookup",
                "query": "Element.Id",
                "kind": "member",
                "limit": 100,
                "includeInherited": True,
                "includeObsolete": False,
                "targetDocument": "Background",
                "targetProcessId": 42,
            },
        )
        self.assertEqual(timeout, 60)
        tools = {tool.name: tool for tool in await revit_server.mcp.list_tools()}
        lookup = tools["revit_api_lookup"]
        self.assertTrue(lookup.annotations.read_only_hint)
        self.assertEqual(lookup.title, "Look up Revit API types and members")
        self.assertIn("before writing C# for an unfamiliar type", lookup.description)
        self.assertIn("running Revit's API version only", lookup.description)
        self.assertIn("revit_api_lookup", tools["revit_execute_code"].description)

    async def test_compile_code_maps_arguments_and_is_a_read_tool(self) -> None:
        channel = RecordingChannel()
        with patch.object(revit_server, "channel", channel):
            await revit_server.mcp.call_tool("revit_compile_code", {"code": "return 1;"})
            await revit_server.mcp.call_tool(
                "revit_compile_code",
                {
                    "code": "return 2;",
                    "transaction": "group",
                    "document": "Background",
                    "process_id": 42,
                },
            )
            await revit_server.mcp.call_tool(
                "revit_compile_code", {"code": "return 3;", "include_warnings": False}
            )
            await revit_server.mcp.call_tool(
                "revit_compile_code", {"code": "return 4;", "target_years": [2022, 2026]}
            )
            for arguments in (
                {"code": "return 1;", "target_years": []},
                {"code": "return 1;", "target_years": [2021]},
                {"code": "return 1;", "target_years": [2028]},
                {"code": "return 1;", "target_years": [2024, 2024]},
                {"code": ""},
                {"code": "x" * 200001},
                {"code": "return 1;", "transaction": "bogus"},
            ):
                with self.assertRaises(ToolError):
                    await revit_server.mcp.call_tool("revit_compile_code", arguments)
        self.assertEqual(
            channel.calls[0][0].payload,
            {"command": "compile-code", "code": "return 1;", "transaction": "auto"},
        )
        self.assertEqual(
            channel.calls[1][0].payload,
            {
                "command": "compile-code",
                "code": "return 2;",
                "transaction": "group",
                "targetDocument": "Background",
                "targetProcessId": 42,
            },
        )
        self.assertEqual(
            channel.calls[2][0].payload,
            {
                "command": "compile-code",
                "code": "return 3;",
                "transaction": "auto",
                "includeWarnings": False,
            },
        )
        self.assertEqual(channel.calls[3][0].payload["targetYears"], [2022, 2026])
        self.assertEqual(len(channel.calls), 4)
        tool = {tool.name: tool for tool in await revit_server.mcp.list_tools()}[
            "revit_compile_code"
        ]
        self.assertTrue(tool.annotations.read_only_hint)

    async def test_api_lookup_sends_offset_only_when_paging(self) -> None:
        channel = RecordingChannel()
        with patch.object(revit_server, "channel", channel):
            await revit_server.mcp.call_tool(
                "revit_api_lookup", {"query": "create wall", "offset": 0}
            )
            await revit_server.mcp.call_tool(
                "revit_api_lookup", {"query": "create wall", "limit": 10, "offset": 20}
            )
        self.assertNotIn("offset", channel.calls[0][0].payload)
        self.assertEqual(channel.calls[1][0].payload["offset"], 20)
        self.assertEqual(channel.calls[1][0].payload["limit"], 10)
        for offset in (-1, True, 1.5, "3"):
            with self.assertRaises(ToolError):
                await revit_server.mcp.call_tool(
                    "revit_api_lookup", {"query": "Element", "offset": offset}
                )

    async def test_api_lookup_sends_detail_only_when_set(self) -> None:
        channel = RecordingChannel()
        with patch.object(revit_server, "channel", channel):
            await revit_server.mcp.call_tool("revit_api_lookup", {"query": "Wall", "kind": "type"})
            await revit_server.mcp.call_tool(
                "revit_api_lookup", {"query": "create wall", "detail": "full"}
            )
            with self.assertRaises(ToolError):
                await revit_server.mcp.call_tool(
                    "revit_api_lookup", {"query": "Wall", "detail": "brief"}
                )
        self.assertNotIn("detail", channel.calls[0][0].payload)
        self.assertEqual(channel.calls[1][0].payload["detail"], "full")
        self.assertEqual(len(channel.calls), 2)

    async def test_api_lookup_returns_paging_near_matches_and_gotchas_unchanged(self) -> None:
        data = {
            "types": [],
            "members": [
                {
                    "name": "ReInsert",
                    "gotchas": [
                        {"ruleId": "binding-reinsert", "message": "Check VariesAcrossGroups."}
                    ],
                }
            ],
            "total": 30,
            "offset": 5,
            "limit": 5,
            "nextOffset": 10,
            "nearMatches": [
                {
                    "name": "Wall.Create",
                    "kind": "method",
                    "signature": "public static Wall Create()",
                }
            ],
        }
        channel = RecordingChannel()

        async def execute(job, timeout_seconds, pickup_timeout_seconds=300):
            channel.calls.append((job, timeout_seconds, pickup_timeout_seconds))
            return {"success": True, "command": job.command, "data": data}

        channel.execute = execute
        with patch.object(revit_server, "channel", channel):
            result = await revit_server.mcp.call_tool(
                "revit_api_lookup", {"query": "reinsert binding", "limit": 5, "offset": 5}
            )
        returned = result.structured_content["data"]
        self.assertEqual(returned["nextOffset"], 10)
        self.assertEqual(returned["members"][0]["gotchas"][0]["ruleId"], "binding-reinsert")
        self.assertEqual(returned["nearMatches"][0]["name"], "Wall.Create")

    async def test_api_lookup_rejects_invalid_arguments_before_transport(self) -> None:
        channel = RecordingChannel()
        invalid = [
            {},
            {"query": ""},
            {"query": " "},
            {"query": "x" * 201},
            {"query": "Element", "kind": "unknown"},
            *({"query": "Element", "limit": limit} for limit in (0, 101, True, 1.5)),
            {"query": "Element", "process_id": 0},
        ]
        with patch.object(revit_server, "channel", channel):
            for arguments in invalid:
                with self.subTest(arguments=arguments), self.assertRaises(ToolError):
                    await revit_server.mcp.call_tool("revit_api_lookup", arguments)
        self.assertEqual(channel.calls, [])

    async def test_jobs_tool_lists_without_cancellation(self) -> None:
        channel = RecordingChannel()
        with patch.object(revit_server, "channel", channel):
            await revit_server.mcp.call_tool("revit_jobs", {})
        tools = {tool.name: tool for tool in await revit_server.mcp.list_tools()}
        self.assertNotIn("cancel_job_id", tools["revit_jobs"].input_schema["properties"])
        job, _, _ = channel.calls[0]
        self.assertEqual(job.command, "jobs")
        self.assertEqual(job.payload, {"command": "jobs"})

    async def test_documents_lists_background_models_as_read(self) -> None:
        channel = RecordingChannel()
        with patch.object(revit_server, "channel", channel):
            await revit_server.mcp.call_tool("revit_documents", {})
        job, response_timeout, pickup_timeout = channel.calls[0]
        self.assertEqual(job.command, "documents")
        self.assertEqual(job.payload, {"command": "documents", "includeLinked": False})
        self.assertEqual(response_timeout, 120)
        self.assertEqual(pickup_timeout, 300)

    async def test_documents_include_linked_reaches_channel(self) -> None:
        channel = RecordingChannel()
        with patch.object(revit_server, "channel", channel):
            await revit_server.mcp.call_tool("revit_documents", {"include_linked": True})
        job, _, _ = channel.calls[0]
        self.assertEqual(job.payload, {"command": "documents", "includeLinked": True})

    async def test_ui_state_reads_selected_process(self) -> None:
        channel = RecordingChannel()
        with patch.object(revit_server, "channel", channel):
            await revit_server.mcp.call_tool("revit_ui_state", {"process_id": 84})
        job, _, _ = channel.calls[0]
        self.assertEqual(job.command, "ui-state")
        self.assertEqual(job.payload["command"], "ui-state")
        self.assertEqual(job.payload["targetProcessId"], 84)

    async def test_view_info_maps_view_and_document(self) -> None:
        channel = RecordingChannel()
        with patch.object(revit_server, "channel", channel):
            await revit_server.mcp.call_tool(
                "revit_view_info", {"view": "3D NWC", "document": "Model"}
            )
        job, _, _ = channel.calls[0]
        self.assertEqual(job.command, "view-info")
        self.assertEqual(job.payload["view"], "3D NWC")
        self.assertEqual(job.payload["targetDocument"], "Model")

    async def test_family_audit_is_read_only_and_uses_response_budget(self) -> None:
        channel = RecordingChannel()
        with patch.object(revit_server, "channel", channel):
            await revit_server.mcp.call_tool(
                "revit_family_audit",
                {"families": ["Door"], "timeout_seconds": 600, "document": "Model"},
            )
        job, response_timeout, pickup_timeout = channel.calls[0]
        self.assertEqual(job.command, "family-audit")
        self.assertEqual(job.payload["families"], ["Door"])
        self.assertEqual(job.payload["detail"], "summary")
        self.assertEqual(job.payload["targetDocument"], "Model")
        self.assertEqual(response_timeout, 600)
        self.assertEqual(pickup_timeout, 300)

    async def test_family_audit_full_detail_is_forwarded_and_documented(self) -> None:
        channel = RecordingChannel()
        with patch.object(revit_server, "channel", channel):
            await revit_server.mcp.call_tool("revit_family_audit", {"detail": "full"})
        self.assertEqual(channel.calls[0][0].payload["detail"], "full")
        tool = next(
            tool
            for tool in await revit_server.mcp.list_tools()
            if tool.name == "revit_family_audit"
        )
        self.assertIn('detail="summary"', tool.description)
        self.assertIn('detail="full"', tool.description)

    async def test_nwc_settings_check_routes_as_read(self) -> None:
        channel = RecordingChannel()
        with patch.object(revit_server, "channel", channel):
            await revit_server.mcp.call_tool(
                "revit_nwc_settings_check", {"settings_xml": "C:\\x\\settings.xml"}
            )
        job, _, _ = channel.calls[0]
        self.assertEqual(job.command, "nwc-settings-check")
        self.assertEqual(job.payload["settingsXml"], "C:\\x\\settings.xml")

    def test_server_version_matches_package_metadata(self) -> None:
        self.assertEqual(revit_server.mcp.version, package_version())

    def test_instructions_state_the_confirmation_rule(self) -> None:
        instructions = revit_server.mcp.instructions
        self.assertIn("summary", instructions)
        self.assertIn("confirmation token", instructions)
        self.assertIn("workstation read-only lock", instructions)
        self.assertIn("revit_undo_last", instructions)

    def test_instructions_qualify_preview_undo_and_recovery_contracts(self) -> None:
        instructions = revit_server.mcp.instructions
        self.assertIn("Transactional model edits use one named Revit undo entry", instructions)
        self.assertIn("not covered by that guarantee", instructions)
        self.assertIn("close requires it when saving or discarding changes", instructions)
        self.assertIn("first saved-tool run", instructions)
        self.assertIn("even for read mode or dry_run", instructions)
        self.assertIn("a preview token cannot authorize a commit", instructions)
        self.assertIn("nonzero skippedCount", instructions)
        self.assertIn("recover the original request with revit_jobs", instructions)
        self.assertIn("Progress notifications are not completion evidence", instructions)

    async def test_discovery_qualifies_close_cad_placement_and_schedule_waits(self) -> None:
        tools = {tool.name: tool for tool in await revit_server.mcp.list_tools()}
        self.assertIn(
            "except MCP-opened detached noncentral", tools["revit_close_document"].description
        )
        self.assertIn("other geometry is ignored", tools["revit_link_cad"].description)
        placement = tools["revit_place_views_on_sheet"].description
        self.assertIn("viewport centers", placement)
        self.assertIn("insertion points for schedules", placement)
        self.assertNotIn("timeout_seconds", tools["revit_schedule_data"].input_schema["properties"])

    async def test_stdio_server_starts_and_lists_tools_without_revit(self) -> None:
        parameters = StdioServerParameters(
            command="revit-model-mcp",
            args=[],
            cwd=str(REPOSITORY_ROOT),
            env=dict(os.environ),
        )

        async with Client(stdio_client(parameters), read_timeout_seconds=10) as client:
            result = await client.list_tools()

        tools = {tool.name: tool for tool in result.tools}
        self.assertEqual(set(tools), EXPECTED_TOOLS | ACTION_TOOL_NAMES)
        read_tools = {name: tool for name, tool in tools.items() if name in EXPECTED_TOOLS}
        for tool in read_tools.values():
            self.assertTrue(tool.title)
            self.assertLessEqual(len(tool.title), 40)
            self.assertEqual(tool.annotations.title, tool.title)
            self.assertIs(
                tool.annotations.read_only_hint,
                tool.name
                not in {
                    "revit_capture_elements",
                    "revit_export_pack",
                    "revit_export_view",
                    "revit_model_health",
                    "revit_issue_register",
                    "revit_build_report",
                    "revit_model_audit",
                    "revit_audit_report",
                    "revit_batch_start",
                    "revit_batch_status",
                    "revit_batch_cancel",
                    "revit_batch_fetch",
                },
            )
        self.assertTrue(
            all(
                tool.annotations and isinstance(tool.annotations.read_only_hint, bool)
                for tool in read_tools.values()
            )
        )
        action_tools = {name: tool for name, tool in tools.items() if name in ACTION_TOOL_NAMES}
        session_tools = {
            "revit_list_tools",
            "revit_get_tool",
            "revit_activate_view",
            "revit_activate_document",
            "revit_select",
            "revit_show",
            "revit_isolate",
            "revit_close_views",
        }
        for name, tool in action_tools.items():
            self.assertIs(tool.annotations.read_only_hint, name in session_tools)
            self.assertIs(tool.annotations.destructive_hint, name not in session_tools)
        for name, required in {
            "revit_override_graphics": {"element_ids"},
            "revit_create_view": {"kind"},
            "revit_create_mep_run": {"kind", "points_mm", "level"},
            "revit_link_cad": {"path"},
            "revit_walls_from_cad": {"cad_id", "layers", "level"},
            "revit_duplicate_view": {"view"},
            "revit_apply_view_template": {"views", "template"},
            "revit_create_sheet": {"number", "name"},
            "revit_place_views_on_sheet": {"sheet", "views"},
            "revit_tag_elements": {"view"},
            "revit_create_schedule": {"category", "fields"},
        }.items():
            properties = action_tools[name].input_schema["properties"]
            self.assertTrue(required.issubset(action_tools[name].input_schema["required"]))
            self.assertIn("dry_run", properties)
            self.assertIn("document", properties)
        view_properties = action_tools["revit_create_view"].input_schema["properties"]
        self.assertIn("display_style", view_properties)
        self.assertIn("detail_level", view_properties)
        self.assertEqual(
            action_tools["revit_walls_from_cad"].input_schema["properties"]["max_gap_mm"][
                "default"
            ],
            3000,
        )
        self.assertIn(
            "The active view and model remain unchanged", tools["revit_export_view"].description
        )
        self.assertFalse(
            tools["revit_query_elements"].input_schema["properties"]["include_geometry"]["default"]
        )
        self.assertIn("roomCenterMm", tools["revit_query_elements"].description)
        self.assertIn("roomCenterMm", tools["revit_element_details"].description)
        self.assertEqual(
            tools["revit_view_elements"].input_schema["properties"]["timeout_seconds"]["default"],
            120,
        )
        for name, parameters in EXPECTED_PARAMETERS.items():
            properties = tools[name].input_schema["properties"]
            self.assertEqual(list(properties), parameters)
            self.assertTrue(all(parameter == parameter.lower() for parameter in properties))
            self.assertTrue(tools[name].description.strip())
            if "document" in properties:
                self.assertTrue(properties["document"].get("description"))

    async def test_camel_case_aliases_reach_jobs_without_revit(self) -> None:
        channel = RecordingChannel()
        with patch.object(revit_server, "channel", channel):
            await revit_server.mcp.call_tool(
                "revit_aggregate_elements",
                {"groupBy": ["level"], "sumField": "Area", "areaScheme": "Architecture"},
            )
            await revit_server.mcp.call_tool(
                "revit_aggregate_elements",
                {"group_by": ["level"], "sum_field": "Area", "area_scheme": "Architecture"},
            )
            await revit_server.mcp.call_tool(
                "revit_view_summary", {"viewName": "Level 1 Plan", "document": "Sample Model"}
            )
            await revit_server.mcp.call_tool(
                "revit_export_view",
                {"view": "Level 1 Plan", "pixelSize": 2400, "outputPath": "/tmp/plan.png"},
            )
            await revit_server.mcp.call_tool(
                "revit_list_relations", {"relation": "level-rooms", "sourceName": "Level 1"}
            )
            await revit_server.mcp.call_tool(
                "revit_list_relations", {"relation": "level-rooms", "source_name": "Level 1"}
            )

        (
            camel_aggregate,
            snake_aggregate,
            view_summary,
            export_view,
            camel_relation,
            snake_relation,
        ) = [call[0] for call in channel.calls]
        self.assertEqual(camel_aggregate.payload, snake_aggregate.payload)
        self.assertEqual(camel_aggregate.payload["numericField"], "Area")
        self.assertEqual(view_summary.payload["view"], "Level 1 Plan")
        self.assertEqual(view_summary.payload["targetDocument"], "Sample Model")
        self.assertEqual(export_view.payload["pixelSize"], 2400)
        self.assertEqual(export_view.output_path, "/tmp/plan.png")
        self.assertEqual(camel_relation.payload, snake_relation.payload)
        self.assertEqual(camel_relation.payload["sourceName"], "Level 1")

    async def test_query_geometry_flag_reaches_channel_with_both_aliases(self) -> None:
        channel = RecordingChannel()
        with patch.object(revit_server, "channel", channel):
            for name in ("include_geometry", "includeGeometry"):
                await revit_server.mcp.call_tool("revit_query_elements", {name: True})
                self.assertTrue(channel.calls[-1][0].payload["includeGeometry"])
            await revit_server.mcp.call_tool("revit_query_elements", {})
            self.assertNotIn("includeGeometry", channel.calls[-1][0].payload)

    async def test_link_and_unique_id_reach_read_jobs(self) -> None:
        channel = RecordingChannel()
        with patch.object(revit_server, "channel", channel):
            for link in (42, "MEP.rvt", "*"):
                await revit_server.mcp.call_tool(
                    "revit_query_elements",
                    {"link": link, "unique_id": "external-id", "offset": 2, "limit": 3},
                )
                payload = channel.calls[-1][0].payload
                self.assertEqual(payload["link"], str(link))
                self.assertEqual(payload["uniqueId"], "external-id")
                self.assertEqual((payload["offset"], payload["limit"]), (2, 3))
                await revit_server.mcp.call_tool(
                    "revit_element_details", {"link": link, "uniqueId": "external-id"}
                )
                self.assertEqual(channel.calls[-1][0].payload["uniqueId"], "external-id")
                self.assertEqual(channel.calls[-1][0].payload["link"], str(link))
            await revit_server.mcp.call_tool("revit_element_details", {"element_id": 7})
            self.assertNotIn("link", channel.calls[-1][0].payload)

    async def test_list_instances_reads_processes_without_channel(self) -> None:
        class RecordingHost:
            async def list_revit_instances(self, document):
                self.document = document
                return [{"processId": 42, "documentName": "SampleModel"}]

        host = RecordingHost()
        with patch.object(revit_server, "host", host):
            result = await revit_server.mcp.call_tool(
                "revit_list_instances", {"document": "Sample Model"}
            )

        self.assertEqual(host.document, "Sample Model")
        content = result.structured_content
        self.assertEqual(set(content), {"instances", "skipped", "skippedCount"})
        self.assertEqual(
            content["instances"],
            [{"processId": 42, "documentName": "SampleModel"}],
        )
        self.assertEqual(content["skipped"], [])
        self.assertEqual(content["skippedCount"], 0)

    async def test_list_instances_ignores_stale_instance_file(self) -> None:
        host = SshPowerShellHost()
        host._run = AsyncMock(
            return_value=encode_discovery_payload(
                {
                    "processes": [],
                    "files": [
                        {
                            "name": "instance_42.json",
                            "content": json.dumps(
                                {
                                    "processId": 42,
                                    "revitVersion": "2023",
                                    "documentTitle": "Stale model",
                                    "documentPath": r"C:\Models\Stale.rvt",
                                    "updatedUtc": "2000-01-01T00:00:00Z",
                                }
                            ),
                        }
                    ],
                }
            )
        )

        self.assertEqual(await host.list_revit_instances(), [])

    async def test_list_instances_reads_files_without_window_titles(self) -> None:
        host = SshPowerShellHost()
        host._run = AsyncMock(
            return_value=encode_discovery_payload(
                {
                    "processes": [{"processId": 42, "revitVersion": "2023.1"}],
                    "files": [
                        {
                            "name": "instance_42.json",
                            "content": json.dumps(
                                {
                                    "processId": 42,
                                    "revitVersion": "2023",
                                    "documentTitle": "SampleModel",
                                    "documentPath": r"C:\Models\SampleModel.rvt",
                                    "updatedUtc": datetime.now(timezone.utc).isoformat(),
                                }
                            ),
                        }
                    ],
                }
            )
        )

        result = await host.list_revit_instances("Sample")

        self.assertEqual(result[0]["documentName"], "SampleModel")
        self.assertFalse(result[0]["pluginResponding"])
        script = host._run.await_args.args[0]
        self.assertIn("instance_*.json", script)
        self.assertNotIn("MainWindowTitle", script)

    async def test_list_instances_marks_process_when_plugin_does_not_respond(self) -> None:
        host = SshPowerShellHost()
        host._run = AsyncMock(
            return_value=encode_discovery_payload(
                {
                    "processes": [{"processId": 84, "revitVersion": "2024.2"}],
                    "files": [],
                }
            )
        )

        result = await host.list_revit_instances()

        self.assertEqual(result[0]["documentName"], "")
        self.assertFalse(result[0]["pluginResponding"])

    async def test_package_registers_console_entry_point(self) -> None:
        config = tomllib.loads((MCP_DIRECTORY / "pyproject.toml").read_text())
        self.assertEqual(
            config["project"]["scripts"]["revit-model-mcp"], "revit_model_mcp.server:main"
        )

    def test_bundle_win32_launcher_escapes_version_floor(self) -> None:
        manifest = json.loads((REPOSITORY_ROOT / "bundle/manifest.json").read_text())
        command = manifest["server"]["mcp_config"]["platform_overrides"]["win32"]["args"][1]
        self.assertEqual(command.count("revit-model-mcp^>="), 2)
        self.assertNotIn('"', command)

    def test_host_configuration(self) -> None:
        local = revit_server.create_host("local")
        self.assertIsInstance(local, LocalPipeHost)
        self.assertTrue(local.fallback.local)
        remote = revit_server.create_host("ssh:revit-host")
        self.assertFalse(remote.local)
        self.assertEqual(remote.host, "revit-host")
        for invalid in ["revit-host", "ssh:", "ssh:-option", "ssh:host;command"]:
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                revit_server.create_host(invalid)

    async def test_redaction_covers_tool_and_instance_responses(self) -> None:
        response = {
            "command": "document-info",
            "success": True,
            "responder": {"documentPath": r"C:\Models\Sample.rvt"},
            "data": [{"documentPath": r"\\host\share\Linked.rvt", "localPath": "/tmp/view.png"}],
        }
        instances = [{"documentPath": "C:/Models/Sample.rvt"}]
        with (
            patch.dict(os.environ, {"REVIT_MCP_REDACT_PATHS": "1"}),
            patch.object(revit_server.channel, "execute", AsyncMock(return_value=response)),
            patch.object(
                revit_server.host, "list_revit_instances", AsyncMock(return_value=instances)
            ),
        ):
            result = await revit_server.revit_document_info()
            listed = await revit_server.revit_list_instances()
        self.assertEqual(result["responder"]["documentPath"], "Sample.rvt")
        self.assertEqual(result["data"][0]["documentPath"], "Linked.rvt")
        self.assertEqual(result["data"][0]["localPath"], "/tmp/view.png")
        self.assertEqual(listed["instances"][0]["documentPath"], "Sample.rvt")
        self.assertEqual(response["responder"]["documentPath"], r"C:\Models\Sample.rvt")
        with patch.dict(os.environ, {"REVIT_MCP_REDACT_PATHS": "0"}):
            self.assertEqual(revit_server.redact_model_paths(response), response)

    async def test_list_sheets_maps_arguments_and_document(self) -> None:
        response = {
            "success": True,
            "data": {
                "sheets": [],
                "unplacedViews": [],
                "total": 55,
                "offset": 200,
                "limit": 25,
                "hasMore": False,
                "sheetCount": 55,
            },
        }
        with patch.object(revit_server, "_execute", AsyncMock(return_value=response)) as execute:
            result = await revit_server.revit_list_sheets(False, 200, 25, "Tower")
        job, timeout, document = execute.call_args.args
        self.assertEqual(job.command, "list-sheets")
        self.assertEqual(
            job.payload,
            {"command": "list-sheets", "includeUnplacedViews": False, "offset": 200, "limit": 25},
        )
        self.assertEqual(timeout, revit_server.DEFAULT_TIMEOUT_SECONDS)
        self.assertEqual(document, "Tower")
        self.assertEqual(result, response)
        with patch.object(revit_server, "_execute", AsyncMock(return_value=response)) as execute:
            await revit_server.revit_list_sheets()
        self.assertEqual(
            execute.call_args.args[0].payload,
            {"command": "list-sheets", "includeUnplacedViews": True, "offset": 0, "limit": 200},
        )

    async def test_list_sheets_passes_counts_through_structured_content(self) -> None:
        data = {
            "sheets": [{"id": 1}],
            "unplacedViews": [{"id": 2}],
            "total": 55,
            "offset": 0,
            "limit": 1,
            "hasMore": True,
            "sheetCount": 55,
            "unplacedViewCount": 122,
        }
        response = {
            "command": "list-sheets",
            "success": True,
            "data": data,
            "skipped": [{"what": "unplaced view 3", "reason": "Unavailable"}],
            "skippedCount": 1,
        }
        with patch.object(revit_server.channel, "execute", AsyncMock(return_value=response)):
            result = await revit_server.mcp.call_tool("revit_list_sheets", {"limit": 1})
        self.assertFalse(result.is_error)
        self.assertEqual(result.structured_content["data"], data)
        self.assertEqual(result.structured_content["skippedCount"], 1)

    async def test_list_sheets_documents_count_fields(self) -> None:
        tool = next(
            tool for tool in await revit_server.mcp.list_tools() if tool.name == "revit_list_sheets"
        )
        self.assertIn("sheetCount", tool.description)
        self.assertIn("unplacedViewCount", tool.description)

    async def test_read_diagnostics_survive_tool_response_and_redact_reason(self) -> None:
        response = {
            "command": "links-status",
            "success": True,
            "data": {"rvtLinks": [{"typeId": 10, "error": r"Could not read C:\Models\A.rvt"}]},
            "skipped": [{"what": "RVT link type 10", "reason": r"Could not read C:\Models\A.rvt"}],
            "skippedCount": 101,
        }
        with (
            patch.dict(os.environ, {"REVIT_MCP_REDACT_PATHS": "1"}),
            patch.object(revit_server.channel, "execute", AsyncMock(return_value=response)),
        ):
            result = await revit_server.revit_links_status()
        self.assertEqual(result["skippedCount"], 101)
        self.assertEqual(
            result["skipped"], [{"what": "RVT link type 10", "reason": "Could not read A.rvt"}]
        )
        self.assertEqual(result["data"]["rvtLinks"][0]["error"], "Could not read A.rvt")

    async def test_nested_read_diagnostics_merge_without_double_counting(self) -> None:
        nested = {"what": "closed user worksets", "reason": "Coverage is incomplete."}
        outer = {"what": "reader", "reason": "Unavailable."}
        response = {
            "command": "model-snapshot",
            "success": True,
            "partial": False,
            "data": {"skipped": [nested], "skippedCount": 125},
            "skipped": [nested, outer],
            "skippedCount": 126,
        }
        with patch.object(revit_server.channel, "execute", AsyncMock(return_value=response)):
            result = await revit_server.revit_model_snapshot()
        self.assertEqual(result["skipped"], [nested, outer])
        self.assertEqual(result["skippedCount"], 126)
        self.assertTrue(result["partial"])
        self.assertEqual(result["data"]["skipped"], [nested])

    async def test_family_omissions_reach_envelope(self) -> None:
        response = {
            "command": "family-audit",
            "success": True,
            "data": {
                "families": [
                    {"name": "Unsupported", "status": "skipped", "reason": "In place."},
                    {"name": "Broken", "status": "failed", "reason": "Cannot inspect."},
                ],
                "skipped": [],
                "skippedCount": 0,
            },
            "skipped": [{"what": "family Broken audit", "reason": "Cannot inspect."}],
            "skippedCount": 1,
        }
        with patch.object(revit_server.channel, "execute", AsyncMock(return_value=response)):
            result = await revit_server._execute(Job("family-audit", {}), 60, None)
        self.assertEqual(result["skippedCount"], 2)
        self.assertTrue(result["partial"])
        self.assertIn(
            {"what": "family Unsupported audit", "reason": "In place."}, result["skipped"]
        )

    async def test_nested_diagnostics_keep_bounded_sample_and_full_count(self) -> None:
        details = [{"what": f"scope {index}", "reason": "Unavailable."} for index in range(110)]
        response = {
            "command": "model-snapshot",
            "success": True,
            "data": {"skipped": details, "skippedCount": 125},
        }
        with patch.object(revit_server.channel, "execute", AsyncMock(return_value=response)):
            result = await revit_server.revit_model_snapshot()
        self.assertEqual(len(result["skipped"]), 100)
        self.assertEqual(result["skippedCount"], 125)
        self.assertTrue(result["partial"])

    async def test_complete_read_adds_empty_diagnostics(self) -> None:
        with patch.object(
            revit_server.channel,
            "execute",
            AsyncMock(return_value={"command": "ping", "success": True, "data": "pong"}),
        ):
            result = await revit_server.revit_ping()
        self.assertEqual(result["skipped"], [])
        self.assertEqual(result["skippedCount"], 0)

    async def test_redaction_covers_failed_read_tool_error(self) -> None:
        failure = {
            "command": "document-info",
            "success": False,
            "message": "Could not find file 'C:\\Users\\Owner\\Tower.rvt'.",
        }

        async def failed_execute(*_args):
            return parse_response(json.dumps(failure), "document-info")

        with (
            patch.dict(os.environ, {"REVIT_MCP_REDACT_PATHS": "1"}),
            patch.object(revit_server.channel, "execute", failed_execute),
            self.assertRaises(ToolError) as raised,
        ):
            await revit_server.revit_document_info()

        self.assertEqual(str(raised.exception), "Could not find file 'Tower.rvt'.")

    def test_cli_enables_redaction_and_selects_host(self) -> None:
        with (
            patch("sys.argv", ["revit-model-mcp", "--host", "ssh:revit-host", "--redact-paths"]),
            patch.dict(os.environ, {}, clear=False),
            patch.object(revit_server, "host"),
            patch.object(revit_server, "channel"),
            patch.object(revit_server.mcp, "run") as run,
        ):
            revit_server.main()
            self.assertEqual(revit_server.host.host, "revit-host")
            self.assertEqual(os.environ["REVIT_MCP_REDACT_PATHS"], "1")
            run.assert_called_once_with(transport="stdio")

    def test_cli_version_prints_package_version_without_starting_transport(self) -> None:
        import contextlib
        import io

        from revit_model_mcp import package_version

        output = io.StringIO()
        with (
            patch("sys.argv", [r"C:\server\revit-model-mcp.exe", "--version"]),
            patch.object(revit_server, "create_host") as create_host,
            patch.object(revit_server.mcp, "run") as run,
            contextlib.redirect_stdout(output),
            self.assertRaises(SystemExit) as raised,
        ):
            revit_server.main()
        self.assertEqual(raised.exception.code, 0)
        self.assertEqual(output.getvalue().strip(), f"revit-model-mcp {package_version()}")
        create_host.assert_not_called()
        run.assert_not_called()

    def test_cli_help_reports_environment_without_starting_transport(self) -> None:
        import contextlib
        import io

        output = io.StringIO()
        with (
            patch("sys.argv", ["revit-model-mcp", "--help"]),
            patch.dict(
                os.environ,
                {
                    "REVIT_MCP_HOST": "ssh:revit-host",
                    "REVIT_MCP_CHANNEL_DIR": r"C:\RevitChannel",
                    "REVIT_MCP_REDACT_PATHS": "1",
                },
            ),
            patch.object(revit_server, "create_host") as create_host,
            patch.object(revit_server.mcp, "run") as run,
            contextlib.redirect_stdout(output),
            self.assertRaises(SystemExit) as raised,
        ):
            revit_server.main()
        self.assertEqual(raised.exception.code, 0)
        self.assertIn("host mode: ssh:revit-host", output.getvalue())
        self.assertIn(r"channel dir (Windows): C:\RevitChannel", output.getvalue())
        self.assertIn("redact paths: True", output.getvalue())
        create_host.assert_not_called()
        run.assert_not_called()


if __name__ == "__main__":
    unittest.main()


@pytest.mark.parametrize("default", [False, True])
@pytest.mark.parametrize(
    "value, expected",
    [
        (None, None),
        ("1", True),
        ("0", False),
        ("true", True),
        ("false", False),
        ("yes", True),
        ("no", False),
        ("on", True),
        ("off", False),
        ("  TrUe \t", True),
        (" NO ", False),
    ],
)
def test_env_flag(monkeypatch, default, value, expected):
    monkeypatch.delenv("REVIT_MCP_REDACT_PATHS", raising=False)
    if value is not None:
        monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", value)
    assert revit_server.env_flag("REVIT_MCP_REDACT_PATHS", default) is (
        default if expected is None else expected
    )


@pytest.mark.parametrize("value", ["", "enabled", "2"])
def test_env_flag_rejects_invalid_values(monkeypatch, value):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", value)
    with pytest.raises(ValueError, match="REVIT_MCP_REDACT_PATHS must be"):
        revit_server.env_flag("REVIT_MCP_REDACT_PATHS", False)


def test_redaction_accepts_boolean_string(monkeypatch):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "true")
    assert revit_server.redact_model_paths({"documentPath": r"C:\Models\Model.rvt"}) == {
        "documentPath": "Model.rvt"
    }


@pytest.mark.parametrize(
    ("name", "title"),
    [
        ("revit_export_view", "Save view as PNG"),
        ("revit_export", "Save PDF, DWG, IFC or CSV files"),
        ("revit_export_nwc", "Save NWC file"),
    ],
)
def test_file_saving_tool_titles(name, title):
    import asyncio

    tools = {tool.name: tool for tool in asyncio.run(revit_server.mcp.list_tools())}
    assert tools[name].title == title
    assert tools[name].annotations.title == title


def test_in_process_read_tool_titles():
    import asyncio

    tools = asyncio.run(revit_server.mcp.list_tools())
    reads = {tool.name: tool for tool in tools if tool.name in EXPECTED_TOOLS}
    assert set(reads) == EXPECTED_TOOLS
    for tool in reads.values():
        assert tool.title and len(tool.title) <= 40
        assert tool.annotations.title == tool.title
        assert tool.annotations.read_only_hint is (
            tool.name
            not in {
                "revit_capture_elements",
                "revit_export_pack",
                "revit_export_view",
                "revit_model_health",
                "revit_issue_register",
                "revit_build_report",
                "revit_model_audit",
                "revit_audit_report",
                "revit_batch_start",
                "revit_batch_status",
                "revit_batch_cancel",
                "revit_batch_fetch",
            }
        )


def test_discovery_unions_heartbeats_with_all_running_processes():
    from revit_model_mcp.ssh_host import _parse_instance_package

    now = datetime.now(timezone.utc)
    status = {
        "processId": 42,
        "revitVersion": "2024",
        "documentTitle": "Model A",
        "documentPath": r"C:\Models\Unique.rvt",
        "updatedUtc": now.isoformat(),
        "fileChannelVersion": 2,
        "startedUtc": now.isoformat(),
        "httpPort": None,
    }
    package = {
        "processes": [{"processId": 42}, {"processId": 84}],
        "files": [{"name": "instance_42.json", "content": json.dumps(status)}],
    }
    instances = _parse_instance_package(package, "", now)
    assert [item["processId"] for item in instances] == [42, 84]
    assert all(item["pluginResponding"] is False for item in instances)
    assert instances[0]["startedUtc"] == status["startedUtc"]
    assert instances[0]["httpPort"] is None
    assert _parse_instance_package(package, "unique.rvt", now)[0]["processId"] == 42
    package["processes"] = [{"processId": 84}]
    assert [item["processId"] for item in _parse_instance_package(package, "", now)] == [84]


@pytest.mark.parametrize("mode", ["direct", "legacy", "2026-07-28"])
def test_client_name_comes_from_initialize_context(mode):
    import asyncio
    from types import SimpleNamespace

    from mcp.client._memory import InMemoryTransport
    from mcp.server.mcpserver import Context
    from mcp.types import Implementation

    from revit_model_mcp import package_version
    from revit_model_mcp.revit_channel import JobPickupStatus, RevitChannel

    class Host:
        instance_info = {"addinVersion": package_version(), "commands": ["ping"]}

        async def select_job(self, job):
            return self, job

        async def prepare_job(self, name, content, command):
            self.payload = json.loads(content)
            return set()

        async def wait_until_trigger_is_gone(self, timeout_seconds):
            return JobPickupStatus(True, 0, False, 0)

        async def wait_for_new_response(
            self, command, known_names, timeout_seconds, correlation_id=None
        ):
            return "response_ping.json"

        async def finish_job(self, response_name, cleanup_names, download_artifact, output_path):
            return json.dumps({"command": "ping", "success": True, "data": "pong"}), None

        async def delete_files(self, names):
            pass

    host = Host()
    session = SimpleNamespace(
        client_params=SimpleNamespace(client_info=SimpleNamespace(name="example-client"))
    )
    context = Context(request_context=SimpleNamespace(session=session))

    async def call():
        if mode == "direct":
            await revit_server.mcp.call_tool("revit_ping", {}, context=context)
        else:
            async with Client(
                InMemoryTransport(revit_server.mcp),
                mode=mode,
                client_info=Implementation(name="example-client", version="1.2.3"),
                read_timeout_seconds=10,
            ) as client:
                assert client.protocol_version == (
                    "2025-11-25" if mode == "legacy" else "2026-07-28"
                )
                result = await client.call_tool("revit_ping", {})
                assert not result.is_error

    with patch.object(revit_server, "channel", RevitChannel(host)):
        asyncio.run(call())
    assert host.payload["clientName"] == "example-client"
    assert len(host.payload["clientId"]) == 32


@pytest.mark.anyio
@pytest.mark.parametrize(
    ("tool", "arguments", "text"),
    [
        ("revit_element_details", {"element_id": 0}, "element_id"),
        ("revit_element_details", {"element_id": -1}, "element_id"),
        ("revit_view_elements", {"view": "Plan", "limit": 0}, "limit"),
        ("revit_view_elements", {"view": "Plan", "offset": -1}, "offset"),
        ("revit_query_elements", {"limit": 0}, "limit"),
        ("revit_list_relations", {"relation": "group-elements", "source_id": 0}, "source"),
        (
            "revit_aggregate_elements",
            {"group_by": ["category", "family", "type"]},
            "group_by",
        ),
    ],
)
async def test_invalid_arguments_name_the_bad_argument(tool, arguments, text):
    with pytest.raises(ToolError) as caught:
        await revit_server.mcp.call_tool(tool, arguments)
    assert text in str(caught.value)
    assert str(caught.value) != f"Error executing tool {tool}"


@pytest.mark.anyio
async def test_job_validation_errors_become_tool_errors():
    from revit_model_mcp.revit_channel import RevitChannelError

    @revit_server.addressed_tool
    async def revit_ping() -> dict:
        raise RevitChannelError("bad argument: limit")

    with pytest.raises(ToolError, match="bad argument: limit"):
        await revit_ping()


def test_server_import_does_not_load_workbook_dependencies():
    subprocess.run(
        [
            sys.executable,
            "-c",
            "import sys; import revit_model_mcp.server; "
            "assert 'openpyxl' not in sys.modules; assert 'PIL' not in sys.modules",
        ],
        cwd=MCP_DIRECTORY,
        check=True,
        capture_output=True,
        text=True,
        timeout=30,
    )


@pytest.mark.parametrize(
    "arguments, expected_filter, expected_limit",
    [({}, None, 200), ({"name_contains": "Door", "limit": 12}, "Door", 12)],
)
def test_catalog_filter_and_limit_payload(arguments, expected_filter, expected_limit):
    import asyncio

    execute = AsyncMock(return_value={"success": True})
    with patch.object(revit_server, "_execute", execute):
        asyncio.run(
            revit_server.mcp.call_tool(
                "revit_list_catalog", {"section": "family-types", **arguments}
            )
        )
    assert execute.await_args.args[0].payload == {
        "command": "list-catalog",
        "section": "family-types",
        "nameContains": expected_filter,
        "limit": expected_limit,
    }


@pytest.mark.parametrize("limit", [0, 2001])
def test_catalog_rejects_invalid_limit(limit):
    import asyncio

    execute = AsyncMock()
    with patch.object(revit_server, "_execute", execute), pytest.raises(Exception):
        asyncio.run(
            revit_server.mcp.call_tool("revit_list_catalog", {"section": "levels", "limit": limit})
        )
    execute.assert_not_awaited()


def test_schedule_and_server_output_paths_describe_resolution():
    import asyncio

    tools = {tool.name: tool for tool in asyncio.run(revit_server.mcp.list_tools())}
    schedule = tools["revit_schedule_data"].input_schema["properties"]["schedule"]
    assert "Exact schedule name or decimal Revit view ID." in schedule["description"]
    assert "Use the id when two schedules share a name." in schedule["description"]
    for name in (
        "revit_model_health",
        "revit_capture_elements",
        "revit_export_view",
        "revit_build_report",
        "revit_issue_register",
    ):
        output = tools[name].input_schema["properties"]["output_path"]
        assert "resolved on the machine running this server" in output["description"]


@pytest.mark.anyio
@pytest.mark.parametrize("transport", ["ssh", "pipe", "http"])
async def test_execute_returns_retryable_transport_failure(transport, monkeypatch):
    from revit_model_mcp.http_host import HttpUnavailableError
    from revit_model_mcp.pipe_host import PipeDisconnectedError
    from revit_model_mcp.revit_channel import SshUnavailableError

    error_type = {
        "ssh": SshUnavailableError,
        "pipe": PipeDisconnectedError,
        "http": HttpUnavailableError,
    }[transport]
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    monkeypatch.setattr(
        revit_server.channel,
        "execute",
        AsyncMock(side_effect=error_type(r"Lost C:\Private\Tower.rvt")),
    )
    result = await revit_server._execute(Job.ping(), 120, None)
    assert result["errorCode"] == "transport_unavailable"
    assert result["retryable"] is True
    assert result["success"] is False
    assert result["command"] == "ping"
    assert "Check the workstation or tunnel connection." in result["error"]
    assert "The call did not run" not in result["error"]
    assert "Private" not in result["error"]


@pytest.mark.anyio
async def test_list_instances_returns_retryable_transport_failure(monkeypatch):
    from revit_model_mcp.revit_channel import SshUnavailableError

    monkeypatch.setattr(
        revit_server.host,
        "list_revit_instances",
        AsyncMock(side_effect=SshUnavailableError("tunnel closed")),
    )
    result = await revit_server.revit_list_instances()
    assert result["errorCode"] == "transport_unavailable"
    assert result["retryable"] is True
    assert result["success"] is False
    assert result["command"] == "list-instances"


@pytest.mark.anyio
async def test_addressed_tool_returns_retryable_transport_failure():
    from revit_model_mcp.pipe_host import PipeDisconnectedError

    @revit_server.addressed_tool
    async def revit_ping() -> dict:
        raise PipeDisconnectedError("closed")

    result = await revit_ping(process_id=42)
    assert result["errorCode"] == "transport_unavailable"
    assert result["retryable"] is True
    assert result["command"] == "ping"
    assert revit_server._addressed_process_id.get() is None


@pytest.mark.anyio
async def test_http_not_reachable_is_a_normal_tool_result(monkeypatch):
    import urllib.error

    host = revit_server.HttpHost("http://127.0.0.1:53110")
    monkeypatch.setattr(
        host._opener, "open", unittest.mock.Mock(side_effect=urllib.error.URLError("offline"))
    )
    monkeypatch.setattr(revit_server, "channel", revit_server.RevitChannel(host))
    result = await revit_server.mcp.call_tool("revit_ping", {})
    assert not result.is_error
    assert result.structured_content["errorCode"] == "transport_unavailable"
    assert result.structured_content["retryable"] is True


@pytest.mark.parametrize("arguments", [[], ["--help"]])
def test_bad_environment_host_does_not_crash_import(arguments):
    result = subprocess.run(
        [sys.executable, "-m", "revit_model_mcp.server", *arguments],
        env={**os.environ, "REVIT_MCP_HOST": "bogus://x"},
        capture_output=True,
        text=True,
    )
    assert "Traceback" not in result.stderr
    if arguments:
        assert result.returncode == 0
        assert "host mode: bogus://x" in result.stdout
    else:
        assert result.returncode == 2
        assert "REVIT_MCP_HOST must be" in result.stderr


def test_cli_invalid_host_exits_with_configuration_message(monkeypatch, capsys):
    monkeypatch.setattr(sys, "argv", ["revit-model-mcp", "--host", "bogus://x"])
    with patch.object(revit_server.mcp, "run") as run, pytest.raises(SystemExit) as raised:
        revit_server.main()
    assert raised.value.code == 2
    assert "REVIT_MCP_HOST must be" in capsys.readouterr().err
    run.assert_not_called()


@pytest.mark.parametrize(
    "failure", [RuntimeError("stdio failed\nsecond line"), KeyboardInterrupt()]
)
def test_cli_handles_run_failure(failure, monkeypatch, capsys):
    monkeypatch.setattr(sys, "argv", ["revit-model-mcp"])
    monkeypatch.setenv("REVIT_MCP_HOST", "local")
    with (
        patch.object(revit_server, "host"),
        patch.object(revit_server, "channel"),
        patch.object(updates, "check_for_updates"),
        patch.object(revit_server.mcp, "run", side_effect=failure) as run,
    ):
        if isinstance(failure, KeyboardInterrupt):
            assert revit_server.main() is None
            assert capsys.readouterr().err == ""
        else:
            with pytest.raises(RuntimeError) as raised:
                revit_server.main()
            assert raised.value is failure
            assert (
                capsys.readouterr().err
                == "revit-model-mcp: RuntimeError: stdio failed second line\n"
            )
        run.assert_called_once_with(transport="stdio")


def test_legacy_read_only_variable_warns_once_without_parsing(monkeypatch, capsys):
    monkeypatch.setenv("REVIT_MCP_READ_ONLY", "invalid-legacy-value")
    monkeypatch.setattr("sys.argv", ["revit-model-mcp", "--version"])
    with pytest.raises(SystemExit) as stopped:
        revit_server.main()
    assert stopped.value.code == 0
    assert capsys.readouterr().err.splitlines() == [
        "REVIT_MCP_READ_ONLY is no longer used; use the workstation read-only lock "
        "(revit_set_read_only or the Model MCP ribbon)."
    ]


@pytest.mark.parametrize(
    "source,set_by", [("user", "ribbon"), ("user", "chat"), ("user", "file"), ("policy", None)]
)
def test_ping_preserves_workstation_lock_fields(source, set_by):
    import asyncio

    state = {
        "enabled": True,
        "source": source,
        "setBy": set_by,
        "setAtUtc": "2026-10-22T12:00:00Z" if set_by else None,
    }
    with patch.object(
        revit_server.channel,
        "execute",
        AsyncMock(return_value={"success": True, "data": "pong", "readOnly": state}),
    ):
        result = asyncio.run(revit_server.revit_ping())
    assert result["readOnly"] == state


def test_manifests_do_not_offer_the_removed_server_read_only_setting():
    bundle = json.loads((REPOSITORY_ROOT / "bundle" / "manifest.json").read_text())
    assert revit_server.LEGACY_READ_ONLY_VARIABLE not in bundle["user_config"]
    assert revit_server.LEGACY_READ_ONLY_VARIABLE not in bundle["server"]["mcp_config"]["env"]
    registry = json.loads((MCP_DIRECTORY / "server.json").read_text())
    for package in registry["packages"]:
        assert revit_server.LEGACY_READ_ONLY_VARIABLE not in {
            variable["name"] for variable in package["environmentVariables"]
        }


def test_registry_description_fits_the_registry_limit():
    registry = json.loads((MCP_DIRECTORY / "server.json").read_text())
    assert len(registry["description"]) <= 100


@pytest.fixture
def addressed_server(monkeypatch, tmp_path):
    instances = [
        instance_status(
            process_id,
            title,
            documents=[{"title": title, "path": rf"C:\Models\{title}.rvt", "isActive": True}],
            commands=["list-warnings", "activate-view", "save-document", "close-document"],
        )
        for process_id, title in ((42, "Structural"), (84, "Architectural"))
    ]
    remote = FakeRemoteHost()
    remote._handshake = AsyncMock()
    host = SshPowerShellHost("test-host")

    def for_instance(instance):
        remote.instance_info = instance
        return remote

    monkeypatch.setattr(host, "_discover_instances", AsyncMock(return_value=instances))
    monkeypatch.setattr(host, "_for_instance", for_instance)
    monkeypatch.setattr(revit_server, "host", host)
    monkeypatch.setattr(revit_server, "channel", RevitChannel(host))
    monkeypatch.setattr(
        "revit_model_mcp.revit_channel._request_journal_directory", lambda: tmp_path
    )
    return instances, remote


@pytest.mark.parametrize(
    ("command", "arguments"),
    [("list-warnings", {}), ("activate-view", {"view": "Level 1"})],
)
@pytest.mark.parametrize("selector", ["active", "  AcTiVe  "])
@pytest.mark.parametrize("process_id", [None, 84])
def test_active_selector_matches_omission(
    addressed_server, command, arguments, selector, process_id
):
    instances, remote = addressed_server
    if process_id is None:
        del instances[1:]
    else:
        arguments = {**arguments, "process_id": process_id}
    selected = instances[-1]
    remote.response_content = json.dumps(
        {
            "command": command,
            "success": True,
            "data": {},
        }
    )

    async def call():
        tool = f"revit_{command.replace('-', '_')}"
        omitted = await revit_server.mcp.call_tool(tool, arguments)
        omitted_payload = json.loads(remote.written_content)
        active = await revit_server.mcp.call_tool(tool, {**arguments, "document": selector})
        assert active.structured_content == omitted.structured_content
        payload = json.loads(remote.written_content)
        assert payload["targetProcessId"] == selected["processId"]
        assert "targetDocument" not in payload
        assert payload["targetProcessId"] == omitted_payload["targetProcessId"]
        assert "targetDocument" not in omitted_payload

    asyncio.run(call())


@pytest.mark.parametrize(
    ("title", "path"), [("active", ""), ("Annex", r"C:\Models\Campus Active Annex.rvt")]
)
def test_literal_active_document_wins_in_background(addressed_server, title, path):
    instances, remote = addressed_server
    instances[1]["documents"].append({"title": title, "path": path, "isActive": False})
    remote.response_content = json.dumps(
        {
            "command": "list-warnings",
            "success": True,
            "data": {},
        }
    )

    asyncio.run(revit_server.mcp.call_tool("revit_list_warnings", {"document": "  ACTIVE "}))
    payload = json.loads(remote.written_content)
    assert payload["targetProcessId"] == 84
    assert payload["targetDocument"] == "ACTIVE"


@pytest.mark.parametrize(
    ("tool", "arguments", "message"),
    [
        ("revit_list_warnings", {}, "Pass document"),
        ("revit_activate_view", {"view": "Level 1"}, "requires an exact document ID"),
    ],
)
def test_active_selector_does_not_choose_between_processes(
    addressed_server, tool, arguments, message
):
    _, remote = addressed_server

    async def call():
        with pytest.raises(ToolError, match=message) as omitted:
            await revit_server.mcp.call_tool(tool, arguments)
        with pytest.raises(ToolError, match=message) as active:
            await revit_server.mcp.call_tool(tool, {**arguments, "document": "active"})
        assert str(active.value) == str(omitted.value)

    asyncio.run(call())
    assert remote.written_content is None


@pytest.mark.parametrize(
    ("tool", "arguments"),
    [
        ("revit_execute_code", {"code": "return 1;"}),
        ("revit_activate_view", {"view": "Level 1"}),
        ("revit_list_warnings", {}),
    ],
)
def test_several_instances_message_is_true_for_every_tool(addressed_server, tool, arguments):
    async def call():
        with pytest.raises(ToolError) as error:
            await revit_server.mcp.call_tool(tool, arguments)
        message = str(error.value)
        assert "Several Revit instances are running" in message
        assert "document" in message
        assert "or process_id, whichever this tool has" in message

    asyncio.run(call())


def test_unmatched_document_other_than_active_keeps_existing_error(addressed_server):
    instances, remote = addressed_server
    del instances[1:]
    with pytest.raises(
        ToolError, match="Document 'active project' is not open in Revit process 42"
    ):
        asyncio.run(
            revit_server.mcp.call_tool("revit_list_warnings", {"document": "active project"})
        )
    assert remote.written_content is None


def test_active_selector_preserves_instance_filtering(addressed_server):
    instances, _ = addressed_server

    async def call():
        omitted = await revit_server.mcp.call_tool("revit_list_instances", {})
        unmatched = await revit_server.mcp.call_tool("revit_list_instances", {"document": "active"})
        assert unmatched.structured_content == omitted.structured_content

        instances[1]["documents"].append({"title": "active", "isActive": False})
        matched = await revit_server.mcp.call_tool("revit_list_instances", {"document": "active"})
        assert [item["processId"] for item in matched.structured_content["instances"]] == [84]

    asyncio.run(call())


@pytest.mark.parametrize("command", ["save-document", "close-document"])
@pytest.mark.parametrize(
    ("document", "matches", "error"),
    [
        (" AcTiVe ", False, "document is required."),
        (None, False, "document is required."),
        ("active", True, "document is required."),
        ("active", False, "read-only mode"),
    ],
)
def test_required_document_error_on_file_channel(
    addressed_server, command, document, matches, error
):
    instances, remote = addressed_server
    del instances[1:]
    if matches:
        instances[0]["documents"].append({"title": "active", "isActive": False})
    remote.response_content = json.dumps(
        {"command": command, "success": False, "error": error, "message": error}
    )
    expected = error
    if not matches and document and error == "document is required.":
        expected = (
            'This tool requires an exact document. "active" is accepted only when document may be '
            "omitted. Call revit_documents and pass the document ID."
        )

    async def call():
        if document is None:
            # The public schema rejects empty input before the add-in can refuse it.
            return await revit_server.channel.execute(Job(command, {"command": command}))
        tool = f"revit_{command.replace('-', '_')}"
        result = await revit_server.mcp.call_tool(tool, {"document": document})
        return result.structured_content

    result = asyncio.run(call())
    assert result["error"] == result["message"] == expected
    assert json.loads(remote.written_content).get("targetDocument") == (
        document if matches else None
    )


def test_server_log_lines_have_time_and_no_folders():
    script = (
        "import logging; from revit_model_mcp import server; server._configure_logging(); "
        "logging.getLogger('demo').warning('Cannot open %s', r'C:\\Clients\\Tower.rvt')"
    )
    environment = {**os.environ, "REVIT_MCP_REDACT_PATHS": "1"}
    result = subprocess.run(
        [sys.executable, "-c", script], env=environment, capture_output=True, text=True, check=True
    )
    lines = [line for line in result.stderr.splitlines() if "demo" in line]
    assert len(lines) == 1
    assert re.fullmatch(
        r"\d{4}-\d\d-\d\d \d\d:\d\d:\d\d,\d{3} \[WARNING\] demo: Cannot open Tower\.rvt", lines[0]
    )


def test_server_log_hides_folders_before_it_cuts_a_long_line(monkeypatch):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    message = "x" * 4080 + r" C:\Clients\Tower.rvt"
    record = logging.LogRecord("demo", logging.WARNING, "", 0, message, None, None)
    line = revit_server._LogFormatter("%(message)s").format(record)
    assert len(line) <= 4096
    assert "Clients" not in line
