from __future__ import annotations

import asyncio
import json
import runpy
from pathlib import Path
from unittest.mock import patch

import pytest

from revit_model_mcp import server as revit_server

REPOSITORY_ROOT = Path(__file__).resolve().parents[2]
SCRIPT = REPOSITORY_ROOT / "build" / "tool_manifest.py"
COMMITTED = REPOSITORY_ROOT / "docs" / "tool-manifest.json"


@pytest.fixture(scope="module")
def generator():
    return runpy.run_path(str(SCRIPT))


@pytest.fixture(scope="module")
def registry():
    return (
        asyncio.run(revit_server.mcp.list_tools()),
        asyncio.run(revit_server.mcp.list_resources()),
        asyncio.run(revit_server.mcp.list_prompts()),
    )


@pytest.fixture(scope="module")
def built(generator, registry):
    return generator["build_manifest"](*registry)


def test_committed_manifest_matches_registry(generator, built):
    assert json.loads(COMMITTED.read_text(encoding="utf-8")) == built, (
        "The tool manifest differs from the server registry. Regenerate with "
        "cd server && uv run python ../build/tool_manifest.py"
    )
    assert COMMITTED.read_text(encoding="utf-8") == generator["render"](built)


def test_managed_manifest(generator, registry, built):
    managed = generator["build_manifest"](*registry, managed=True)
    catalog = [e for e in built["externalEndpoints"] if e["domain"] == "raw.githubusercontent.com"]
    assert [endpoint["component"] for endpoint in catalog] == ["Revit add-in", "Python server"]
    assert managed["externalEndpoints"] == catalog
    assert managed["variant"] == "managed"
    assert list(managed)[:2] == ["schemaVersion", "variant"]
    assert managed["tools"] == built["tools"]
    assert managed["dataHandling"]["updateChecks"] == (
        "None. The managed add-in build never checks for updates, "
        "and the server is started with REVIT_MCP_NO_UPDATE_CHECK=1."
    )
    assert "variant" not in built
    assert "updateChecks" not in built["dataHandling"]


def test_tools_match_bundle_manifest(built):
    bundle = json.loads((REPOSITORY_ROOT / "bundle" / "manifest.json").read_text())
    assert [
        {"name": tool["name"], "description": tool["description"]} for tool in built["tools"]
    ] == bundle["tools"]


def test_policy_tables_reference_registered_tools(generator, registry):
    tools = registry[0]
    names = {tool.name for tool in tools}
    for table in ("CONFIRMATION", "IRREVERSIBLE", "FILE_SYSTEM"):
        assert set(generator[table]) <= names, table
    with_token = {
        tool.name for tool in tools if "confirm_token" in tool.input_schema.get("properties", {})
    }
    assert with_token == set(generator["CONFIRMATION"])


def test_read_only_tools_are_safe(built, registry):
    hints = {tool.name: tool.annotations.read_only_hint for tool in registry[0]}
    for entry in built["tools"]:
        assert (entry["access"] == "read_only") == bool(hints[entry["name"]])
        if entry["access"] == "read_only":
            assert entry["confirmation"]["required"] == "never"
            assert entry["irreversible"] is False
        assert entry["fileSystem"]["access"] in {"none", "read", "write", "read_write"}


def test_batch_status_can_persist_supervisor_state(registry):
    tool = next(tool for tool in registry[0] if tool.name == "revit_batch_status")
    assert tool.annotations.read_only_hint is False
    assert tool.annotations.destructive_hint is False
    assert tool.annotations.idempotent_hint is True
    assert "can record a stopped supervisor" in tool.description


def test_documented_tool_access_counts_match_registry(built):
    tools = built["tools"]
    read_only = sum(tool["access"] == "read_only" for tool in tools)
    modifying = len(tools) - read_only
    assert (len(tools), read_only, modifying) == (97, 39, 58)
    row = f"| Tools | {len(tools)} ({read_only} read-only, {modifying} modifying) |"
    documentation = REPOSITORY_ROOT / "docs" / "mcp-specifications.md"
    assert row in documentation.read_text(encoding="utf-8")


def test_required_manifest_keys(built):
    assert built["schemaVersion"] == "1.0"
    assert isinstance(built["mcpSpecVersion"], str)
    assert built["server"]["transport"] == "stdio"
    for key in ("tools", "resources", "prompts", "externalEndpoints", "apisUsed"):
        assert isinstance(built[key], list) and built[key], key
    assert built["aiServices"] == []
    assert isinstance(built["dataHandling"], dict)
    endpoints = built["externalEndpoints"]
    assert all(endpoint["protocol"] == "https" for endpoint in endpoints)
    keys = [(endpoint["domain"], endpoint["component"]) for endpoint in endpoints]
    assert len(keys) == len(set(keys))


def test_committed_manifest_has_neutral_keys():
    text = COMMITTED.read_text(encoding="utf-8")
    for old in (
        "mcp_manifest_version",
        "app_model",
        "autodesk_apis_used",
        "ai_llm_providers",
        "external_endpoints",
        "data_handling",
        "file_system",
        "network_access",
    ):
        assert old not in text, old


@pytest.mark.parametrize("managed", [False, True])
def test_snake_case_export(generator, built, registry, tmp_path, managed):
    output = tmp_path / "nested" / "export.json"
    argv = ["tool_manifest.py", "--export-snake-case", str(output)]
    if managed:
        argv.append("--managed")
    with patch("sys.argv", argv):
        generator["main"]()
    exported = json.loads(output.read_text(encoding="utf-8"))
    input_schemas = {tool.name: tool.input_schema for tool in registry[0]}
    assert exported["tools"] == [
        {
            "name": tool["name"],
            "description": tool["description"],
            "inputSchema": input_schemas[tool["name"]],
            "annotations": tool["annotations"],
        }
        for tool in built["tools"]
    ]
    assert all(tool["inputSchema"]["type"] == "object" for tool in exported["tools"])
    assert "mcp_manifest_version" in exported
    assert "app_model" in exported
    assert [e["domain"] for e in exported["external_endpoints"]] == (
        ["raw.githubusercontent.com"] * 2
        if managed
        else [e["domain"] for e in built["externalEndpoints"]]
    )


def test_check_mode(generator, tmp_path):
    main = generator["main"]
    output = tmp_path / "manifest.json"

    def run_check() -> int:
        with patch("sys.argv", ["tool_manifest.py", "--check", "--output", str(output)]):
            try:
                main()
            except SystemExit as exit_info:
                return exit_info.code
        return 0

    output.write_text("{}\n", encoding="utf-8")
    assert run_check() == 1
    assert output.read_text(encoding="utf-8") == "{}\n"

    with patch("sys.argv", ["tool_manifest.py", "--output", str(output)]):
        main()
    assert run_check() == 0


def test_managed_output_and_check(generator, tmp_path):
    output = tmp_path / "nested" / "managed.json"
    argv = ["tool_manifest.py", "--managed", "--output", str(output)]
    with patch("sys.argv", argv):
        generator["main"]()
    assert json.loads(output.read_text(encoding="utf-8"))["variant"] == "managed"
    with patch("sys.argv", [*argv, "--check"]):
        generator["main"]()


def test_managed_default_preserves_public_manifest(generator, tmp_path):
    main = generator["main"]
    output = tmp_path / "output" / "tool-manifest-managed.json"
    original = COMMITTED.read_bytes()
    assert generator["MANAGED_MANIFEST_PATH"] == (
        REPOSITORY_ROOT / "output" / "tool-manifest-managed.json"
    )
    with patch.dict(main.__globals__, {"MANAGED_MANIFEST_PATH": output}):
        with patch("sys.argv", ["tool_manifest.py", "--managed"]):
            main()
        assert json.loads(output.read_text(encoding="utf-8"))["variant"] == "managed"
        with patch("sys.argv", ["tool_manifest.py", "--managed", "--check"]):
            main()
    assert COMMITTED.read_bytes() == original


def test_generated_text_is_clean():
    text = COMMITTED.read_text(encoding="utf-8")
    assert "\u2014" not in text
    assert "\u2013" not in text
    assert "\\Users\\" not in text
    assert "/Users/" not in text


def test_resources_and_prompts_have_descriptions(built):
    for section in ("resources", "prompts"):
        assert built[section]
        for entry in built[section]:
            assert entry["description"].strip(), entry


TOOLS_DOC = Path(__file__).resolve().parents[2] / "docs" / "tools.md"


def _reference(generator, built, registry):
    return generator["render_tools_reference"](built, registry[0])


def test_tools_doc_matches_registry(generator, built, registry):
    block = _reference(generator, built, registry)
    doc = TOOLS_DOC.read_text(encoding="utf-8")
    assert generator["splice_tools_doc"](doc, block) == doc, (
        "docs/tools.md differs from the tool registry. Regenerate with "
        "cd server && uv run python ../build/tool_manifest.py --write"
    )
    for tool in built["tools"]:
        assert f"#### `{tool['name']}`" in block


def test_tools_reference_is_deterministic_and_clean(generator, built, registry):
    first = _reference(generator, built, registry)
    assert first == _reference(generator, built, registry)
    assert "\u2014" not in first
    assert "\u2013" not in first


@pytest.mark.parametrize(
    ("text", "expected"),
    [
        ("Read names, e.g. Mark. Then stop.", "Read names, e.g. Mark."),
        ("Read one view, i.e. the active one. Then stop.", "Read one view, i.e. the active one."),
        ("Read   names. Then stop.", "Read names."),
        ("Read names, e.g. Mark", "Read names, e.g. Mark"),
    ],
)
def test_first_sentence_keeps_abbreviations(generator, text, expected):
    assert generator["_first_sentence"](text) == expected


def test_tools_doc_drift_is_detected(generator, built, registry, tmp_path):
    block = _reference(generator, built, registry)
    doc = TOOLS_DOC.read_text(encoding="utf-8")
    drifted = tmp_path / "tools.md"
    drifted.write_text(doc.replace("| `wait_seconds` |", "| `wait_secs` |", 1), encoding="utf-8")
    assert generator["splice_tools_doc"](drifted.read_text(encoding="utf-8"), block) == doc

    manifest = tmp_path / "tool-manifest.json"
    manifest.write_text(generator["render"](built), encoding="utf-8")
    paths = ["--output", str(manifest), "--tools-doc", str(drifted)]
    argv = ["tool_manifest.py", "--check", *paths]
    with patch("sys.argv", argv):
        with pytest.raises(SystemExit) as exit_info:
            generator["main"]()
    assert exit_info.value.code == 1
    with patch("sys.argv", ["tool_manifest.py", "--write", *paths]):
        generator["main"]()
    with patch("sys.argv", argv):
        generator["main"]()


@pytest.mark.parametrize("change", ["nullable", "nested"])
def test_reference_changes_with_details_the_tables_shorten(generator, built, registry, change):
    tools = [tool.model_copy(deep=True) for tool in registry[0]]
    schema = next(
        tool.input_schema for tool in tools if "job_id" in tool.input_schema.get("properties", {})
    )
    before = generator["render_tools_reference"](built, tools)
    target = schema["properties"]["job_id"]
    if change == "nullable":
        target["anyOf"] = [item for item in target["anyOf"] if item.get("type") != "null"]
    else:
        target["anyOf"][0]["properties"] = {"nested": {"type": "integer"}}
    after = generator["render_tools_reference"](built, tools)
    assert after != before
    assert after.split("## Tool arguments")[1] == before.split("## Tool arguments")[1]


def test_reference_shows_literals_and_confirmation_conditions(generator, built, registry):
    block = _reference(generator, built, registry)
    removal = block.split("#### `revit_remove_links`")[1].split("####")[0]
    assert '"*"' in removal
    assert "Confirmation: `always`. Every call except dry_run" in removal


def test_relative_manifest_path_still_checks_the_tools_doc(generator, monkeypatch, capsys):
    monkeypatch.chdir(REPOSITORY_ROOT / "server")
    argv = ["tool_manifest.py", "--check", "--output", "../docs/tool-manifest.json"]
    with (
        patch("sys.argv", argv),
        patch.dict(
            generator["main"].__globals__, splice_tools_doc=lambda doc, block: doc + "stale"
        ),
    ):
        with pytest.raises(SystemExit):
            generator["main"]()
    assert "tools.md is out of date" in capsys.readouterr().err
