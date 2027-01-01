from __future__ import annotations

import asyncio
import json
import os
import runpy
import shutil
import subprocess
import sys
from pathlib import Path

import pytest

from revit_model_mcp.server import mcp

ROOT = Path(__file__).resolve().parents[2]
CHECK = runpy.run_path(str(ROOT / "build/store_check.py"))
GENERATOR = runpy.run_path(str(ROOT / "build/tool_manifest.py"))


def registry():
    tools = asyncio.run(mcp.list_tools())
    return tools, [
        {
            "name": tool.name,
            "description": tool.description,
            "inputSchema": tool.input_schema,
            "annotations": tool.annotations.model_dump(by_alias=True, exclude_none=True),
        }
        for tool in tools
    ]


def stage_store(folder):
    package = folder / "revit_model_mcp"
    shutil.copytree(
        ROOT / "server/revit_model_mcp", package, ignore=shutil.ignore_patterns("__pycache__")
    )
    init = package / "__init__.py"
    init.write_text(init.read_text().replace('CHANNEL = "github"', 'CHANNEL = "store"'))
    for module in CHECK["STORE_EXCLUDED_MODULES"]:
        (package / f"{module}.py").unlink()
    return folder


def run_store(folder, *arguments):
    return subprocess.run(
        [sys.executable, *arguments],
        cwd=folder,
        env={**os.environ, "PYTHONPATH": str(folder)},
        capture_output=True,
        text=True,
        check=True,
        timeout=30,
    ).stdout


@pytest.fixture(scope="module")
def store_export(tmp_path_factory):
    """The exported store manifest as text, and the tools the staged store server reports."""
    folder = tmp_path_factory.mktemp("store")
    output = folder / "store.mcp-manifest.json"
    subprocess.run(
        [
            sys.executable,
            str(ROOT / "build/tool_manifest.py"),
            "--store",
            "--export-snake-case",
            str(output),
        ],
        cwd=ROOT / "server",
        capture_output=True,
        check=True,
        timeout=60,
    )
    stage_store(folder)
    live = json.loads(run_store(folder, "-m", "revit_model_mcp.server", "--tool-manifest"))
    return output.read_text(encoding="utf-8"), live["tools"]


def test_store_manifest_and_annotations(store_export):
    exported, live = json.loads(store_export[0]), store_export[1]
    assert len(exported["tools"]) == 96
    assert sum(tool["annotations"]["readOnlyHint"] for tool in exported["tools"]) == 38
    assert exported["external_endpoints"] == []
    assert CHECK["check_manifest"](exported, live) == []
    for tool in live:
        if tool["name"] in CHECK["FILE_WRITERS"]:
            assert tool["annotations"]["readOnlyHint"] is False
            assert tool["annotations"]["idempotentHint"] is False


@pytest.mark.parametrize("failure", ["missing", "read_only", "registry", "schema", "transports"])
def test_manifest_failures(failure, store_export):
    exported, live = json.loads(store_export[0]), store_export[1]
    tool = next(tool for tool in exported["tools"] if tool["name"] == "revit_export_view")
    if failure == "missing":
        del tool["annotations"]
    elif failure == "read_only":
        tool["annotations"]["readOnlyHint"] = True
    elif failure == "registry":
        exported["tools"].pop()
    elif failure == "schema":
        tool["inputSchema"] = {}
    else:
        del exported["server"]["transports"]
    assert CHECK["check_manifest"](exported, live)


@pytest.mark.parametrize("leak", ["revit_catalog_packs", "catalog_pack_id"])
def test_manifest_with_the_online_catalog_is_refused(leak, store_export):
    exported, live = json.loads(store_export[0]), store_export[1]
    if leak == "revit_catalog_packs":
        extra = {**live[0], "name": leak}
        exported["tools"].append(extra)
        live = [*live, extra]
    else:
        tool = next(tool for tool in exported["tools"] if tool["name"] == "revit_install_pack")
        tool["inputSchema"]["properties"][leak] = {"type": "string"}
        live = exported["tools"]
    assert CHECK["check_manifest"](exported, live) == [
        f"Manifest offers the online pack catalog: {leak}"
    ]


def test_github_manifest_is_refused_for_the_store():
    tools, live = registry()
    exported = GENERATOR["export_snake_case"](
        GENERATOR["build_manifest"](tools, [], [], managed=True), tools
    )
    errors = CHECK["check_manifest"](exported, live)
    assert "Manifest offers the online pack catalog: revit_catalog_packs" in errors
    assert "Manifest offers the online pack catalog: catalog_pack_id" in errors


@pytest.mark.parametrize("encoding", ["utf-8", "utf-16-le"])
def test_catalog_repository_is_refused_and_other_raw_files_are_not(encoding):
    repository = "https://github.com/sharafutdinovdi/revit-model-mcp-packs"
    assert CHECK["check_bytes"](repository.encode(encoding), "fixture.dll")
    for url in (
        "https://raw.githubusercontent.com/example/project/main/readme.md",
        "https://github.com/sharafutdinovdi/revit-model-mcp",
    ):
        assert CHECK["check_bytes"](url.encode(encoding), "fixture.dll") == []


@pytest.mark.parametrize("module", CHECK["STORE_EXCLUDED_MODULES"])
def test_packaged_internet_modules_are_refused(tmp_path, module):
    (tmp_path / "RevitModelMcp.dll").write_bytes(b"store fixture")
    (tmp_path / "RevitModelMcp.BatchSupervisor.exe").write_bytes(b"supervisor fixture")
    package = tmp_path / "revit_model_mcp"
    package.mkdir()
    (package / f"{module}.pyc").write_bytes(b"")
    assert CHECK["check_folder"](tmp_path) == [
        f"Packaged server module: {package / f'{module}.pyc'}"
    ]


@pytest.mark.parametrize("encoding", ["utf-8", "utf-16-le"])
@pytest.mark.parametrize("value", CHECK["FORBIDDEN"])
def test_forbidden_binary_strings(value, encoding):
    assert CHECK["check_bytes"](value.decode().encode(encoding), "fixture.dll")
    assert (
        CHECK["check_bytes"](
            b"https://sharafutdinovdi.github.io/revit-model-mcp/install/", "fixture.dll"
        )
        == []
    )


def test_compressed_python_code_strings():
    code = compile('def nested():\n return "https://api.github.com"', "fixture", "exec")
    assert CHECK["check_bytes"](CHECK["code_bytes"](code), "fixture")


def test_source_checks(tmp_path):
    addin = tmp_path / "src/RevitModelMcp.Addin"
    (addin / "Control").mkdir(parents=True)
    window = addin / "Fixture.cs"
    settings = addin / "Control/HttpChannel.cs"
    settings.write_text('#if !STORE_CHANNEL\n[DataMember(Name = "updateCheck")]\n#endif')
    window.write_text("class Fixture : Window { Icon = AppIcon; }")
    assert CHECK["check_sources"](tmp_path) == []
    window.write_text(
        'class Fixture : Window { icon.UriSource = "Resources/Icons/App32.png"; Icon = icon; }'
    )
    assert CHECK["check_sources"](tmp_path) == []
    window.write_text('class Fixture : Window {}\nApplication.CreatePanel("MCP");')
    assert len(CHECK["check_sources"](tmp_path)) == 2
    settings.write_text('[DataMember(Name = "updateCheck")]')
    assert len(CHECK["check_sources"](tmp_path)) == 3
    settings.write_text("")
    window.write_text(
        'class Fixture : Window { Icon = AppIcon; void Show() { new Window { Title = "Code" }; } }'
    )
    assert CHECK["check_sources"](tmp_path) == ["Anonymous Window without app Icon: Fixture.cs"]
    window.write_text(
        "class Fixture : Window { Icon = AppIcon; void Show() { new Window { Icon = AppIcon }; } }"
    )
    generated = addin / "obj/Fixture.g.cs"
    generated.parent.mkdir()
    generated.write_text("class Fixture : Window {}")
    assert CHECK["check_sources"](tmp_path) == []


def test_settings_defaults_per_channel():
    source = '#if !STORE_CHANNEL\n[DataMember(Name = "updateCheck")]\n#endif'
    assert "updateCheck" not in CHECK["store_source"](source)
    assert "updateCheck" in CHECK["store_source"](source, False)


def test_publish_fixtures(tmp_path):
    binary = tmp_path / "RevitModelMcp.dll"
    binary.write_bytes(b"store fixture")
    (tmp_path / "RevitModelMcp.BatchSupervisor.exe").write_bytes(b"supervisor fixture")
    assert CHECK["check_folder"](tmp_path) == []
    (tmp_path / "settings.json").write_text('{"updateCheck":false}')
    assert CHECK["check_folder"](tmp_path)
    (tmp_path / "settings.json").unlink()
    binary.write_bytes("updateCheck".encode("utf-16-le"))
    assert CHECK["check_folder"](tmp_path)
    binary.unlink()
    assert CHECK["check_folder"](tmp_path)


@pytest.fixture
def staged_store(tmp_path):
    return stage_store(tmp_path)


def test_store_registry_import_without_update_module(staged_store):
    result = subprocess.run(
        [sys.executable, "-m", "revit_model_mcp.server", "--tool-manifest"],
        cwd=staged_store,
        env={**os.environ, "PYTHONPATH": str(staged_store)},
        capture_output=True,
        text=True,
        check=True,
        timeout=30,
    )
    actual = json.loads(result.stdout)
    assert actual["channel"] == "store"
    assert {tool["name"] for tool in actual["tools"]} == {tool.name for tool in registry()[0]} - {
        "revit_catalog_packs"
    }


def test_store_server_has_no_pack_catalog(staged_store):
    for path in (staged_store / "revit_model_mcp").rglob("*.py"):
        text = path.read_text(encoding="utf-8")
        assert "revit-model-mcp-packs" not in text, path.name
        assert "REVIT_MCP_PACK_CATALOG_URL" not in text, path.name
    sets = json.loads(
        run_store(
            staged_store,
            "-c",
            "import json; from revit_model_mcp.packs import PACK_TOOLS; "
            "from revit_model_mcp.toolsets import TOOLSETS, select_tools; "
            "print(json.dumps([sorted(PACK_TOOLS), TOOLSETS['core'], sorted(select_tools('all'))]))",
        )
    )
    assert all(tools and "revit_catalog_packs" not in tools for tools in sets)
    assert len(sets[2]) == 96


def test_store_server_has_no_update_names(staged_store):
    for path in (staged_store / "revit_model_mcp").rglob("*.py"):
        text = path.read_text(encoding="utf-8")
        assert "check_for_updates" not in text, path.name
        assert "update_status" not in text, path.name


def test_store_pack_profiles_match_regular(staged_store):
    script = """
import asyncio
from mcp.types import ListToolsResult
from revit_model_mcp.server import mcp
tools = asyncio.run(mcp.list_tools())
print(ListToolsResult(tools=tools).model_dump_json(by_alias=True, exclude_none=True))
"""
    result = subprocess.run(
        [sys.executable, "-c", script],
        cwd=staged_store,
        env={**os.environ, "PYTHONPATH": str(staged_store)},
        capture_output=True,
        text=True,
        check=True,
        timeout=30,
    )
    from mcp.types import ListToolsResult

    regular = json.loads(
        ListToolsResult(tools=registry()[0]).model_dump_json(by_alias=True, exclude_none=True)
    )["tools"]
    actual = result.stdout.rstrip("\n")
    store = json.loads(actual)["tools"]
    expected = [tool for tool in regular if tool["name"] != "revit_catalog_packs"]
    assert [tool["name"] for tool in store] == [tool["name"] for tool in expected]
    for left, right in zip(store, expected, strict=True):
        if left["name"] == "revit_install_pack":
            schema = left["inputSchema"]
            assert schema["properties"].keys() == right["inputSchema"]["properties"].keys() - {
                "catalog_pack_id"
            }
            assert schema["required"] == ["file", "sha256"]
            assert left["annotations"] == right["annotations"]
        else:
            assert left == right
    for wording in ("catalog_pack", "pack catalog", "from the catalog", "online"):
        assert wording not in actual
    assert len(actual.encode("utf-8")) <= 118_500


def test_store_audit_tools_and_imports_without_update_module(staged_store):
    snapshots = staged_store / "snapshots"
    snapshots.mkdir()
    shutil.copyfile(
        Path(__file__).parent / "fixtures/snapshots/current/model-a.json",
        snapshots / "model-a.json",
    )
    result = subprocess.run(
        [
            sys.executable,
            "-c",
            """
import asyncio
import importlib
import pkgutil
from pathlib import Path

import revit_model_mcp
from revit_model_mcp.server import mcp

assert revit_model_mcp.CHANNEL == "store"
assert importlib.util.find_spec("revit_model_mcp.updates") is None
assert importlib.util.find_spec("revit_model_mcp.pack_catalog") is None

async def audit_and_report():
    audit = await mcp.call_tool(
        "revit_model_audit", {"snapshots_dir": "snapshots", "compare_with": "none"}
    )
    assert not audit.is_error, audit
    result = audit.structured_content
    assert result["summary"]["byModelStatus"] == {"audited": 1}, result
    assert Path(result["savedTo"]).is_file(), result
    report = await mcp.call_tool(
        "revit_audit_report", {"audit": result["savedTo"], "output": "review", "format": "html"}
    )
    assert not report.is_error, report
    assert Path("review.html").is_file()

asyncio.run(audit_and_report())

for module in pkgutil.walk_packages(revit_model_mcp.__path__, revit_model_mcp.__name__ + "."):
    importlib.import_module(module.name)
""",
        ],
        cwd=staged_store,
        env={
            **os.environ,
            "PYTHONPATH": str(staged_store),
            "PROGRAMDATA": str(staged_store),
            "REVIT_MCP_AUDIT_DIR": str(staged_store / "history"),
            "REVIT_MCP_REDACT_PATHS": "0",
            "REVIT_MCP_TOOLSETS": "all",
        },
        capture_output=True,
        text=True,
        timeout=30,
    )
    assert result.returncode == 0, result.stderr


def test_every_tool_has_reviewed_access_annotations():
    read_only = {
        "revit_jobs",
        "revit_compare_link_datums",
        "revit_ping",
        "revit_nwc_settings_check",
        "revit_document_info",
        "revit_documents",
        "revit_ui_state",
        "revit_api_lookup",
        "revit_compile_code",
        "revit_api_versions",
        "revit_model_snapshot",
        "revit_links_status",
        "revit_shared_coordinates",
        "revit_parameter_fill_check",
        "revit_list_catalog",
        "revit_aggregate_elements",
        "revit_query_elements",
        "revit_list_sheets",
        "revit_list_views",
        "revit_view_info",
        "revit_view_summary",
        "revit_schedule_data",
        "revit_view_elements",
        "revit_element_details",
        "revit_view_warnings",
        "revit_list_warnings",
        "revit_list_relations",
        "revit_list_instances",
        "revit_family_audit",
        "revit_activate_document",
        "revit_activate_view",
        "revit_close_views",
        "revit_list_tools",
        "revit_diff_packs",
        "revit_catalog_packs",
        "revit_get_tool",
        "revit_select",
        "revit_show",
        "revit_isolate",
    }
    tools, live = registry()
    assert len(tools) == 97
    assert {tool["name"] for tool in live if tool["annotations"]["readOnlyHint"]} == read_only
    assert all(
        isinstance(tool["annotations"][hint], bool)
        for tool in live
        for hint in ("readOnlyHint", "destructiveHint", "idempotentHint")
    )


def test_saved_tools_describe_client_handshakes():
    _, live = registry()
    for tool in live:
        if tool["name"] in {
            "revit_save_tool",
            "revit_delete_tool",
            "revit_run_tool",
            "revit_test_tool",
        }:
            assert "two-step AI app token handshake" in tool["description"]


@pytest.mark.parametrize("encoding", ["utf-8", "utf-16-le"])
def test_update_endpoints_are_precise(encoding):
    for url in (
        "https://www.python.org/download/releases/2.3/mro/",
        "https://example.com/releases",
        "https://api.github.com.example.com/",
        "https://pypi.org.example.com/",
        "https://github.com/owner/repo/releases-notes",
    ):
        assert CHECK["check_bytes"](url.encode(encoding), "fixture.dll") == []
    for url in (
        "https://api.github.com/repos/owner/repo",
        "https://pypi.org/pypi/package/json",
        "https://github.com/another-owner/another-repo/releases/latest",
    ):
        assert CHECK["check_bytes"](url.encode(encoding), "fixture.dll")


def test_source_checks_reject_native_task_dialog(tmp_path):
    addin = tmp_path / "src/RevitModelMcp.Addin"
    addin.mkdir(parents=True)
    (addin / "Fixture.cs").write_text('Autodesk.Revit.UI.TaskDialog.Show("Title", "Message");')
    assert CHECK["check_sources"](tmp_path) == [
        "Native TaskDialog requires an owned app dialog: Fixture.cs"
    ]


@pytest.mark.parametrize("linked", [False, True])
@pytest.mark.parametrize("source_kind", ["cs", "xaml"])
def test_icon_pack_uri_requires_existing_wpf_resource(tmp_path, linked, source_kind):
    addin = tmp_path / "src/RevitModelMcp.Addin"
    icons = addin / "Resources/Icons"
    icons.mkdir(parents=True)
    icon = icons / "App32.png"
    icon.write_bytes(b"icon fixture")
    project = addin / "RevitModelMcp.Addin.csproj"
    if linked:
        icon = tmp_path / "app.png"
        icon.write_bytes(b"linked fixture")
        resource = '<Resource Include="../../app.png" Link="Resources/Icons/App32.png" />'
    else:
        resource = '<Resource Include="Resources\\Icons\\*.png" />'
    content = (
        "<Project><PropertyGroup><AssemblyName>RevitModelMcp</AssemblyName>"
        f"</PropertyGroup><ItemGroup>{resource}</ItemGroup></Project>"
    )
    project.write_text(content)
    source = addin / f"Fixture.{source_kind}"
    uri = "pack://application:,,,/RevitModelMcp;component/Resources/Icons/App32.png"
    source.write_text(f'Icon = "{uri}"')
    assert CHECK["check_sources"](tmp_path) == []
    source.write_text(f'Icon = "{uri.replace("App32", "Missing32")}"')
    assert "Icon pack URI without matching Resource" in CHECK["check_sources"](tmp_path)[0]
    source.write_text(f'Icon = "{uri.replace("RevitModelMcp;", "WrongAssembly;")}"')
    assert CHECK["check_sources"](tmp_path)
    source.write_text(f'Icon = "{uri}"')
    project.write_text(content.replace("Resource", "EmbeddedResource"))
    assert CHECK["check_sources"](tmp_path)
    project.write_text(content)
    icon.unlink()
    assert CHECK["check_sources"](tmp_path)


def test_icon_pack_uri_checks_interpolated_resources(tmp_path):
    addin = tmp_path / "src/RevitModelMcp.Addin"
    icons = addin / "Resources/Icons"
    icons.mkdir(parents=True)
    (icons / "Logo32-dark.png").write_bytes(b"fixture")
    (addin / "RevitModelMcp.Addin.csproj").write_text(
        "<Project><AssemblyName>RevitModelMcp</AssemblyName>"
        '<ItemGroup><Resource Include="Resources/Icons/*.png" /></ItemGroup></Project>'
    )
    source = addin / "Fixture.cs"
    source.write_text(
        'Icon = $"pack://application:,,,/RevitModelMcp;component/Resources/Icons/Logo32{suffix}.png"'
    )
    assert CHECK["check_sources"](tmp_path) == []
    source.write_text(source.read_text().replace("Logo32", "Missing32"))
    assert CHECK["check_sources"](tmp_path)
