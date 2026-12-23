"""Generate public or managed tool manifests with per-tool access declarations."""

import argparse
import asyncio
import importlib.util
import inspect
import json
import sys
from pathlib import Path

from revit_model_mcp.server import mcp
from revit_model_mcp.toolsets import TOOLSETS

REPOSITORY_ROOT = Path(__file__).resolve().parents[1]
MANIFEST_PATH = REPOSITORY_ROOT / "docs" / "tool-manifest.json"
MANAGED_MANIFEST_PATH = REPOSITORY_ROOT / "output" / "tool-manifest-managed.json"
REGENERATE_COMMAND = "cd server && uv run python ../build/tool_manifest.py"

_bundle_spec = importlib.util.spec_from_file_location(
    "bundle_manifest", Path(__file__).with_name("bundle_manifest.py")
)
_bundle_manifest = importlib.util.module_from_spec(_bundle_spec)
_bundle_spec.loader.exec_module(_bundle_manifest)
tool_manifest_entry = _bundle_manifest.tool_manifest_entry

CONFIRMATION = {
    "revit_save_tool": ("always", "Every save after code and schema review."),
    "revit_run_tool": (
        "conditional",
        "First run in each Revit session, including read mode and dry_run; every committed action run.",
    ),
    "revit_test_tool": (
        "conditional",
        "First run of a saved tool in each Revit session; inline code and compile_only cases need no token.",
    ),
    "revit_delete_tool": ("always", "Every deletion of a saved tool."),
    "revit_export_pack": (
        "always",
        "Every export after review of contents and destination.",
    ),
    "revit_install_pack": (
        "always",
        "Every install, update, or downgrade after full review.",
    ),
    "revit_remove_pack": (
        "always",
        "Every removal after review of matching and retained tools.",
    ),
    "revit_set_read_only": (
        "conditional",
        "Turning off the workstation read-only lock.",
    ),
    "revit_save_document": ("always", "Every call."),
    "revit_sync_document": ("always", "Every call; a non-empty comment is required."),
    "revit_execute_code": ("always", "Every call except dry_run."),
    "revit_remove_links": (
        "always",
        "Every call except dry_run; removal cannot be undone in Revit.",
    ),
    "revit_close_document": (
        "conditional",
        "Closing with save=true, or closing a modified document without saving.",
    ),
    "revit_export": (
        "conditional",
        "overwrite=true and at least one target file already exists.",
    ),
    "revit_export_nwc": (
        "conditional",
        "overwrite=true and the target file already exists.",
    ),
    "revit_delete": (
        "conditional",
        "A real deletion of more than 500 elements, dependents included.",
    ),
    "revit_process_models": (
        "conditional",
        "In-place saves, and code without dry_run.",
    ),
}

IRREVERSIBLE = {
    "revit_delete_tool",
    "revit_export_pack",
    "revit_install_pack",
    "revit_remove_pack",
    "revit_run_tool",
    "revit_test_tool",
    "revit_remove_links",
    "revit_save_document",
    "revit_sync_document",
    "revit_close_document",
    "revit_export",
    "revit_export_nwc",
    "revit_process_models",
    "revit_execute_code",
}

FILE_SYSTEM = {
    "revit_export_pack": (
        "read_write",
        "Approved saved tools and one new client exchange file.",
    ),
    "revit_install_pack": (
        "read_write",
        "Explicit client exchange file or a verified catalog download into the exchange folder, and the Revit user pack store.",
    ),
    "revit_diff_packs": (
        "read",
        "Installed pack snapshots or explicitly named client exchange files.",
    ),
    "revit_remove_pack": (
        "write",
        "Removes matching members and pack state from the Revit user store.",
    ),
    "revit_save_tool": (
        "write",
        "Approved C# revisions in the Windows user tools folder.",
    ),
    "revit_list_tools": (
        "read",
        "Approved tool metadata in the Windows user tools folder.",
    ),
    "revit_get_tool": ("read", "Approved C# source in the Windows user tools folder."),
    "revit_delete_tool": (
        "write",
        "Deletes saved tool revisions in the Windows user tools folder.",
    ),
    "revit_run_tool": (
        "read_write",
        "Confirmed saved C# runs with the user rights; read mode also has file access.",
    ),
    "revit_test_tool": (
        "read_write",
        "Tested C# runs with the user rights; optional new JUnit report on the client.",
    ),
    "revit_set_read_only": (
        "write",
        "Per-user read-only lock file on the Revit workstation.",
    ),
    "revit_open_document": ("read", "Model file on the Revit workstation."),
    "revit_load_family": ("read", "Family files (.rfa) on the Revit workstation."),
    "revit_link_cad": ("read", "DWG file on the Revit workstation."),
    "revit_batch_start": (
        "read_write",
        "Model files and durable batch state on the Revit workstation.",
    ),
    "revit_batch_cancel": ("write", "Cancellation state on the Revit workstation."),
    "revit_nwc_settings_check": (
        "read",
        "Navisworks exporter XML on the Revit workstation.",
    ),
    "revit_model_health": ("write", "Optional workbook at save_to on the client."),
    "revit_capture_elements": (
        "write",
        "PNG at save_to or a temporary directory on the client.",
    ),
    "revit_export_view": (
        "write",
        "PNG at save_to or a temporary directory on the client.",
    ),
    "revit_export": ("write", "Export folder on the Revit workstation."),
    "revit_export_nwc": ("write", "NWC file path on the Revit workstation."),
    "revit_new_document": ("write", "Optional save_as path on the Revit workstation."),
    "revit_save_document": ("write", "Model path on the Revit workstation."),
    "revit_sync_document": (
        "write",
        "Local copy and central model on the Revit workstation.",
    ),
    "revit_batch_fetch": (
        "write",
        "New snapshot files on the client; existing files are not overwritten.",
    ),
    "revit_issue_register": ("write", "New .xlsx file at output_path on the client."),
    "revit_build_report": (
        "read_write",
        "Reads snapshot directories and writes an .xlsx report on the client.",
    ),
    "revit_process_models": (
        "read_write",
        "Model files, export folders and saved copies on the Revit workstation.",
    ),
    "revit_execute_code": (
        "read_write",
        "Not restricted by the server; enabled C# runs with the user's rights.",
    ),
}

UNRESTRICTED_NETWORK = {
    "revit_execute_code",
    "revit_process_models",
    "revit_run_tool",
    "revit_test_tool",
}
PACK_CATALOG_NETWORK = {"revit_catalog_packs", "revit_install_pack"}

_UPDATE_CHECK_DISABLE = (
    "Install with UPDATEMODE=off (or UPDATECHECK=0), set updateMode to off "
    "in settings.json, or build with UpdateChannel=managed."
)
_HTTPS_REQUEST_ONLY = "None beyond a standard HTTPS request."
_RELEASE_DOWNLOAD_PURPOSE = (
    "Download the release MSI and its SHA256 checksum when an update is available; "
    "the checksum is verified before install."
)
_PYPI_LAUNCHER_PURPOSE = "Download the revit-model-mcp package and its dependencies when the launcher starts."
_PYPI_LAUNCHER_DISABLE = (
    "Run the server with a preinstalled package instead of the launcher."
)


def _endpoint(domain, component, purpose, data_sent, disable):
    return {
        "domain": domain,
        "protocol": "https",
        "component": component,
        "purpose": purpose,
        "dataSent": data_sent,
        "optional": True,
        "disable": disable,
    }


EXTERNAL_ENDPOINTS = [
    _endpoint(
        "api.github.com",
        "Revit add-in",
        "Check for the latest stable release at most once every 24 hours after Revit starts.",
        "None beyond a standard HTTPS request; no model data.",
        _UPDATE_CHECK_DISABLE,
    ),
    _endpoint(
        "github.com",
        "Revit add-in",
        _RELEASE_DOWNLOAD_PURPOSE,
        _HTTPS_REQUEST_ONLY,
        _UPDATE_CHECK_DISABLE,
    ),
    _endpoint(
        "release-assets.githubusercontent.com",
        "Revit add-in",
        _RELEASE_DOWNLOAD_PURPOSE,
        _HTTPS_REQUEST_ONLY,
        _UPDATE_CHECK_DISABLE,
    ),
    _endpoint(
        "pypi.org",
        "Python server",
        "Best-effort check for a newer revit-model-mcp release.",
        _HTTPS_REQUEST_ONLY,
        "Set REVIT_MCP_NO_UPDATE_CHECK=1.",
    ),
    _endpoint(
        "pypi.org",
        "Claude Desktop bundle launcher (uvx)",
        _PYPI_LAUNCHER_PURPOSE,
        "None.",
        _PYPI_LAUNCHER_DISABLE,
    ),
    _endpoint(
        "files.pythonhosted.org",
        "Claude Desktop bundle launcher (uvx)",
        _PYPI_LAUNCHER_PURPOSE,
        "None.",
        _PYPI_LAUNCHER_DISABLE,
    ),
]

APIS_USED = [
    "Revit API (read access to the open document through ExternalEvent)",
    "Revit API (element, view, sheet, link and family changes, each in one named transaction)",
    "Revit API (document open, save, synchronize and close)",
    "Revit API (PDF, DWG, IFC and schedule CSV export)",
    "Navisworks NWC Export Utility (optional, only for revit_export_nwc)",
]

DATA_HANDLING = {
    "aiClients": (
        "The server does not call any AI service. Tool results go to the MCP client the "
        "user chose; that client may send them to its own model provider under the "
        "user's own agreement."
    ),
    "readOnlyMode": (
        "Actions are refused while the shared workstation read-only lock is on. The ribbon or revit_set_read_only controls it. Chat unlock requires a two-step AI app token handshake. The AI app is expected to show the action; Model MCP does not show its own dialog. The token does not prove human approval. Machine policy cannot be lifted by either control."
    ),
    "localChannels": (
        "Named pipe (current Windows user only), a file channel under "
        "%LOCALAPPDATA%\\RevitModelMcp, and an HTTP listener bound to 127.0.0.1 with a "
        "bearer token. A remote workstation is reached only through a user-configured "
        "SSH or HTTP(S) host."
    ),
    "telemetry": "None.",
    "confirmation": "confirm_token is a two-step handshake with the AI app. The AI app is expected to show the action to you; Model MCP does not show its own dialog.",
}


TOOLSET_OF = {tool: name for name, members in TOOLSETS.items() for tool in members}


def _tool_entry(tool) -> dict:
    annotations = tool.annotations
    read_only = bool(annotations and annotations.read_only_hint)
    required, condition = CONFIRMATION.get(tool.name, ("never", None))
    confirmation = {"required": required}
    if required != "never":
        confirmation["mechanism"] = "confirm_token client handshake"
        confirmation["condition"] = condition
    access, scope = FILE_SYSTEM.get(tool.name, ("none", None))
    file_system = {"access": access}
    if access != "none":
        file_system["scope"] = scope
    return {
        **tool_manifest_entry(tool),
        "toolset": TOOLSET_OF[tool.name],
        "access": "read_only" if read_only else "modifying",
        "annotations": {
            "readOnlyHint": annotations.read_only_hint if annotations else None,
            "destructiveHint": annotations.destructive_hint if annotations else None,
            "idempotentHint": annotations.idempotent_hint if annotations else None,
        },
        "irreversible": tool.name in IRREVERSIBLE,
        "confirmation": confirmation,
        "fileSystem": file_system,
        "networkAccess": (
            "unrestricted_by_confirmed_code"
            if tool.name in UNRESTRICTED_NETWORK
            else "pack_catalog_https"
            if tool.name in PACK_CATALOG_NETWORK
            else "none"
        ),
    }


def _described(item, *fields) -> dict:
    entry = {}
    for field in fields:
        value = getattr(item, field, None)
        if value is None:
            continue
        entry[field] = inspect.cleandoc(value) if field == "description" else str(value)
    return entry


def build_manifest(tools, resources, prompts, managed=False) -> dict:
    data_handling = dict(DATA_HANDLING)
    if managed:
        data_handling["updateChecks"] = (
            "None. The managed add-in build never checks for updates, "
            "and the server is started with REVIT_MCP_NO_UPDATE_CHECK=1."
        )
    return {
        "schemaVersion": "1.0",
        **({"variant": "managed"} if managed else {}),
        "mcpSpecVersion": "2026-07-28",
        "server": {
            "name": "revit-model-mcp",
            "transport": "stdio",
            "location": "local",
        },
        "tools": [_tool_entry(tool) for tool in tools],
        "resources": [
            _described(item, "uri", "name", "description") for item in resources
        ],
        "prompts": [_described(item, "name", "description") for item in prompts],
        "externalEndpoints": (
            [] if managed else [dict(endpoint) for endpoint in EXTERNAL_ENDPOINTS]
        ),
        "apisUsed": list(APIS_USED),
        "aiServices": [],
        "dataHandling": data_handling,
    }


def export_snake_case(manifest: dict, tools) -> dict:
    input_schemas = {tool.name: tool.input_schema for tool in tools}
    return {
        "mcp_manifest_version": "1.0",
        "app_model": "A",
        "mcp_spec_version": manifest["mcpSpecVersion"],
        "server": {
            "name": manifest["server"]["name"],
            "transport": manifest["server"]["transport"],
            "transports": {
                "default": ["stdio", "named pipe"],
                "optional": [
                    "user-configured loopback HTTP with bearer authentication",
                    "user-configured SSH",
                    "user-configured remote HTTP(S)",
                ],
            },
        },
        "tools": [
            {
                "name": tool["name"],
                "description": tool["description"],
                "inputSchema": input_schemas[tool["name"]],
                "annotations": dict(tool["annotations"]),
            }
            for tool in manifest["tools"]
        ],
        "resources": [dict(item) for item in manifest["resources"]],
        "prompts": [dict(item) for item in manifest["prompts"]],
        "external_endpoints": [
            {
                "domain": endpoint["domain"],
                "protocol": endpoint["protocol"],
                "component": endpoint["component"],
                "purpose": endpoint["purpose"],
                "data_sent": endpoint["dataSent"],
                "optional": endpoint["optional"],
                "disable": endpoint["disable"],
            }
            for endpoint in manifest["externalEndpoints"]
        ],
        "autodesk_apis_used": list(manifest["apisUsed"]),
        "ai_llm_providers": list(manifest["aiServices"]),
    }


def render(manifest: dict) -> str:
    return json.dumps(manifest, indent=2, ensure_ascii=False) + "\n"


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--output",
        type=Path,
        help="Manifest path (default: docs/tool-manifest.json, or output/tool-manifest-managed.json with --managed)",
    )
    parser.add_argument(
        "--managed",
        action="store_true",
        help="Generate the managed manifest without external endpoints",
    )
    parser.add_argument(
        "--check", action="store_true", help="Fail when the file differs; do not write"
    )
    parser.add_argument(
        "--export-snake-case",
        type=Path,
        metavar="PATH",
        help="Write the manifest with snake_case keys to PATH",
    )
    args = parser.parse_args()
    if args.output is None:
        args.output = MANAGED_MANIFEST_PATH if args.managed else MANIFEST_PATH

    tools = asyncio.run(mcp.list_tools())
    manifest = build_manifest(
        tools,
        asyncio.run(mcp.list_resources()),
        asyncio.run(mcp.list_prompts()),
        managed=args.managed,
    )
    if args.export_snake_case:
        args.export_snake_case.parent.mkdir(parents=True, exist_ok=True)
        args.export_snake_case.write_text(
            render(export_snake_case(manifest, tools)), encoding="utf-8"
        )
        print(f"Wrote snake_case export to {args.export_snake_case}")
        return
    text = render(manifest)
    if args.check:
        current = (
            args.output.read_text(encoding="utf-8") if args.output.exists() else None
        )
        if current != text:
            print(
                f"{args.output} is out of date. Regenerate with {REGENERATE_COMMAND}",
                file=sys.stderr,
            )
            sys.exit(1)
        print(f"{args.output} is up to date")
        return
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(text, encoding="utf-8")
    print(f"Wrote {len(manifest['tools'])} tools to {args.output}")


if __name__ == "__main__":
    main()
