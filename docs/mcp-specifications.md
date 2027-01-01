---
description: "MCP specification versions, protocol features, and compatibility decisions used by Model MCP."
---

# MCP specifications

This page answers the structured questions that Autodesk Marketplace asks about an MCP app. The machine-readable source is the [tool manifest](tool-manifest.md); the numbers below come from `tool-manifest.json` at the time of writing, and a CI check keeps the manifest in step with the server.

## App model

Model A: the server runs on the user's machine. It is a Python process that the user's MCP client starts over stdio. The Autodesk Marketplace build ships the server as a bundled executable, so no Python or uv installation is needed. It talks to the add-in inside Revit through a named pipe or file channel on the same PC, a loopback HTTP listener, or a remote workstation that the user configures over SSH or HTTP(S). The project operates no hosted server.

| Field | Value |
| --- | --- |
| Server name | `revit-model-mcp` |
| Transport | `stdio` |
| Latest MCP specification version | `2026-07-28` |
| Tools | 97 (39 read-only, 58 modifying) |
| Tools in the store build | 96 (38 read-only, 58 modifying), without `revit_catalog_packs` |
| Resources | 1 (`revit://guides/coordinator`) |
| Prompts | 7 |

## Protocol negotiation and client identity

The pinned `mcp` SDK 2.3.0 supports MCP `2026-07-28` through per-request envelopes over stdio.
The `initialize` handshake negotiates `2024-11-05`, `2025-03-26`, `2025-06-18` or `2025-11-25`.
An unsupported handshake offer, including `2026-07-28`, receives the latest handshake version, `2025-11-25`.
Modern clients use `server/discover` or select `2026-07-28` directly and send the protocol version and client capabilities in each request's `_meta`.

Legacy client name and version come from `initialize.params.clientInfo`.
Modern clients can supply them in `_meta["io.modelcontextprotocol/clientInfo"]`.
The SDK exposes both forms through `ctx.session.client_params.client_info`, with `name` and `version` fields.
For modern requests, these parameters are request-scoped; an absent client identity produces `client_params=None`.
Malformed client identity is rejected as invalid request parameters.
Model MCP forwards the name as `clientName` in Revit requests and uses `unknown` when no name is available.
The client version is available in the SDK context but is not forwarded to Revit.
Client identity is self-reported, not an authentication credential.

Protocol tests cover handshake negotiation, modern per-request name and version, omitted or malformed identity, and the name forwarded by `revit_ping`.
These in-memory transport tests do not establish compatibility with a released client application or a live Revit model.


## Data handling

- The add-in reads only the Revit documents that are open on the workstation, or that a tool opens at the user's request. Nothing is collected in the background.
- Tool results go to the MCP client that the user chose. The project does not receive, store or relay them.
- No analytics, telemetry or crash reporting.
- Files are stored on the workstation: channel folder, logs and code audit files. Locations and retention are in the [privacy policy](privacy.md#data-retention) and the [security whitepaper](admin/security-whitepaper.md#storage-and-retention).
- Privacy policy: [privacy](privacy.md).
- Path redaction and read-only mode are available as settings; an administrator can enforce them with a [machine policy](admin/policy-reference.md).

## External endpoints

All requests are HTTPS and carry no model data. Update checks can be turned off; the pack catalog is read only on request. The Autodesk Marketplace build uses the update channel `store` and the bundled server executable: updates come from the store, the add-in does not check GitHub or download an installer, and the server makes no PyPI request. The store build makes no automatic update or telemetry requests. User-opened help links, configured HTTP or SSH workstation connections, and C# that you or an administrator turned on can use the network. Its tool manifest declares no external endpoints.

| Domain | Component | Purpose | Present in the store build |
| --- | --- | --- | --- |
| `api.github.com` | Add-in | Latest stable release check, at most every 24 hours | No |
| `github.com`, `release-assets.githubusercontent.com` | Add-in | Release MSI and checksum download for per-user installs | No |
| `pypi.org` | Python server | Optional check for a newer server release | No (the bundled executable never checks) |
| `pypi.org`, `files.pythonhosted.org` | uv launcher | Package download when the server starts for the first time | No (the store build does not use the uv launcher) |
| `raw.githubusercontent.com` | Add-in, Python server | Online pack catalog and the pack files it lists, only when the user or the AI app asks | No (packs install from a file) |

Enabled C# and user-configured connections can contact other domains. The committed manifest lists the domains of the regular build; the managed manifest (`--managed`) lists only the pack catalog host, and the release workflow attaches the store export `revit-model-mcp-<version>-store.mcp-manifest.json`, made from the store tool registry with `--store --export-snake-case`, with `external_endpoints` and `ai_llm_providers` empty. See the [full table](admin/security-whitepaper.md#outbound-network).
Each tool in the store export includes the server's advertised `inputSchema` and annotations.

## Code execution in the store build

In the store channel, C# execution is off by default. The **Code** switch on the Model MCP tab turns it on for the current Revit session. Each request from the AI app then waits for an approval click in Revit; requests over HTTP and from batch workers are refused. An administrator can enable C# for the computer with the ExecuteCode machine policy set to confirm. Requests from the AI app then use the `confirm_token` handshake, without a click in Revit. C# steps in `revit_process_models` need that policy. The user executeCode value in settings.json is ignored. revit_ping reports executeCodeSource as policy, session or store-default. GitHub builds keep their existing behavior. A dry run of C# is refused by the same gate. Saved C# through `revit_run_tool`, including read mode, and process-model code steps use this gate too. confirm_token is a two-step handshake with the AI app. The AI app is expected to show the action to you; Model MCP does not show its own dialog for it. The token does not prove human approval.

## Autodesk data access

The add-in uses the Revit API on the Revit API thread and no Autodesk cloud service. It does not use Autodesk Platform Services, Autodesk Construction Cloud or Forma.

| Use | Revit API area |
| --- | --- |
| Reads | Open document through ExternalEvent |
| Changes | Elements, views, sheets, links and families, each in one named transaction |
| Documents | Open, save, synchronize and close |
| Export | PDF, DWG, IFC and schedule CSV |
| Optional | Navisworks NWC Export Utility, only for `revit_export_nwc` |

No Autodesk binaries are redistributed.

## Network transparency

- Local use opens no port. The named pipe is restricted to the Windows user who runs Revit.
- HTTP is off by default. When on, it binds to loopback and needs a bearer token.
- A remote workstation is reached only through an SSH or HTTP(S) host that the user configures. Plain HTTP to a remote host is the user's choice; use a tunnel or a TLS proxy.
- The activity pane lists every request and action.
- No AI provider is declared: neither the add-in nor the server calls one, and no API key is shipped. The MCP client may send results to its own provider under the user's agreement with it.

## Tool justification

Every tool is listed in the [tool reference](tools.md) with its access class, file system access, network access, whether it is irreversible and whether it needs a confirmation token.

| Group | Tools | Why it is needed |
| --- | --- | --- |
| Model reading | `ping`, `document_info`, `documents`, `ui_state`, `list_instances`, `list_catalog`, `aggregate_elements`, `query_elements`, `element_details`, `list_relations`, `shared_coordinates` | Let the assistant find out what is in the model before it answers or acts. |
| Views and schedules | `list_views`, `view_info`, `view_summary`, `view_elements`, `schedule_data`, `capture_elements`, `export_view` | Read what a view shows and return an image as evidence. |
| Quality checks | `model_health`, `parameter_fill_check`, `list_warnings`, `view_warnings`, `family_audit`, `links_status`, `compare_link_datums`, `model_snapshot` | Coordinator checks without changing the model. |
| Multi-model audit | `batch_start`, `batch_status`, `batch_fetch`, `batch_cancel`, `build_report`, `issue_register`, `jobs`, `nwc_settings_check` | Read-only review of many models and Excel reports. |
| Navigation | `select`, `show`, `isolate`, `activate_view`, `activate_document`, `close_views`, `override_graphics`, `set_view_visibility` | Show the user what the assistant is talking about. |
| Editing | `move`, `rotate`, `copy`, `mirror`, `set_parameter`, `update_parameters`, `change_type`, `delete`, `run_actions`, `undo_last` | Make named, undoable changes the user asked for. |
| Creation | `create_wall`, `create_mep_run`, `place_family`, `place_families`, `load_family`, `create_view`, `duplicate_view`, `apply_view_template`, `create_sheet`, `place_views_on_sheet`, `walls_from_cad`, `link_cad`, `edit_families` | Create the elements and documentation the user asked for. |
| Documents and files | `open_document`, `new_document`, `close_document`, `save_document`, `sync_document`, `remove_links`, `align_link_datums`, `export`, `export_nwc`, `process_models`, `cancel_job` | Document lifecycle and hand-over files. Irreversible or file-overwriting calls need a confirmation token. |
| Code execution | `execute_code` | Covers tasks that no fixed tool handles. Unsandboxed, token-gated, refused in read-only mode, and removable by policy. |

All modifying tools are refused in read-only mode. Tool names and descriptions do not change after installation; the server registers a fixed list.

## Server runtime

The MSI installers ship the server as a self-contained Windows executable (`revit-model-mcp.exe`, a PyInstaller folder with its own Python runtime and the locked dependencies) under `%ProgramFiles%\Model MCP\server` (multi-user) or `%LocalAppData%\Programs\Model MCP\server` (single-user). The user needs no Python and no uv, and the executable never starts uv or contacts PyPI. The bundled Python and package licenses are in the `licenses` folder next to the executable and in [THIRD-PARTY-NOTICES](https://github.com/sharafutdinovdi/revit-model-mcp/blob/main/THIRD-PARTY-NOTICES.md).
The add-in bundle and the Claude Desktop `.mcpb` still start the server through uv.
