"""Generate public, managed or store tool manifests with per-tool access declarations."""

import argparse
import asyncio
import hashlib
import importlib.util
import inspect
import json
import re
import sys
from pathlib import Path

import revit_model_mcp

# The server registers its tools on import, so the channel is set first.
if "--store" in sys.argv[1:]:
    revit_model_mcp.CHANNEL = "store"

from revit_model_mcp.server import mcp
from revit_model_mcp.toolsets import CATALOG_TOOLS, TOOLSETS

STORE = revit_model_mcp.CHANNEL == "store"

REPOSITORY_ROOT = Path(__file__).resolve().parents[1]
MANIFEST_PATH = REPOSITORY_ROOT / "docs" / "tool-manifest.json"
TOOLS_DOC_PATH = REPOSITORY_ROOT / "docs" / "tools.md"
BEGIN_MARKER = "<!-- BEGIN GENERATED TOOL REFERENCE -->"
END_MARKER = "<!-- END GENERATED TOOL REFERENCE -->"
MANAGED_MANIFEST_PATH = REPOSITORY_ROOT / "output" / "tool-manifest-managed.json"
STORE_MANIFEST_PATH = REPOSITORY_ROOT / "output" / "tool-manifest-store.json"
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
        "Explicit client exchange file, and the Revit user pack store."
        if STORE
        else "Explicit client exchange file or a verified catalog download into the exchange folder, and the Revit user pack store.",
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
PACK_CATALOG_NETWORK = set() if STORE else {*CATALOG_TOOLS, "revit_install_pack"}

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
_PACK_CATALOG_PURPOSE = (
    "Download the index of the online pack catalog and a pack file the user chooses. "
    "REVIT_MCP_PACK_CATALOG_URL selects another index, and an index can list pack files on other HTTPS hosts."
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


PACK_CATALOG_ENDPOINTS = [
    _endpoint(
        "raw.githubusercontent.com",
        "Revit add-in",
        f"{_PACK_CATALOG_PURPOSE} Only when the user opens the Get packs tab or installs a pack from it.",
        "None beyond a standard HTTPS request; no model data.",
        "No setting turns it off. Do not open the Get packs tab; the store build does not have it.",
    ),
    _endpoint(
        "raw.githubusercontent.com",
        "Python server",
        f"{_PACK_CATALOG_PURPOSE} Only when the AI app calls revit_catalog_packs, or revit_install_pack with catalog_pack_id.",
        "None beyond a standard HTTPS request; no model data.",
        "Add revit_catalog_packs and revit_install_pack to the ToolDeny machine policy. "
        "Denying revit_install_pack also blocks installs from a file in the AI app.",
    ),
]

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
    *PACK_CATALOG_ENDPOINTS,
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
            f"None. The {'store' if STORE else 'managed'} add-in build never checks for updates, "
            "and the server is started with REVIT_MCP_NO_UPDATE_CHECK=1."
        )
    return {
        "schemaVersion": "1.0",
        **({"variant": "store" if STORE else "managed"} if managed else {}),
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
        "externalEndpoints": [
            dict(endpoint)
            for endpoint in (
                []
                if STORE
                else PACK_CATALOG_ENDPOINTS
                if managed
                else EXTERNAL_ENDPOINTS
            )
        ],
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


def _schema_type(schema: dict, defs: dict) -> str:
    if "$ref" in schema:
        name = schema["$ref"].rsplit("/", 1)[-1]
        return _schema_type(defs[name], defs) if name in defs else name
    if "const" in schema:
        return json.dumps(schema["const"])
    if "enum" in schema:
        return " or ".join(json.dumps(value) for value in schema["enum"])
    for key in ("anyOf", "oneOf"):
        if key in schema:
            parts = [
                part
                for part in (_schema_type(item, defs) for item in schema[key])
                if part != "null"
            ]
            return " or ".join(dict.fromkeys(parts)) or "null"
    kind = schema.get("type", "any")
    if isinstance(kind, list):
        kind = " or ".join(item for item in kind if item != "null")
    if kind == "array" and "items" in schema:
        return f"array of {_schema_type(schema['items'], defs)}"
    return kind


def _cell(text: str) -> str:
    return " ".join(str(text).split()).replace("|", "\\|")


def _first_sentence(text: str) -> str:
    text = " ".join(text.split())
    end = re.search(r"(?<!\be\.g)(?<!\bi\.e)\. ", text, re.IGNORECASE)
    return text if end is None else text[: end.start() + 1]


def render_tools_reference(manifest: dict, tools) -> str:
    schemas = {tool.name: tool.input_schema for tool in tools}
    # The tables shorten nested and nullable types, so the hash keeps the full schemas checked.
    fingerprint = hashlib.sha256(
        json.dumps(schemas, sort_keys=True, ensure_ascii=False).encode("utf-8")
    ).hexdigest()
    lines = [
        BEGIN_MARKER,
        "<!-- Generated by build/tool_manifest.py from the tool registry. Do not edit by hand. -->",
        f"<!-- Input schemas SHA-256: {fingerprint} -->",
        "",
        "## Tool arguments",
        "",
        "Generated from the registered tool schemas and [tool-manifest.json](tool-manifest.json).",
        "Regenerate with `cd server && uv run python ../build/tool_manifest.py --write`.",
    ]
    for toolset in TOOLSETS:
        entries = [tool for tool in manifest["tools"] if tool["toolset"] == toolset]
        if not entries:
            continue
        lines += ["", f"### Arguments: {toolset}"]
        for entry in entries:
            schema = schemas[entry["name"]]
            defs = schema.get("$defs", {})
            required = set(schema.get("required", []))
            hints = entry["annotations"]
            confirmation = f"Confirmation: `{entry['confirmation']['required']}`."
            if condition := entry["confirmation"].get("condition"):
                confirmation += f" {condition}"
            lines += [
                "",
                f"#### `{entry['name']}`",
                "",
                _cell(_first_sentence(entry["description"])),
                "",
                (
                    f"Access: `{entry['access']}`. "
                    f"Annotations: readOnlyHint={json.dumps(hints['readOnlyHint'])}, "
                    f"destructiveHint={json.dumps(hints['destructiveHint'])}, "
                    f"idempotentHint={json.dumps(hints['idempotentHint'])}. "
                    f"{confirmation}"
                ),
                "",
            ]
            properties = schema.get("properties", {})
            if not properties:
                lines.append("No arguments.")
                continue
            lines += [
                "| Argument | Type | Required | Default | Description |",
                "| --- | --- | --- | --- | --- |",
            ]
            for name, prop in properties.items():
                default = (
                    f"`{_cell(json.dumps(prop['default'], ensure_ascii=False))}`"
                    if "default" in prop
                    else ""
                )
                lines.append(
                    f"| `{name}` | {_cell(_schema_type(prop, defs))} "
                    f"| {'yes' if name in required else 'no'} | {default} "
                    f"| {_cell(prop.get('description', ''))} |"
                )
    lines += ["", END_MARKER]
    return "\n".join(lines)


def splice_tools_doc(doc: str, block: str) -> str:
    start = doc.find(BEGIN_MARKER)
    end = doc.find(END_MARKER)
    if start < 0 and end < 0:
        return doc.rstrip("\n") + "\n\n" + block + "\n"
    if start < 0 or end < start:
        raise ValueError(
            "docs/tools.md has unbalanced generated tool reference markers"
        )
    return doc[:start] + block + doc[end + len(END_MARKER) :]


def main() -> None:
    # No abbreviations: --store is read before the server import.
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument(
        "--output",
        type=Path,
        help="Manifest path (default: docs/tool-manifest.json, or output/tool-manifest-<variant>.json with --managed or --store)",
    )
    parser.add_argument(
        "--managed",
        action="store_true",
        help="Generate the managed manifest without update endpoints",
    )
    parser.add_argument(
        "--store",
        action="store_true",
        help="Generate the store manifest from the store tool registry, without external endpoints",
    )
    parser.add_argument(
        "--check", action="store_true", help="Fail when the file differs; do not write"
    )
    parser.add_argument(
        "--write",
        action="store_true",
        help="Write the manifest and the generated sections of docs/tools.md (default)",
    )
    parser.add_argument(
        "--tools-doc",
        type=Path,
        help="Tool reference path (default: docs/tools.md for the public manifest)",
    )
    parser.add_argument(
        "--export-snake-case",
        type=Path,
        metavar="PATH",
        help="Write the manifest with snake_case keys to PATH",
    )
    args = parser.parse_args()
    if args.store != STORE:
        parser.error("--store must be on the command line that starts this script")
    if args.store and args.managed:
        parser.error("--store and --managed are mutually exclusive")
    variant = args.managed or args.store
    if args.output is None:
        args.output = (
            STORE_MANIFEST_PATH
            if args.store
            else MANAGED_MANIFEST_PATH
            if args.managed
            else MANIFEST_PATH
        )

    tools = asyncio.run(mcp.list_tools())
    manifest = build_manifest(
        tools,
        asyncio.run(mcp.list_resources()),
        asyncio.run(mcp.list_prompts()),
        managed=variant,
    )
    if args.export_snake_case:
        args.export_snake_case.parent.mkdir(parents=True, exist_ok=True)
        args.export_snake_case.write_text(
            render(export_snake_case(manifest, tools)), encoding="utf-8"
        )
        print(f"Wrote snake_case export to {args.export_snake_case}")
        return
    text = render(manifest)
    if args.check and args.write:
        parser.error("--check and --write are mutually exclusive")
    doc_path = args.tools_doc
    if doc_path is None and not variant and args.output.resolve() == MANIFEST_PATH:
        doc_path = TOOLS_DOC_PATH
    doc_text = None
    if doc_path is not None:
        block = render_tools_reference(manifest, tools)
        doc_text = splice_tools_doc(doc_path.read_text(encoding="utf-8"), block)
    if args.check:
        stale = []
        current = (
            args.output.read_text(encoding="utf-8") if args.output.exists() else None
        )
        if current != text:
            stale.append(args.output)
        if doc_path is not None and doc_path.read_text(encoding="utf-8") != doc_text:
            stale.append(doc_path)
        for path in stale:
            print(
                f"{path} is out of date. Regenerate with {REGENERATE_COMMAND} --write",
                file=sys.stderr,
            )
        if stale:
            sys.exit(1)
        print(f"{args.output} is up to date")
        return
    if doc_path is not None:
        doc_path.write_text(doc_text, encoding="utf-8")
        print(f"Wrote generated tool reference to {doc_path}")
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(text, encoding="utf-8")
    print(f"Wrote {len(manifest['tools'])} tools to {args.output}")


if __name__ == "__main__":
    main()
