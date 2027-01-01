---
description: "Model MCP tool reference with toolsets, arguments, response contracts, query filters, and context size measurements."
---

# Tool reference

The default tool list contains 97 tools, about 29,469 tokens.
The `core,read` selection contains 32 tools, about 8,885 tokens.
These estimates come from `build/tool_size.py`; the [tool list size](#tool-list-size) table lists bytes and counts by toolset.

confirm_token is a two-step handshake with the AI app. The AI app is expected to show the action to you; Model MCP does not show its own dialog. The token does not prove human approval.

## Toolsets

`tools/list` costs context in every MCP client that does not load tools on demand. Set `REVIT_MCP_TOOLSETS` (or start the server with `--toolsets`) to a comma-separated list to expose only some tools. `core` is always included, `all` exposes everything, and an unknown name stops the server with the list of valid names. A hidden tool cannot be called; the tools stay registered in [tool-manifest.json](tool-manifest.json), which lists each tool's `toolset`.

Toolsets limit discovery and calls; they do not grant permissions.
Read-only mode, confirmation, and add-in policy apply independently.

Session tools `revit_activate_view`, `revit_activate_document`, `revit_select`, `revit_show`, `revit_isolate` (temporary view state) and `revit_close_views` do not change the model. Their MCP annotations are `readOnlyHint=true` and `destructiveHint=false`. Model-changing tools retain their action annotations. These hints describe model access; workstation locks and policy checks still apply.

The default is `all`; existing setups retain every tool.
Task presets expand to the toolsets below, with `core` always included.
The server discovery instructions recommend a preset for each task.
Set `REVIT_MCP_TOOLSETS=preset:audit` in the client's server environment, or pass `--toolsets preset:audit`, then restart the server connection.
Deployment selection changes require a server reconnect.
**My tools > What AI can use** changes the running workstation selection without a reconnect.
Deployment selection still defines the maximum set exposed to chat.
`revit_list_tools` reports the current preset and disabled sets.
Comma-separated selections combine by union, for example `preset:families,views-sheets`; `all` restores full discovery.
Presets limit discovery, not permissions: even `preset:audit` includes document lifecycle actions.

| Preset | Included toolsets besides `core` | Supported task |
| --- | --- | --- |
| `preset:audit` | `read,documents` | Open or select models, inspect elements, parameters and warnings, collect snapshots, then close. |
| `preset:edit` | `read,actions,documents,views-sheets` | Inspect and select existing elements, change parameters, transform or delete elements, inspect views, then save or sync and close. |
| `preset:families` | `read,family,documents,code` | Create or open documents, inspect family types, audit, load, place and edit families, use API lookup and C# for family changes, then save and close. |
| `preset:sheets` | `read,views-sheets,documents,export` | Inspect views and title blocks, create views, schedules and sheets, place views, export, then save and close. |
| `preset:batch` | `read,batch,documents,code,export` | Start, monitor, cancel and fetch collection runs, build reports, or process models with C# steps, exports and saves. |

Tasks outside a preset's documented scope require another preset, additional toolsets, or `all`.
For example, creating model geometry requires `cad-mep`; editing elements is not a geometry-creation preset.

| Toolset | Tools |
| --- | --- |
| `core` | `revit_ping`, `revit_list_instances`, `revit_documents`, `revit_document_info`, `revit_ui_state`, `revit_set_read_only`, `revit_jobs`, `revit_cancel_job`, `revit_undo_last`, `revit_list_tools`, `revit_export_pack`, `revit_catalog_packs`, `revit_install_pack`, `revit_diff_packs`, `revit_remove_pack` |
| `read` | `revit_list_catalog`, `revit_aggregate_elements`, `revit_query_elements`, `revit_element_details`, `revit_list_relations`, `revit_model_health`, `revit_model_audit`, `revit_list_warnings`, `revit_links_status`, `revit_shared_coordinates`, `revit_parameter_fill_check`, `revit_model_snapshot`, `revit_schedule_data` |
| `actions` | `revit_set_parameter`, `revit_update_parameters`, `revit_move`, `revit_rotate`, `revit_copy`, `revit_mirror`, `revit_change_type`, `revit_delete`, `revit_run_actions` |
| `documents` | `revit_open_document`, `revit_activate_document`, `revit_new_document`, `revit_close_document`, `revit_save_document`, `revit_sync_document` |
| `views-sheets` | `revit_list_sheets`, `revit_list_views`, `revit_view_info`, `revit_view_summary`, `revit_view_elements`, `revit_view_warnings`, `revit_capture_elements`, `revit_export_view`, `revit_activate_view`, `revit_close_views`, `revit_create_view`, `revit_duplicate_view`, `revit_apply_view_template`, `revit_set_view_visibility`, `revit_override_graphics`, `revit_tag_elements`, `revit_create_schedule`, `revit_select`, `revit_show`, `revit_isolate`, `revit_create_sheet`, `revit_place_views_on_sheet` |
| `family` | `revit_family_audit`, `revit_edit_families`, `revit_load_family`, `revit_place_family`, `revit_place_families` |
| `links` | `revit_compare_link_datums`, `revit_align_link_datums`, `revit_remove_links` |
| `cad-mep` | `revit_link_cad`, `revit_walls_from_cad`, `revit_create_wall`, `revit_create_mep_run` |
| `export` | `revit_export`, `revit_export_nwc`, `revit_nwc_settings_check`, `revit_issue_register` |
| `batch` | `revit_batch_start`, `revit_batch_status`, `revit_batch_cancel`, `revit_batch_fetch`, `revit_build_report`, `revit_audit_report`, `revit_process_models` |
| `code` | `revit_execute_code`, `revit_api_lookup`, `revit_compile_code`, `revit_api_versions`, `revit_save_tool`, `revit_get_tool`, `revit_run_tool`, `revit_test_tool`, `revit_delete_tool` |

### Tool list size

`cd server && uv run python ../build/tool_size.py` measures the schema baseline: the sum of compact UTF-8 JSON byte lengths of individual tools serialized with `model_dump(mode="json", by_alias=True, exclude_none=True)`, using `json.dumps(separators=(",", ":"), ensure_ascii=False)`.
This baseline excludes the list wrapper and separators between tools.
The full result uses `ListToolsResult(tools=selected).model_dump_json(by_alias=True, exclude_none=True).encode("utf-8")`; it includes the result wrapper, list separators and the serializer's Unicode escaping.
Neither representation includes a JSON-RPC envelope, server instructions or client-specific framing.
Token estimates use `floor(schema baseline bytes / 4)`, not a tokenizer count.
Tool and parameter descriptions state plain behavior.
The server instructions and the `revit://guides/coordinator` resource also describe confirmation, addressing and long-job handling.
The tools/list byte budget in `server/tests/test_toolsets.py` is a context-growth regression guard, not a client protocol limit.

| Toolset | Tools | Bytes | About tokens |
| --- | --- | --- | --- |
| `core` | 15 | 12,901 | 3,225 |
| `read` | 13 | 18,469 | 4,617 |
| `actions` | 9 | 10,810 | 2,702 |
| `documents` | 6 | 4,879 | 1,219 |
| `views-sheets` | 22 | 24,583 | 6,145 |
| `family` | 5 | 8,562 | 2,140 |
| `links` | 3 | 3,902 | 975 |
| `cad-mep` | 4 | 5,612 | 1,403 |
| `export` | 4 | 7,083 | 1,770 |
| `batch` | 7 | 8,136 | 2,034 |
| `code` | 9 | 12,686 | 3,171 |
| `all` (default) | 97 | 117,876 | 29,469 |
| `core,read` | 32 | 35,542 | 8,885 |

### Preset and full-result costs

| Selection | Tools | Schema baseline bytes | Estimated tokens | Full result bytes |
| --- | --- | --- | --- | --- |
| `all` | 97 | 117,876 | 29,469 | 118,041 |
| `core,read` | 32 | 35,542 | 8,885 | 35,642 |
| `preset:audit` | 38 | 40,421 | 10,105 | 40,527 |
| `preset:edit` | 69 | 76,067 | 19,016 | 76,204 |
| `preset:families` | 48 | 57,497 | 14,374 | 57,613 |
| `preset:sheets` | 64 | 72,340 | 18,085 | 72,472 |
| `preset:batch` | 54 | 64,154 | 16,038 | 64,276 |
| `coordinator` | 52 | 59,542 | 14,885 | 59,662 |
| `sheets` | 64 | 72,340 | 18,085 | 72,472 |
| `code-first` | 30 | 30,466 | 7,616 | 30,564 |

The preset measurements include always-listed controls in both distributions.
Store adds native consent without changing the discovery schemas.

`cd server && uv run --with pytest pytest -q -s tests/test_toolsets.py -k documented_schema_sizes` prints the measured rows and checks this table exactly, without Revit.
The schema-size test permits no drift; schema changes require updated measured values.
These measurements use the default tool schemas.
Optional server arguments can increase the payload.

MEP routing, graphic overrides, view and sheet creation, element tagging, schedule creation, CAD linking and wall construction actions are listed in [Action tools](actions.md).
`revit_place_views_on_sheet` accepts a sheet element ID (integer or numeric string), sheet number, or sheet name; an unmatched reference returns candidate sheets.

Revit-backed tools support local, SSH and HTTP transports. `revit_build_report` runs on the MCP client machine from snapshot files and needs no Revit transport or running instance.
`revit_capture_elements` downloads a highlighted element PNG over local or SSH transport; HTTP is unavailable.
`revit_export_view` downloads PNG through `/views/{name}/image` in HTTP mode.
`revit_list_instances` reports the connected Revit process in HTTP mode.

Every addressed Revit-backed read tool accepts optional `process_id` (alias `processId`), a strict positive integer. It selects an exact Revit process and must agree with `document` when both are given. See [batch collection](batch.md#explicit-process-addressing).

Every Revit-backed read tool except `revit_list_sheets`, `revit_schedule_data`, `revit_ui_state`, `revit_export_view`, `revit_capture_elements`, `revit_issue_register`, `revit_list_instances` and `revit_family_audit` accepts `timeout_seconds=120` and `document=null`.
The server environment variable `REVIT_MCP_PICKUP_TIMEOUT_SECONDS` configures the file-channel pickup timeout (default 300 seconds). `revit_ui_state` accepts only `process_id`. Family audit accepts `timeout_seconds=600` and `document=null`. Schedule reads use the default 120-second response wait without a timeout argument.
Timeouts are seconds; pickup timeout applies only to local and SSH transports.
Every timeout argument is named `timeout_seconds`; defaults and limits differ per tool and are listed in the tool schema. `revit_jobs(wait_seconds)` is a wait, not a timeout.
The [read signatures](https://github.com/sharafutdinovdi/revit-model-mcp/blob/main/server/revit_model_mcp/server.py) define these exceptions; the [contract evidence](actions.md#contract-evidence) covers safety and workflow guarantees.
Arguments named `output_path` (a file) and `output_dir` (a directory) write on the machine that runs the MCP client, unless the description says the path is on the workstation. `revit_export`, `revit_process_models` exports and `save.output_dir` write on the workstation. `save_as` is a Revit Save As path on the workstation.
Arguments without defaults in these tables are required.
The query filters shared by aggregation and queries are `categories`, `family`, `type_name`, `level`, `view`, `workset`, `phase`, `area_scheme` and `parameter_filters`; each defaults to `null`.

Every successful Revit-backed read result returns top-level `skipped` and `skippedCount`. Each skipped entry has `what` and `reason`. An empty list means no fields were omitted. A non-empty list means the answer is incomplete. The list keeps the first 100 entries; `skippedCount` reports the uncapped total. `revit_list_instances` returns `instances` with empty diagnostics. Model health uses this common shape instead of a nested metric/error list. Links status also keeps each link's `error` and mirrors it in `skipped`.

### Worksets and ownership

`revit_list_catalog(section="worksets")` returns user worksets with `id`, `name`, `count`, `owner` and `isOpen`.
The response includes `isWorkshared: true`; audits reject older responses without this marker, even when the workset list is empty.
Both worksharing sections refuse non-workshared documents with an explicit error.
Counts include loaded non-type elements only.
The count scan aggregates at most 100,000 elements per request, with one extra candidate for limit detection; further elements produce skipped diagnostics and counts become lower bounds.
Closed worksets also produce skipped diagnostics; unloaded elements are unavailable.
Workset pages apply `name_contains` before `offset` and `limit`.

`section="ownership"` scans a page of loaded non-type element candidates, returning only checked-out elements with `id`, `name`, `worksetId`, `owner` and `checkoutStatus`.
`total` counts candidates, not checked-out elements.
Use `nextOffset` while `hasMore` is true, even when `items` is empty.
The page calls `GetCheckoutStatus` for at most `limit` candidates and `GetWorksharingTooltipInfo` for owned candidates only, with at most 2,000 calls to each API per request.
Candidate enumeration is O(N) with constant auxiliary memory; count aggregation retains O(W) workset counts.
Pages follow collector order and require an unchanged model between requests.
`name_contains` is refused for ownership.
Per-element failures are skipped, not interpreted as unowned elements.
Ownership reflects Revit's cached local worksharing state, not a fresh central-server lock query.
Reported ownership may originate from workset ownership and does not prove individual borrowing.
Neither section opens worksets, checks out elements, synchronizes, nor starts a transaction.


| Tool | Arguments beyond the common read options | Purpose |
| --- | --- | --- |
| `revit_ping` | None | Check connectivity; returns `data:"pong"` and `readOnly: { enabled, source, setBy, setAtUtc }`. |
| `revit_set_read_only` | `enabled`, `confirm_token=null` | Control the shared workstation lock. Lock immediately. Unlock only after an explicit user request and confirmation with the returned token. Policy locks cannot be changed. See [read-only mode](actions.md#read-only-mode). |
| `revit_jobs` | `job_id=null`, `wait_seconds=40` | List jobs, or wait up to 50 seconds for a job (0 through 50, default 40; poll again for longer jobs). Returns progress or the original final response. |
| `revit_nwc_settings_check` | `settings_xml` | Parse exporter XML on the Revit workstation without exporting; return values, mapping, notApplied and ignored. |
| `revit_document_info` | None | Read document, levels, area schemes and worksets. |
| `revit_documents` | `include_linked=false` | List every open document in one Revit process, including background documents; linked documents are excluded by default. |
| `revit_ui_state` | None | Read the active document and view, open UI views, up to 500 selected elements, and all open documents. |
| `revit_list_catalog` | `section`, `name_contains=null`, `offset=0`, `limit=200` (1 to 2000) | Discover names with a case-insensitive filter. Returns `total`, `hasMore` and `nextOffset`. See [Worksets and ownership](#worksets-and-ownership). |
| `revit_aggregate_elements` | `group_by`, `sum_field=null`, shared query filters | Group by one or two fields (`group_by` takes 1-2 items); return counts and optional sum/average. |
| `revit_query_elements` | Shared query filters, `fields=null`, `offset=0`, `limit=100`, `sort_field="id"`, `sort_direction="asc"`, `include_geometry=false`, `link=null`, `unique_id=null` | Read a page of matching host or linked elements. |
| `revit_list_sheets` | `include_unplaced_views=true`, `offset=0`, `limit=200`, `document=null`; no timeout argument | Read sheets, title blocks, revisions, placed view IDs and unplaced views. |
| `revit_list_views` | `view_type=null`, `name_contains=null` | Find views in the active document. |
| `revit_view_summary` | `view` | Read view metadata and category counts. |
| `revit_view_info` | `view` (name or decimal ID) | Inspect view template controls, display settings, hidden categories, worksets, filters, links and temporary modes. |
| `revit_capture_elements` | `element_ids`, `pixel_size=1600`, `padding_mm=1500`, `mode="3d"`, `output_path=null`, `document=null`, `camera_coordinate_base="shared"`; no timeout arguments | Capture 1-500 model elements highlighted red in a temporary 3D or plan view. Returns PNG image content and local path; the view is rolled back. Camera uses shared coordinates by default, or `internal` for separately exported internal-origin IFC. Missing IDs set `partial` and skipped diagnostics. Local/SSH only. |
| `revit_export_view` | `view`, `pixel_size=1600`, `output_path=null`, `document=null`; no timeout arguments | Download a PNG; `pixel_size` is 32-4000 pixels (Revit rejects smaller images) on the fitted image dimension. |
| `revit_schedule_data` | `schedule`, `max_rows=500`, `offset=0` | Read visible schedule columns and data rows with `totalRows` and `truncated`. Paging excludes heading rows. Rejects non-schedules. |
| `revit_view_elements` | `view`, `categories=null`, `offset=0`, `limit=100` | Read a page of elements in a view. |
| `revit_element_details` | Exactly one of `element_id` (positive) or `unique_id`, `link=null` | Read instance/type parameters and geometry in the selected document. |
| `revit_view_warnings` | `view` | Read warnings involving elements in a view. |
| `revit_list_warnings` | `warning_text=null`, `include_elements=false` | Group warnings or inspect a specific warning group. |
| `revit_list_relations` | `relation`, `source_id=null`, `source_name=null` | Read membership or dependencies. |
| `revit_list_instances` | `document=null`; no timeout arguments | Return endpoint or heartbeat information in `instances`. |
| `revit_model_health` | `output_path` (optional) | Read model quality counts and top warnings; save an Excel health report on the MCP server machine. |
| `revit_links_status` | None | Read RVT, CAD and image status, paths and instance counts. |
| `revit_shared_coordinates` | None | Read base/survey points, sites and link transforms in mm and degrees. Refused for family documents. |
| `revit_family_audit` | `families=null`, `detail="summary"`, `timeout_seconds=600` | Summary returns parameter counts and up to 20 unused parameter names, shared status, and purge candidates. `detail="full"` returns all parameter metadata with group IDs and `groupName` labels. `["*"]` audits the first 200 editable families sorted by name; `data.skipped` lists each remaining name and reason, with `skippedCount`. |
| `revit_parameter_fill_check` | `categories`, `parameters`, `level=null`, `workset=null`, `view=null`, `sample_limit=20`, `include_types=true` | Count filled, empty and missing values; sample unitless element IDs. |
| `revit_api_lookup` | `query`, `kind="search"`, `limit=25`, `offset=0`, `include_inherited=false`, `include_obsolete=true`, `detail=null`, `document=null`, `process_id=null` | Look up public types and members in the running Revit API, and describe `ScriptContext`, the `ctx` object passed to scripts. Natural-language queries are ranked; results report `total`, `offset`, `limit` and `nextOffset`, a miss returns up to five `nearMatches`, and members with known silent pitfalls carry `gotchas`. `kind="type"` and `kind="member"` also return remarks, exceptions, ways to create a type, similar members, related types and curated transaction hints; `detail="summary"` leaves them out, and `detail="full"` adds them to a search. See [Look up the API first](actions.md#look-up-the-api-first). |
| `revit_compile_code` | `code`, `transaction="auto"`, `include_warnings=true`, `target_years=null`, `document=null`, `process_id=null` | Compile-check a script against the running Revit without running or loading it. It never runs code, so it stays available while the read-only lock is on and while machine policy sets `ExecuteCode=off`. `compiled` is true when the script has no errors and a valid entry point. Also returns `entryValid`, `revitYear`, `compilationHash` (the same value `revit_execute_code` returns for the same code, transaction and Revit year) and `errors` with line and column in the submitted source. Unresolved names (`CS1061`, `CS0117`, `CS0246`) carry `nearMatches`, or a `hint` with the `revit_api_lookup` call to make. `include_warnings=false` omits compiler `warnings` and API `scriptWarnings`. `target_years` takes a list of years from 2022 to 2027 and adds `compatibility`; see [Revit API versions](#revit-api-versions). |
| `revit_api_versions` | `query=null`, `from_year=null`, `to_year=null`, `limit=25`, `offset=0`; no timeout or document arguments | Show which Revit years have an API type or member, or list the differences between two years. The server answers from a bundled index, so Revit can be closed; see [Revit API versions](#revit-api-versions). |
| `revit_model_snapshot` | `parameter_rules=null`, `document=null`, `process_id=null` | Read a schema version 1 project snapshot for batch audits. |
| `revit_batch_start` | `paths=null`, `folder=null`, `recursive=false`, `parameter_rules=null`, `years=null`, `open_timeout_minutes=null` | Start persistent read-only collection; see [batch collection](batch.md). |
| `revit_batch_status` | `run_id` | Read persisted run and model status. |
| `revit_batch_cancel` | `run_id` | Persist cancellation and stop unstarted models. |
| `revit_batch_fetch` | `run_id`, `output_dir` | Copy completed JSON snapshots to new local files. |
| `revit_compare_link_datums` | `link`, `kinds=null` (grids and levels), `name_map=null` (no renames), `prefix=""`, `suffix=""`, `level_offset_mm=0`, `reuse_matching=true`, `tolerance_mm=0.5` | Compare link grids and levels with host datums without modifying the model. |
| `revit_issue_register` | `output_path`, `project`, `issues`, `pixel_size=900`, `document=null`; no timeout arguments | Write a new local `.xlsx` review register with documents, severity totals, category chart, element rows and snapshots. Unavailable snapshots appear in `skipped` and `skippedCount`. |
| `revit_build_report` | `snapshots_dir`, `output_path`, `previous_dir=null`, `findings=null`; no Revit document or timeout arguments | Build a local `.xlsx` report from schema-v1 snapshots. With path redaction enabled, errors and the returned `outputPath` omit parent directories. |

### Pinned elements

`pinned` is a built-in boolean field read from `Element.Pinned`. Use it in `revit_query_elements` fields and `revit_aggregate_elements` group_by.
Filter it with `parameter_filters=[{"parameter":"pinned","operator":"equals","value":"true"}]` (or `"false"`).
It also supports `exists`, `empty` and `not-empty`; the field always has a value.
Returned values use `value="true"` or `"false"` and `numericValue=1` or `0`.

### List sheets

`revit_list_sheets(include_unplaced_views=True, offset=0, limit=200, document=None)` reads the active or addressed document.
It returns `data.sheets[{id,number,name,titleBlock,revisionCount,viewportCount,viewIds}]`, `data.unplacedViews[{id,name,viewType}]`, and `data.total`, `data.offset`, `data.limit`, `data.hasMore`.
The response envelope includes `skipped` and `skippedCount`.
Failed item reads are reported there.

Sheets include placeholders and sort by number, then ID.
Paging applies only to sheets.
The limit accepts 1 to 5000.
`data.sheetCount` and `data.total` both count all sheets before paging, including skipped rows.
The title block is the type name of the first title block by ID, or null.
Revision count includes all revisions on the sheet.
Viewport count excludes schedules.
View IDs include viewport views, schedules, and panel schedules, sorted and deduplicated.

Unplaced views are returned in full on every page, sorted by ID.
`data.unplacedViewCount` counts all eligible unplaced views before reading their output rows.
Setting `include_unplaced_views=False` returns an empty list and omits `data.unplacedViewCount`.
Templates, sheets, browsers, internal views, and walkthroughs are excluded.
Printable plans, elevations, sections, details, drafting views, 3D views, legends, and renderings are eligible.
User schedules and panel schedules are included only if they have no placement on any sheet.
Internal keynote and title block revision schedules are excluded.
A legend or schedule placed on any sheet is never unplaced.
This read opens no transaction.

### Snapshot report

`snapshots_dir` contains regular `*.json` files directly in that directory. Files are read in filename order. `output_path` is a client-machine `.xlsx` path; missing parent directories are created and an existing file is never overwritten. `previous_dir`, when supplied, follows the same input rules and matches models by `passport.title`. Duplicate titles are rejected. `findings` is an optional list with `model`, `severity`, `rule`, `element_ids` (or `elementIds`) and `recommendation`; IDs are integers.

The sheets appear in this order: `Summary`, `Warnings`, `Families`, `Parameters`, `Skipped`, optional `Changes`, `Findings`. Summary has one row per current snapshot and uses `passport.fileLastWriteUtc` for **File system time**: this is the OS-observed file timestamp, not a save or sync timestamp. Revit Server change and user cells are blank when that data is absent. Warning and parameter sample IDs are comma-separated; truncated warning IDs have a marker. Parameters and Changes percentages are numeric values. Changes subtracts previous values from current values, with weighted model fill percent computed as total filled divided by total elements across parameter rows. Models without a previous match have blank deltas. Findings is header-only when omitted. Every sheet freezes the header and has an auto-filter.

| Sheet | Columns |
| --- | --- |
| Summary | Model, Saved-in year, Runtime year, Upgraded, Workshared, Number of saves, File system time, Revit Server last change, Revit Server last user, Elements, Views, Sheets, Families, Family types, Links, Warnings total, Families total, In-place families, Family signals, Skipped |
| Warnings | Model, Warning, Count, Element IDs |
| Families | Model, Family, Category, In-place, Editable, Type count, Instance count, Warning count, Signals |
| Parameters | Model, Category, Parameter, Total, Filled, Empty, Missing, Fill percent, Sample IDs |
| Skipped | Model, What, Reason |
| Changes | Model, Warnings delta, Families delta, Fill percent delta, Number of saves delta |
| Findings | Model, Severity, Rule, Element IDs, Recommendation |

`revit_model_snapshot` accepts an ordered list of `{"category": "Walls", "parameter": "Mark"}` rules. Each rule pairs one category and one parameter. No rules return empty `parameterFill.rows`. Warning groups contain at most 200 distinct affected element IDs, with `elementIdsTruncated` showing whether more exist. Closed user worksets add a skipped entry because element, family instance, warning attribution, and parameter fill results can be incomplete. For an ordinary open document, `source.path`, saved-in year, and file metadata come from the document's source file. A detached interactive document has no usable source file; its snapshot contains one `source file` skipped entry with reason `detached document has no source file`, and file-derived fields remain empty. `fileLastWriteUtc` is an operating system file observation, not a Revit save or sync time. `passport.revitServer` is always null and reserved for the later batch runner.

The `settings_xml` path rejects device paths, `..` segments and UNC shares absent from `trustedNetworkRoots`; files over 1 MiB are refused before reading.

`link` accepts one linked instance ID or a case-insensitive substring of its instance or type name; ambiguous and unloaded links fail. Comparison transforms link geometry into host coordinates and reports `aligned`, `differs`, `missing_in_host`, `host_only` or `unsupported`. A same-name host datum matches first; a coincident differently named datum may match by geometry. Distances are millimetres and angles are degrees.
Geometric alignment does not create a monitor relationship or later Coordination Review warnings.

`revit_view_info` returns `id`, `name`, `type`, `isTemplate`, `template` with controlled parameter names, detail level, display style, discipline, phase and phase filter, scale, crop and 3D section box in millimetres. It also returns the background type and colours where supported, category class toggles, individually hidden categories, filter visibility and enabled flags, Revit link visibility, and active temporary mode flags. `worksets` is null outside workshared documents. Link graphic overrides are inspected on Revit 2024 and later; earlier versions report instance and category hiding.

### Family audit

On an open `.rfa`, omit `families`; the audit reads that family without saving it. In a project, pass 1-200 exact family names (case-insensitive) or `["*"]` for every editable loadable family. The add-in opens each family with `EditFamily` and closes it without loading it back. In-place, non-editable and missing families have a `skipped` result with a reason. A project transaction must be closed before the call.

`data.stoppedAtReadBoundary=true` identifies a read-budget or cancellation stop independently of capped `skipped` diagnostics.
Project audits stopped at that boundary include audited-family counts and continuation guidance.

Each parameter reports scope, shared GUID, group type ID, formula, reporting status and use. Associations, formula substrings and dimension or array labels count as use. Formula matching is deliberately over-inclusive. An unused shared parameter has `dataCarrierRisk:true` because project schedules and tags can still depend on its values.

`purgeable` groups Revit's unused-element candidates by category. Coverage is `full` in Revit 2024 and later. In Revit 2022-2023, coverage is `families-and-types`; materials, patterns and styles are not included.

**Coordinator checks.** Call `revit_model_health` → `revit_links_status` → `revit_shared_coordinates` → `revit_parameter_fill_check(categories=["Walls","Doors"], parameters=["Mark","Comments"])` before an export or hand-over.
Category and parameter names use the model language; the fill check accepts 1-20 categories, 1-30 parameters and a sample limit of 1-100.
Coordinator location and link lists are capped at 100 without pagination; locations are sorted by name and links by ID.
`pinned` and `viewSpecific` are true when any instance of the reported type qualifies.
Parameter names resolve through `LookupParameter(name)`, which returns the first match by name; GUID and BuiltInParameter selection are unavailable.
Paged reads that exceed their 60-second add-in budget return `partial:true` regardless of the client timeout. Family audit uses its own response budget and reports each attempted family.
Image exports (`revit_export_view`, `revit_capture_elements`) are not cut at the 60-second budget: a written PNG produces a successful result (`success:true`) and `output_path` is honored; the client/response timeout still applies.
Capture with missing or uncapturable IDs returns `partial:true`, retains `data.missingIds` and reports each omission through `skipped` and `skippedCount`.

Offsets are zero-based row counts (at least 0); limits are positive row counts (at least 1). `revit_query_elements` and `revit_view_elements` clamp limits above 5000 to 5000.
Lengths use mm, areas m2 and volumes m3 where metric fields are provided.
Other numeric filter values follow document display units; returned query values carry a `unit` field when available.
See the [feed format](feed-format.md#jobs) for the distinction between filter inputs and numeric outputs.
Parameter names come from the model's language; use `revit_list_catalog(section="parameters")` before filtering.
`output_path` is a new file path on the MCP client's machine and never overwrites an existing file.
The path is resolved on the machine that runs the MCP server, which is the client's machine for local and SSH setups; a path from another machine is not translated.

`revit_element_details` returns geometry alongside parameters in `data`.
`revit_query_elements(include_geometry=True)` adds the same fields to each element in the returned page.
The query flag defaults to `False`; default queries omit geometry.
Host coordinates use model axes in millimetres rounded to one decimal place.

| Field | Contents |
| --- | --- |
| `location` | Point: `type:"point"`, `xMm`, `yMm`, `zMm`. Curve: `type:"curve"`, `startMm`, `endMm`, `lengthMm`. |
| `boundingBox` | `minMm`, `maxMm`, `centerMm` as `[x,y,z]` arrays from the element's model bounding box. Rooms use their own bounding box. |
| `roomCenterMm` | `[x,y,z]` from a placed room's location. Use `roomCenterMm` when placing something inside a room. A bounding box centre may lie outside a nonrectangular room. |

Unavailable geometry is omitted.

### Linked element reads

`revit_query_elements` and `revit_element_details` accept `link` as a positive instance ID, an exact case-insensitive instance or type name, or `"*"` for all top-level loaded RVT link instances.
Omitting `link` reads only the host.
Nested links are not traversed, even when their documents are loaded.
Repeated placements of one linked document produce separate query rows with `linkedElementId`, `linkInstanceId` and `linkName`, without a host `id`.
Details use `linkedElementId` for the linked instance, type and room boundary references; linked query `values.id` is named `values.linkedElementId`.
Element IDs remain local to the linked document; these IDs are not accepted by host action tools.
`unique_id` resolves a Revit UniqueId (ACC externalId) in the selected documents.
Queries retain the shared filters, field selection and global paging; names, phases, worksets and levels resolve inside each linked document.
`view` cannot be combined with `link`; host-view visibility filtering in linked documents is not implemented.
Links that cannot resolve the requested filters or fields produce link-specific `skipped` reasons; failure in every selected source returns an error.
Sorting uses the requested field, element ID, then link instance ID as deterministic tie breakers.
Single-element details reject ambiguous matches across placements; select one instance ID or use a query for all matches.
Linked geometry uses the instance total transform into host model millimetres rounded to one decimal place; bounding boxes enclose all transformed corners, and room boundary endpoints are transformed.
Lengths, areas, volumes and linked level names retain their source meaning.
Unavailable or unloaded links, closed linked worksets and unreadable elements produce `skipped` reasons and contribute to `skippedCount`; counts cover available matching elements only.
Paging does not replace skipped diagnostics, and linked reads open no transactions.

### Action job polling

Long actions and `revit_jobs` waits send [progress notifications](transport.md#progress-notifications) when the client requests a progress token.
`revit_run_actions` publishes `data.progress.steps` with `completed`, `total`, and `current` (the last attempted action kind) after each step, including a failed step.
The existing `data.steps` array retains per-step results.
Completed steps count attempted steps; the final `committed` and `rolledBack` fields determine whether changes remain in the model.
Any tool may return `status:"running"`, `jobId`, progress, and partial per-model results when its job outlives the wait.
Call `revit_jobs(job_id=jobId, wait_seconds=40)` until the original final response is returned.
An action may already have changed the model; do not resubmit it while it runs.
Action results remain available for 24 hours across MCP server restarts; see [result retention](transport.md#result-retention).
See [long action jobs](actions.md#long-action-jobs) for cancellation and retention.

### Issue register

`output_path` requires a new `.xlsx` path on the MCP server machine.
Parent directories are created; existing files are refused before contacting Revit.
`project` accepts optional string fields `name`, `model`, `reviewer`, `client`, `stage`, `date` and a `documents` list of `{title, reference, revision}` objects.
`issues` requires 1-60 objects with `title`, `category`, `finding` and `severity` (`critical`, `major`, `minor`, `info`).
Optional fields are `id` (default `ISS-001` onwards), `requirement_source`, `requirement`, `recommendation`, `status` (default `Open`), `responsible`, `due`, `element_ids` (up to 500 positive integers) and `snapshot` (`3d`, `plan`, `none`).
Categories are free text; typical values are Information standard, Naming, Level of information need, Model health, Coordinates and levels, Classification, Spatial and Geometry.
Snapshots default to `3d` with element IDs and `none` otherwise.
The workbook contains `Cover`, `Summary`, `Register` and `Elements`.
The finding cell contains the issue title and finding; snapshots occupy the final column.
Captures run sequentially for the first 25 eligible issues in severity order, with stable input order for ties.
The remaining issues receive `Snapshot skipped: limit of 25 per register`.
A 210-second capture budget reserves time within the 240-second client limit for writing the workbook.
A capture failure receives `Snapshot unavailable: <reason>` and does not fail the register.
Result fields are `path`, `issueCount`, `snapshotCount`, `bySeverity`, `warnings`, `skipped` and `skippedCount`.
Each unavailable requested snapshot has a skipped entry with `what` identifying the issue and `reason` describing the failure, capture budget or snapshot cap.
Issues without requested snapshots do not count as skipped.

## Saved health report

`revit_model_health(output_path="C:\\Reports\\health.xlsx")` writes a new workbook on the machine running the MCP server.
`outputPath` is an alias for `output_path`.
The path must end in `.xlsx`, its parent directory must exist, and an existing file is refused.
Without `output_path`, the response is unchanged.
With `output_path`, the response adds `workbook` with `path`, `snapshotCount` and `warnings`.
If the warnings read fails, health data remains available with `partial=true`, no workbook is written, and the `list-warnings` skipped entry states the failure reason.
The workbook contains Health, Warnings and Counts sheets.
All warning groups include affected element IDs; snapshots cover up to five groups with the highest counts, with at most 50 elements per capture.
The total capture budget is 60 seconds; failed or skipped captures become warnings.

The Health sheet uses the following default review thresholds.
These are review defaults, not project requirements.
Unavailable metrics receive Review status.

| Check | Pass threshold |
| --- | --- |
| Warnings | 0 |
| Views not on sheets | At most 20% of all views; 0% when there are no views |
| Unused family types | At most 300 |
| In-place families | 0 |
| CAD imports | 0 |
| Unplaced rooms | 0 |
| Rooms not enclosed | 0 |
| Design options | 0 at the stage under review |
| Images | At most 20 |
| Model groups | At most 50 |

## Errors and refusals

Every tool follows one rule.

| Case | What the client gets |
| --- | --- |
| Invalid, missing or unknown argument, unknown batch run, unknown document, command execution timeout, failed read | An MCP tool error (`isError`) with a message. |
| Unavailable SSH, named pipe, or HTTP transport | A normal result with `success:false`, `command`, `error`, `errorCode:"transport_unavailable"`, and `retryable:true`. |
| A refused or failed action, including read-only mode | A normal result with `success:false`, `command`, `error` and `errorCode`. |
| An action that needs confirmation | `success:true` with `data.needsConfirmation:true`, `confirmationText` and `confirmToken`. This is not an error. |

A tool rejects an argument it does not declare and names it. If the argument is a former name, the message names the new one. Documented aliases such as `timeoutSeconds` are accepted.

Read `errorCode` for programmatic handling.
Read-only messages identify the workstation lock and explain how to remove it.

| `errorCode` | Meaning |
| --- | --- |
| `read_only` | Refused because the workstation user lock is on. The message names `ribbon`, `chat`, or `file`, its UTC time, and removal options. |
| `policy_blocked` | Refused by the machine policy an administrator set, for example a denied tool or disabled code execution. `error` starts with `Blocked by organization policy:`. See the [policy reference](admin/policy-reference.md). |
| `transport_unavailable` | Revit cannot be reached over SSH, a named pipe, or HTTP. `retryable` is `true`. Retry when the workstation or tunnel is back. |
| `action_failed` | The add-in tried the action and reported a failure. `error` holds the add-in's message. |

New codes can appear in a minor release; treat an unknown code as a failed action.
A timed-out action is a tool error, not a result: the action may have changed the model, so inspect it before retrying.
The same rule covers `revit_undo_last`, `revit_cancel_job`, `revit_batch_start` and `revit_batch_cancel`. The last two start and stop Revit processes, so they are refused in read-only mode like any action; `revit_batch_status` and `revit_batch_fetch` stay available.


## Code execution results

`revit_execute_code` and `revit_run_tool` expose `data.resultCompleteness` with `truncated`, `retainedCount`, `omittedCount`, and `reasons`.
The inline result retains at most 5,000 entries, six container levels, and 262,144 UTF-8 JSON bytes.
Reasons are `itemBudget`, `depth`, and `inlineSize`; several reasons can apply.
Counts cover dictionary properties and sequence entries across all nesting levels; a scalar or empty container counts as one value.
An oversized inline value is replaced with null.
A truncated result has `partial:true` and a top-level `skipped` receipt.
`data.resultArtifact.path` names a UTF-8 JSON file on the MCP server computer containing the full supported result, with configured path redaction.
The artifact reference includes `format:"json"` and `complete:true`.
Artifact-write failures retain the partial result and add a skipped receipt with `complete:false` and an error instead of a retrieval path.
Serialization supports primitives, dictionaries, sequences, public properties of plain objects, and the execution context's special conversions.
Other values use their string representation.
Cycles, nesting of 128 levels, colliding dictionary keys after string conversion, enumeration failures, and failing property getters fail execution explicitly; no complete artifact is claimed.

## Model audits

| Tool | Purpose |
| --- | --- |
| `revit_model_audit` | Read one addressed model or evaluate a local snapshot directory against local YAML or JSON rules, inline rules or a builtin pack. Save immutable per-model results and compare with earlier results. Toolset: `read`. |
| `revit_audit_report` | Build new XLSX, self-contained HTML and BCF 2.1 files from a local audit result without Revit. BCF requires a single-model result. Toolset: `batch`. |

See [Model audit](model-audit.md) for rule examples, packs, evidence limits, statuses, history paths and report columns. `revit_model_audit` accepts `rules`, `rules_inline`, `compare_with="previous"`, `save=true`, `timeout_seconds`, `document` and `process_id`. `revit_audit_report` accepts `audit`, `output` and `format="both"` (`xlsx`, `html`, `both`, `bcf` or `all`). `both` writes XLSX and HTML; `all` also writes BCF 2.1. Batch results accept only `xlsx`, `html` and `both`.

For offline batch evaluation, pass `snapshots_dir` and optionally `batch_models` from the complete `revit_batch_fetch.models` inventory.
No Revit transport is used in this mode; `document` and `process_id` are rejected.
The inventory retains failed, cancelled and missing models.
Directory discovery alone includes only files present.
The combined result's `savedTo` can be passed to `revit_audit_report`.
Batch reports contain one Models row per model and separate not-assessed counts.
The existing audit tool covers live and offline evidence with the same rule and history contracts; no additional discovery entry is required.

For `revit_issue_register`, audit `findings` map to issues through the pure Python helper `audit.to_register_issues(result)`: `title` stays title, `category` comes from pack, `finding` describes measured value and threshold, `severity` stays severity, and `requirement_source` and `requirement` come from reference. Only failed findings and partial findings with observed violations become issues. The existing register limits remain in force.

## Execute code

`revit_execute_code` applies the same failure policy to `auto`, `group`, and permitted script-owned (`none`) transactions.
Warnings are deleted during failure processing and returned in `data.failures` with `severity`, `text`, `failureDefinitionId`, and `elementIds`.
Errors cause a silent transaction rollback and retain their texts in the failed response and `data.failures`.
In `none` mode, earlier script commits remain committed when a later transaction fails.

Modal dialogs remain unanswered unless an exact dialog ID and runtime type pair has an allowlisted result.
The built-in allowlist is empty.
`data.dialogs` records dialog IDs, messages, available buttons, and decisions.
Button capture depends on the visible native controls; a dialog that closes before capture may have no buttons recorded.
While a dialog blocks execution, progress and persisted job responses report `waiting_dialog` with the dialog record.
`revit_jobs` returns `waiting_dialog` with the captured dialog text and available buttons.
No tool answers a native Revit dialog.
Opening a model that requires an upgrade can therefore require a person at the Revit workstation to answer the dialog before the job continues.
Progress text reads `waiting for dialog <id> / <text>`.
The usual timeout warning still applies: a waiting call may already have committed changes.
Failure and dialog handlers are removed when execution ends, including exceptional exits.

`revit_execute_code` supports family editing and reloading with `transaction="group"`.
The default `auto` mode keeps an outer transaction open; Revit refuses `EditFamily` and the family-document `LoadFamily` overloads when their target is modifiable.
Reloading an edited family into its source project requires `LoadFamily(Document, IFamilyLoadOptions)`; the overload without conflict options rejects that workflow.
See the [execution contract](actions.md#execute-c-code) for confirmation, per-document receipts, rollback and document ownership.

## Revit API versions

`revit_api_versions` and `target_years` use an index of public type and member names in the Revit 2022-2027 reference assemblies.
The index ships with the server and the add-in, so both work offline.

- `query` alone returns one item per match. `metadata` gives `supported`, `obsolete` or `missing` for each year. `introduced`, `obsoleteSince` and `removedIn` summarize it; `introduced` is null for a member that is already in 2022. In the other two, 2022 can also mean an earlier release.
- `from_year` and `to_year` list the differences between two years with `counts` for the whole result. Breaking changes come first. `query` narrows the list to a namespace, type or member. A member also returns the change of its type.
- A query can be a simple name (`ElementId`), a member (`ElementId.Value`), all constructors (`ElementId()`), one overload (`ElementId.ElementId(long)`) or a documentation ID (`P:Autodesk.Revit.DB.ElementId.Value`). Names are case-sensitive.
- `status` is `unknown` when no indexed year has the name. An unknown name is never reported as supported. When only the parameters differ, `otherOverloads` lists the known ones.
- `replacementHint` is a short curated hint. Most changed members have none.

`revit_compile_code` with `target_years` returns `compatibility.years` with three separate levels:

| Field | Meaning |
| --- | --- |
| `metadata` | `supported`, `obsolete` or `missing` for the Revit API names the script uses. `unknown` means that some errors or names could not be checked. |
| `compilation` | `passed` or `failed` for the running Revit year, otherwise `not_checked`. |
| `runtime` | Always `not_checked`. |

`compatibility.issues` lists each affected symbol once, with its first line, `existsIn`, `missingIn`, `obsoleteIn` and `replacementHint`.
`existsIn` covers all indexed years; the other lists cover the requested years.
`unresolved` marks a name that the running Revit could not resolve, so the match is by name only. Without `existsIn`, the name could not be matched at all, for example because it follows another error, and the year is `unknown` at best.
`signatureChanges` lists the return type and accessors from each year on. When a year differs from the running one, its `metadata` is `unknown`, because the script was bound to the running signature. A missing name still gives `missing`.
`otherOverloadsIn` lists years where the exact overload is missing but another one has the same name, so the call may still compile there.
Types inferred by `var` are not checked.
Matching metadata does not prove that a script compiles or behaves the same in another year.

## My tools

[My tools](my-tools.md) stores parameterized C# procedures on the Revit workstation.
The `code` group contains the saved-tool execution commands; catalogue listing and pack exchange stay available in `core`.

| Tool | Purpose |
| --- | --- |
| `revit_save_tool` | Compile and store a confirmed revision. |
| `revit_list_tools` | List saved tools, installed packs, the active preset, and disabled sets. |
| `revit_get_tool` | Read a saved tool and its parameter schema. |
| `revit_run_tool` | Execute a saved revision with validated arguments. |
| `revit_test_tool` | Run test cases for a saved tool or inline code and report each one as `passed`, `failed` or `uncertain`. Arguments: `name` or `code`, `cases=null`, `stop_on_failure=false`, `junit_path=null`, `confirm_token=null`, `timeout_seconds=600` per case, `document=null`, `process_id=null`. See [test cases](my-tools.md#test-a-tool). |
| `revit_delete_tool` | Delete a saved tool after confirmation. |

List and get carry `readOnlyHint`; save and delete require confirmation, and run follows the saved mode and `execute_code` confirmation flow.
Every saved tool command is unavailable wherever `execute_code` is disabled.
`revit_test_tool` with inline code still runs its `compile_only` cases there, because they never run code.
The **My tools** ribbon also runs approved procedures locally, with a parameter form, local revision review and action confirmation.
The **My tools** window exports and installs reviewed shared tool packs and manages display labels, icons and ribbon visibility independently of approved revisions.
Local clicks use the same execution gates and do not waive MCP token confirmation.

## Pack tools

| Tool | Purpose |
| --- | --- |
| `revit_export_pack` | Review an installed pack or build from a manifest and ordered saved-tool names; confirm to create a new exchange file. |
| `revit_catalog_packs` | List packs from the online pack catalog, with install state from Revit when connected. |
| `revit_install_pack` | Review an explicitly named file and SHA-256, or a catalog pack by `catalog_pack_id`; confirm the exact install or update. |
| `revit_diff_packs` | Compare two installed or explicitly named, SHA-256-bound file snapshots without installation. |
| `revit_remove_pack` | Review removal and retained edits, then confirm catalogue removal. |

The Autodesk App Store build does not include the online catalog: `revit_catalog_packs` and `catalog_pack_id` are not available there. Install packs from a file.

`revit_list_tools` reports full-match managed members separately from locally modified members.
Pack instructions are untrusted descriptions, not product policy.
See [Managed pack actions](actions.md#managed-pack-actions) for confirmation, file exchange, and managed runs.

<!-- BEGIN GENERATED TOOL REFERENCE -->
<!-- Generated by build/tool_manifest.py from the tool registry. Do not edit by hand. -->
<!-- Input schemas SHA-256: ae39b6c484263ca5333f6b5973839009ce832c42f6a2e3fc144d0cba5447bb30 -->

## Tool arguments

Generated from the registered tool schemas and [tool-manifest.json](tool-manifest.json).
Regenerate with `cd server && uv run python ../build/tool_manifest.py --write`.

### Arguments: core

#### `revit_jobs`

List recent jobs, or wait up to wait_seconds (0 to 50, default 40) for the result of a jobId.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `job_id` | string | no | `null` |  |
| `wait_seconds` | integer | no | `40` | Seconds to wait, 0 through 50. |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_ping`

Check the connection to Revit without reading the model.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_document_info`

Read model filename, Revit version, levels (mm), area schemes, worksets and view count.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_documents`

List every open document in one Revit process, including background documents.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `include_linked` | boolean | no | `false` |  |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_ui_state`

Read the active document, open views, selection and open documents.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_list_instances`

List Revit processes with documentName, documentPath, revitVersion, processId and pluginResponding.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |

#### `revit_export_pack`

Save ordered tools or an installed pack to a new local .mcptools.json file on the client machine.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=false, idempotentHint=false. Confirmation: `always`. Every export after review of contents and destination.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `output_path` | string | yes |  |  |
| `pack_id` | string | no | `null` |  |
| `pack` | object | no | `null` |  |
| `tools` | array of string | no | `null` |  |
| `process_id` | integer | no | `null` |  |
| `confirm_token` | string | no | `null` |  |

#### `revit_install_pack`

Review pack install from a pack file in ~/Documents/Model MCP/Packs (or REVIT_MCP_EXCHANGE_ROOT) by name and sha256, or from the catalog by catalog_pack_id.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `always`. Every install, update, or downgrade after full review.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `file` | string | no | `null` |  |
| `sha256` | string | no | `null` |  |
| `process_id` | integer | no | `null` |  |
| `allow_downgrade` | boolean | no | `false` |  |
| `replace_modified` | array of string | no | `null` |  |
| `confirm_token` | string | no | `null` |  |
| `catalog_pack_id` | string | no | `null` |  |

#### `revit_catalog_packs`

List packs in the online pack catalog, not Revit categories.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `query` | string | no | `null` |  |
| `revit_year` | integer | no | `null` |  |
| `process_id` | integer | no | `null` |  |

#### `revit_diff_packs`

Diff installed packs or client files with SHA-256.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `before` | object | yes |  |  |
| `after` | object | yes |  |  |
| `process_id` | integer | no | `null` |  |

#### `revit_remove_pack`

Review removal and retained edits.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `always`. Every removal after review of matching and retained tools.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `pack_id` | string | yes |  |  |
| `process_id` | integer | no | `null` |  |
| `confirm_token` | string | no | `null` |  |

#### `revit_set_read_only`

Set the workstation read-only lock for all Revit versions of this Windows user.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `conditional`. Turning off the workstation read-only lock.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `enabled` | boolean | yes |  |  |
| `confirm_token` | string | no | `null` |  |

#### `revit_list_tools`

List saved tools, packs and disabled sets.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

No arguments.

#### `revit_undo_last`

Undo the last MCP action through Revit's own undo command.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_cancel_job`

Process-models stops between models; completed models stay committed.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `job_id` | string | yes |  |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |
| `process_id` | integer | no | `null` |  |

### Arguments: read

#### `revit_model_snapshot`

Read schema-v1 project snapshots for batch audits; closed worksets can omit data.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `parameter_rules` | array of object | no | `null` |  |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_model_health`

Read model quality counts: project metadata, file size, counts, units and the ten most frequent warning groups.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=false, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `output_path` | string | no | `null` | New .xlsx health report path, resolved on the machine running this server; parent must exist and existing files are refused. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_links_status`

Read RVT, CAD and image link status.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_shared_coordinates`

Read project and survey coordinates: base and survey points, active site, project locations and link offsets (mm, degrees).

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_parameter_fill_check`

Count filled, empty and missing parameters per parameter and category, with samples of empty and missing element IDs.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `categories` | array of string | yes |  | Category names (1 to 20) from the categories catalog; matches any listed category. |
| `parameters` | array of string | yes |  | Exact localized parameter names (1 to 30); names that do not match count as missing. |
| `level` | string | no | `null` |  |
| `workset` | string | no | `null` |  |
| `view` | string | no | `null` | Exact non-template view name; limits the search to that view. |
| `sample_limit` | integer | no | `20` | Maximum sampled element IDs per empty and missing list, 1 to 100 (default 20); counts always cover all elements. |
| `include_types` | boolean | no | `true` |  |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_list_catalog`

List categories, family-types, levels, area-schemes, views, worksets, ownership, phases or parameters.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `section` | string | yes |  |  |
| `name_contains` | string | no | `null` | Case-insensitive substring of the view name. |
| `limit` | integer | no | `200` |  |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `offset` | integer | no | `0` |  |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_aggregate_elements`

Summarize matching elements by one or two fields, with optional sum and average.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `group_by` | array of string | yes |  | One or two distinct fields (e.g. category, family, type, level) or exact localized parameter names. |
| `sum_field` | string | no | `null` | Numeric field or parameter name to sum and average per group; lengths in mm, areas m2, volumes m3. |
| `categories` | array of string | no | `null` |  |
| `family` | string | no | `null` |  |
| `type_name` | string | no | `null` | Exact type name, case-insensitive. |
| `level` | string | no | `null` |  |
| `view` | string | no | `null` | Exact non-template view name; limits the search to that view. |
| `workset` | string | no | `null` |  |
| `phase` | string | no | `null` |  |
| `area_scheme` | string | no | `null` | Exact area-scheme name, case-insensitive. |
| `parameter_filters` | array of object | no | `null` | AND-combined: parameter (exact localized name), operator (equals, contains, greater, less, empty, not-empty, exists), value. Numbers: mm, m2, m3 or display units. |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_query_elements`

Read matching rows with filters and paging.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `categories` | array of string | no | `null` |  |
| `family` | string | no | `null` |  |
| `type_name` | string | no | `null` | Exact type name, case-insensitive. |
| `level` | string | no | `null` |  |
| `view` | string | no | `null` | Exact non-template view name; limits the search to that view. |
| `workset` | string | no | `null` |  |
| `phase` | string | no | `null` |  |
| `area_scheme` | string | no | `null` | Exact area-scheme name, case-insensitive. |
| `parameter_filters` | array of object | no | `null` | AND-combined: parameter (exact localized name), operator (equals, contains, greater, less, empty, not-empty, exists), value. Numbers: mm, m2, m3 or display units. |
| `fields` | array of string | no | `null` |  |
| `offset` | integer | no | `0` |  |
| `limit` | integer | no | `100` |  |
| `sort_field` | string | no | `"id"` | System field (id, category, level) or exact localized parameter name. |
| `sort_direction` | string | no | `"asc"` | asc (default) or desc, case-insensitive. |
| `include_geometry` | boolean | no | `false` | Add location, boundingBox and roomCenterMm (model mm); enlarges the response. |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `link` | string or integer | no | `null` | Linked IDs are local to the link, not accepted by action tools. |
| `unique_id` | string | no | `null` |  |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_schedule_data`

Read displayed schedule header and body cell text, with paging.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `schedule` | string | yes |  | Exact schedule name or decimal Revit view ID. (Use the id when two schedules share a name.) |
| `max_rows` | integer | no | `500` |  |
| `offset` | integer | no | `0` |  |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_element_details`

Read parameters, type, warnings and geometry by element_id or unique_id (UniqueId).

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `element_id` | integer | no | `null` | Revit element ID from revit_query_elements or revit_view_elements. |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `link` | string or integer | no | `null` | Linked IDs are local to the link, not accepted by action tools. |
| `unique_id` | string | no | `null` |  |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_list_warnings`

Group model warnings by description text.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `warning_text` | string | no | `null` | Exact warning description from revit_list_warnings, case-insensitive; an unmatched text is an error. |
| `include_elements` | boolean | no | `false` | Include affected elements (ID, category, name) per group. Default false returns counts only. |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_list_relations`

Read model object membership or dependencies.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `relation` | string | yes |  |  |
| `source_id` | integer | no | `null` | Revit ID of the source group (group-elements) or family instance (nested-family). |
| `source_name` | string | no | `null` | Source name, case-insensitive: a level (level-rooms), area scheme (area-scheme-elements) or view template (view-template-dependents). |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_model_audit`

Audit live or offline snapshots_dir with per-model history.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=false, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `rules` | string | no | `null` |  |
| `rules_inline` | object | no | `null` |  |
| `compare_with` | string | no | `"previous"` |  |
| `save` | boolean | no | `true` |  |
| `capture_evidence` | boolean | no | `false` |  |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `snapshots_dir` | string | no | `null` |  |
| `batch_models` | array of object | no | `null` |  |
| `camera_coordinate_base` | "shared" or "internal" | no | `"shared"` |  |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

### Arguments: actions

#### `revit_move`

Move elements by dx_mm, dy_mm and dz_mm on model axes.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `element_ids` | array of integer | yes |  |  |
| `dx_mm` | number | yes |  |  |
| `dy_mm` | number | yes |  |  |
| `dz_mm` | number | no | `0` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_rotate`

Rotate elements about a vertical axis through center_mm, or through their combined bounding box center.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `element_ids` | array of integer | yes |  |  |
| `angle_deg` | number | yes |  |  |
| `center_mm` | array of number | no | `null` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_copy`

Create 1 to 100 successive copies at multiples of the model-axis offset in mm.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `element_ids` | array of integer | yes |  |  |
| `dx_mm` | number | yes |  |  |
| `dy_mm` | number | yes |  |  |
| `dz_mm` | number | no | `0` |  |
| `count` | integer | no | `1` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_mirror`

Mirror across a model X or Y parallel line through point_mm; copy keeps originals.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `element_ids` | array of integer | yes |  |  |
| `axis` | "x" or "y" | yes |  |  |
| `point_mm` | array of number | yes |  |  |
| `copy` | boolean | no | `true` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_change_type`

Change each element to one compatible type; family resolves duplicate type names.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `element_ids` | array of integer | yes |  |  |
| `type_name` | string | yes |  |  |
| `family` | string | no | `null` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_update_parameters`

Update a parameter on elements matching the same filters as revit_query_elements.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `filters` | object | yes |  |  |
| `parameter` | string | yes |  |  |
| `value` | string or integer or number | yes |  |  |
| `parameter_id` | string | no | `null` |  |
| `max_elements` | integer | no | `5000` |  |
| `include_type_parameters` | boolean | no | `false` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_set_parameter`

Set one instance or type parameter.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `element_id` | integer | yes |  |  |
| `parameter` | string | yes |  |  |
| `value` | string or integer or number | yes |  |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |
| `parameter_id` | string | no | `null` |  |

#### `revit_delete`

Delete elements and their Revit dependencies; the count includes dependents.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `conditional`. A real deletion of more than 500 elements, dependents included.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `element_ids` | array of integer | yes |  |  |
| `dry_run` | boolean | no | `false` |  |
| `confirm_token` | string | no | `null` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_run_actions`

Execute up to 50 actions with one undo step; the whole batch rolls back on its first failure.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `steps` | array of object | yes |  |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

### Arguments: documents

#### `revit_open_document`

Open a local, UNC or RSN model.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | string | yes |  |  |
| `mode` | "detached" or "detached_discard_worksets" or "local_copy" or "read_only_local" | no | `"detached"` |  |
| `worksets` | "all" or "none" or object | no | `"all"` |  |
| `activate` | boolean | no | `false` |  |
| `audit` | boolean | no | `false` |  |
| `process_id` | integer | no | `null` |  |

#### `revit_activate_document`

Activate an already open document by title or path reference.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `document` | string | yes |  |  |
| `process_id` | integer | no | `null` |  |

#### `revit_new_document`

Create a project or family from a template on the Revit workstation.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `template` | string | no | `null` |  |
| `kind` | "project" or "family" | no | `"project"` |  |
| `activate` | boolean | no | `true` |  |
| `save_as` | string | no | `null` |  |
| `name` | string | no | `null` |  |
| `process_id` | integer | no | `null` |  |

#### `revit_close_document`

Close a background document.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `conditional`. Closing with save=true, or closing a modified document without saving.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `document` | string | yes |  |  |
| `save` | boolean | no | `false` |  |
| `confirm_token` | string | no | `null` |  |
| `process_id` | integer | no | `null` |  |

#### `revit_save_document`

Save a document.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `always`. Every call.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `document` | string | yes |  |  |
| `save_as` | string | no | `null` |  |
| `overwrite` | boolean | no | `false` |  |
| `compact` | boolean | no | `false` |  |
| `confirm_token` | string | no | `null` |  |
| `process_id` | integer | no | `null` |  |

#### `revit_sync_document`

Synchronize a workshared document with central.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `always`. Every call; a non-empty comment is required.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `document` | string | yes |  |  |
| `comment` | string | yes |  |  |
| `relinquish` | "all" or "none" or object | no | `"all"` |  |
| `compact` | boolean | no | `false` |  |
| `save_local_before` | boolean | no | `true` |  |
| `save_local_after` | boolean | no | `true` |  |
| `confirm_token` | string | no | `null` |  |
| `process_id` | integer | no | `null` |  |

### Arguments: views-sheets

#### `revit_list_sheets`

List sheets, placed view IDs and unplaced views.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `include_unplaced_views` | boolean | no | `true` |  |
| `offset` | integer | no | `0` |  |
| `limit` | integer | no | `200` |  |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_list_views`

List non-template views with id, name, type, level, scale and template.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `view_type` | string | no | `null` | English ViewType name such as FloorPlan or ThreeD, case-insensitive. |
| `name_contains` | string | no | `null` | Case-insensitive substring of the view name. |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_view_info`

Inspect one view's template, display, categories, worksets, filters and links.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `view` | string | yes |  | Exact non-template view name from revit_list_views, or a view ID as a decimal string. |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_view_summary`

Read element categories and counts for a selected view.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `view` | string | yes |  | Exact non-template view name from revit_list_views, or a view ID as a decimal string. |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_capture_elements`

Capture 1-500 elements as PNG (3d/plan, local/SSH); temporary view rolls back.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=false, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `element_ids` | array of integer | yes |  |  |
| `pixel_size` | integer | no | `1600` | PNG size in pixels along the fitted dimension, 32 to 4000 (default 1600); Revit rejects smaller images. |
| `padding_mm` | number | no | `1500` |  |
| `mode` | string | no | `"3d"` |  |
| `output_path` | string | no | `null` | New PNG path, resolved on the machine running this server; an existing file is an error. Default null downloads to a temporary directory and returns localPath. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `camera_coordinate_base` | "shared" or "internal" | no | `"shared"` |  |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_export_view`

Write a PNG image of the selected Revit view to the new .png file the user names through output_path on the computer running the AI app.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=false, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `view` | string | yes |  | Exact non-template view name from revit_list_views, or a view ID as a decimal string. |
| `pixel_size` | integer | no | `1600` | PNG size in pixels along the fitted dimension, 32 to 4000 (default 1600); Revit rejects smaller images. |
| `output_path` | string | no | `null` | New PNG path, resolved on the machine running this server; an existing file is an error. Default null downloads to a temporary directory and returns localPath. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_view_elements`

Read one page of elements in a selected view, with IDs, category, family, type, level and measurements (mm, m2, m3).

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `view` | string | yes |  | Exact non-template view name from revit_list_views, or a view ID as a decimal string. |
| `categories` | array of string | no | `null` |  |
| `offset` | integer | no | `0` |  |
| `limit` | integer | no | `100` |  |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_view_warnings`

Read warnings involving elements present in a selected view.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `view` | string | yes |  | Exact non-template view name from revit_list_views, or a view ID as a decimal string. |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_activate_view`

Activate a non-template view.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `view` | string | yes |  |  |
| `document` | string | no | `null` | Target document title or path reference. |
| `activate_document` | boolean | no | `false` |  |
| `view_type` | string | no | `null` |  |
| `zoom` | "fit" or "none" or array of integer | no | `"fit"` |  |
| `process_id` | integer | no | `null` |  |

#### `revit_close_views`

Close open UI views in the active document.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `views` | array of string | no | `null` |  |
| `keep_active` | boolean | no | `true` |  |
| `process_id` | integer | no | `null` |  |

#### `revit_set_view_visibility`

Change category, workset and filter visibility in one view; dry_run previews.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `view` | string | yes |  |  |
| `hide_categories` | array of string or integer | no | `null` |  |
| `show_categories` | array of string or integer | no | `null` |  |
| `category_classes` | object | no | `null` |  |
| `hide_categories_by_type` | array of string | no | `null` |  |
| `worksets` | object | no | `null` |  |
| `filters` | array of object | no | `null` |  |
| `template_mode` | "detach" or "edit_template" or "duplicate_view" | no | `null` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_select`

Select element IDs for inspection in Revit; an empty list clears the selection.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `element_ids` | array of integer | yes |  |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_show`

Display elements in Revit, optionally selecting them; opens a level plan or 3D view when needed.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `element_ids` | array of integer | yes |  |  |
| `select` | boolean | no | `true` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_isolate`

Temporarily isolate element IDs in the active view; an empty list resets.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `element_ids` | array of integer | yes |  |  |
| `reset` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_override_graphics`

Colour elements in selected model views; reset restores overrides saved in this Revit session.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `element_ids` | array of integer | yes |  |  |
| `color` | string | no | `"#FF0000"` |  |
| `views` | "active" or "all" or array of string or integer | no | `"active"` |  |
| `halftone_others` | boolean | no | `false` |  |
| `line_weight` | integer | no | `null` |  |
| `fill` | boolean | no | `true` |  |
| `transparency` | integer | no | `0` |  |
| `reset` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |
| `dry_run` | boolean | no | `false` |  |

#### `revit_create_view`

Create a plan, section, 3D or drafting view.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `kind` | "floor_plan" or "ceiling_plan" or "structural_plan" or "section" or "3d" or "drafting" | yes |  |  |
| `name` | string | no | `null` |  |
| `level` | string | no | `null` |  |
| `view_family_type` | string | no | `null` |  |
| `template` | string | no | `null` |  |
| `scale` | integer | no | `null` |  |
| `box` | object | no | `null` |  |
| `element_ids` | array of integer | no | `null` |  |
| `display_style` | "hidden_line" or "shaded" or "consistent_colors" or "realistic" | no | `null` |  |
| `detail_level` | "coarse" or "medium" or "fine" | no | `null` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_duplicate_view`

Duplicate a view, optionally with detailing or as a dependent view.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `view` | string | yes |  |  |
| `mode` | "duplicate" or "with_detailing" or "dependent" | no | `"duplicate"` |  |
| `name` | string | no | `null` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_apply_view_template`

Apply a matching view template to one or more views.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `views` | array of string | yes |  |  |
| `template` | string | yes |  |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_create_sheet`

Create a sheet with the first loaded or a named title block.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `number` | string | yes |  |  |
| `name` | string | yes |  |  |
| `title_block` | string | no | `null` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_place_views_on_sheet`

Place views and schedules on a sheet.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `sheet` | string or integer | yes |  |  |
| `views` | array of object | yes |  |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_tag_elements`

Tag elements in a view, chosen by category names or by element IDs (exactly one of the two).

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `view` | string or integer | yes |  |  |
| `categories` | array of string | no | `null` |  |
| `element_ids` | array of integer | no | `null` |  |
| `leader` | boolean | no | `false` |  |
| `orientation` | "horizontal" or "vertical" | no | `"horizontal"` |  |
| `tag_type` | string | no | `null` |  |
| `skip_tagged` | boolean | no | `true` |  |
| `max_elements` | integer | no | `500` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_create_schedule`

Create a schedule for one category with fields (Revit UI names, e.g. Mark, Level, Count) in order.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `category` | string | yes |  |  |
| `fields` | array of string | yes |  |  |
| `name` | string | no | `null` |  |
| `filters` | array of object | no | `null` |  |
| `sort` | array of object | no | `null` |  |
| `itemized` | boolean | no | `true` |  |
| `area_scheme_id` | integer | no | `null` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

### Arguments: family

#### `revit_family_audit`

Audit an open family or named project families without saving or loading changes.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `families` | array of string | no | `null` |  |
| `detail` | "summary" or "full" | no | `"summary"` |  |
| `timeout_seconds` | integer | no | `600` |  |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_place_family`

Place a loaded unhosted family on a named level.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `family` | string | yes |  |  |
| `type_name` | string | yes |  |  |
| `x_mm` | number | yes |  |  |
| `y_mm` | number | yes |  |  |
| `level` | string | yes |  |  |
| `rotation_deg` | number | no | `0` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_load_family`

Load workstation .rfa files in one undo entry.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `paths` | array of string | yes |  |  |
| `overwrite` | boolean | no | `false` |  |
| `overwrite_parameter_values` | boolean | no | `false` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |
| `timeout_seconds` | integer | no | `600` |  |

#### `revit_place_families`

Load optional families and place instances in one transaction and undo entry.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `placements` | array of object | no | `null` |  |
| `at_rooms` | object | no | `null` |  |
| `load` | array of string | no | `null` |  |
| `dry_run` | boolean | no | `false` |  |
| `stop_on_error` | boolean | no | `true` |  |
| `timeout_seconds` | integer | no | `600` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_edit_families`

Edit an open family in place, or named project families (exact names or ["*"]), one load cycle each.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `operations` | array of object | yes |  |  |
| `families` | array of string | no | `null` |  |
| `overwrite_parameter_values` | boolean | no | `false` |  |
| `stop_on_error` | boolean | no | `true` |  |
| `dry_run` | boolean | no | `false` |  |
| `timeout_seconds` | integer | no | `1800` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

### Arguments: links

#### `revit_compare_link_datums`

Compare host grids and levels with one loaded Revit link.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `link` | string | yes |  |  |
| `kinds` | array of string | no | `null` |  |
| `name_map` | object | no | `null` |  |
| `prefix` | string | no | `""` |  |
| `suffix` | string | no | `""` |  |
| `level_offset_mm` | number | no | `0` |  |
| `reuse_matching` | boolean | no | `true` |  |
| `tolerance_mm` | number | no | `0.5` |  |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_remove_links`

Delete selected link types and their instances; dry_run previews.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `always`. Every call except dry_run; removal cannot be undone in Revit.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `links` | array of string or integer or "*" | yes |  |  |
| `kinds` | array of "revit" or "cad" or "point_cloud" or "image" | no | `null` |  |
| `include_imported_cad` | boolean | no | `false` |  |
| `dry_run` | boolean | no | `false` |  |
| `confirm_token` | string | no | `null` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_align_link_datums`

Align host grids and levels to a loaded link, with optional creation and rollback preview.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `link` | string | yes |  |  |
| `kinds` | array of string | no | `null` |  |
| `name_map` | object | no | `null` |  |
| `prefix` | string | no | `""` |  |
| `suffix` | string | no | `""` |  |
| `level_offset_mm` | number | no | `0` |  |
| `reuse_matching` | boolean | no | `true` |  |
| `tolerance_mm` | number | no | `0.5` |  |
| `create_missing` | boolean | no | `true` |  |
| `level_type` | string | no | `null` |  |
| `grid_type` | string | no | `null` |  |
| `include_pinned` | boolean | no | `false` |  |
| `create_plan_views` | boolean | no | `false` |  |
| `plan_view_type` | string | no | `null` |  |
| `dry_run` | boolean | no | `false` |  |
| `timeout_seconds` | integer | no | `600` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

### Arguments: cad-mep

#### `revit_create_wall`

Create a straight wall on a named level.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `start_mm` | array of number | yes |  |  |
| `end_mm` | array of number | yes |  |  |
| `level` | string | yes |  |  |
| `wall_type` | string | yes |  |  |
| `height_mm` | number | no | `3000` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |

#### `revit_create_mep_run`

Create connected duct, pipe, cable tray or conduit segments from model mm points.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `kind` | "duct" or "pipe" or "cable_tray" or "conduit" | yes |  |  |
| `points_mm` | array of array of number | yes |  |  |
| `level` | string | yes |  |  |
| `type_name` | string | no | `null` |  |
| `system_type` | string | no | `null` |  |
| `width_mm` | number | no | `null` |  |
| `height_mm` | number | no | `null` |  |
| `diameter_mm` | number | no | `null` |  |
| `offset_mm` | number | no | `null` |  |
| `connect_to` | integer | no | `null` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |
| `dry_run` | boolean | no | `false` |  |

#### `revit_link_cad`

Link or import a DWG into a plan view on the Revit workstation.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | string | yes |  |  |
| `view` | string or integer | no | `null` |  |
| `level` | string | no | `null` |  |
| `link` | boolean | no | `true` |  |
| `origin` | "internal" or "shared" or "center" | no | `"internal"` |  |
| `units` | "auto" or "mm" or "cm" or "m" or "in" or "ft" | no | `"auto"` |  |
| `layers` | array of string | no | `null` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |
| `dry_run` | boolean | no | `false` |  |
| `timeout_seconds` | integer | no | `600` |  |

#### `revit_walls_from_cad`

Bridge openings, pair parallel CAD lines and join basic walls in one undo entry.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `cad_id` | integer | yes |  |  |
| `layers` | array of string | yes |  |  |
| `level` | string | yes |  |  |
| `wall_type` | string | no | `null` |  |
| `height_mm` | number | no | `3000` |  |
| `min_thickness_mm` | number | no | `80` |  |
| `max_thickness_mm` | number | no | `700` |  |
| `min_length_mm` | number | no | `300` |  |
| `max_gap_mm` | number | no | `3000` |  |
| `join` | boolean | no | `true` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |
| `dry_run` | boolean | no | `false` |  |
| `timeout_seconds` | integer | no | `600` |  |

### Arguments: export

#### `revit_nwc_settings_check`

Parse a Navisworks exporter XML file on the Revit workstation without exporting.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `settings_xml` | string | yes |  |  |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_export`

Write PDF, DWG or IFC documents, or CSV schedules, to the folder the user names with output_dir on the Revit workstation.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `conditional`. overwrite=true and at least one target file already exists.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `format` | "pdf" or "dwg" or "ifc" or "csv" | yes |  |  |
| `views` | array of string or integer | no | `null` |  |
| `sheets` | array of string or integer | no | `null` |  |
| `sheet_set` | string | no | `null` |  |
| `all_sheets` | boolean | no | `false` |  |
| `output_dir` | string | no | `null` |  |
| `options` | object | no | `null` |  |
| `overwrite` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |
| `dry_run` | boolean | no | `false` |  |
| `confirm_token` | string | no | `null` |  |
| `timeout_seconds` | integer | no | `1800` |  |

#### `revit_export_nwc`

Save an NWC file to the folder the user names in path on the Revit workstation; needs the Navisworks exporter.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `conditional`. overwrite=true and the target file already exists.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `path` | string | yes |  |  |
| `scope` | "model" or "view" or "selection" | no | `null` |  |
| `settings_xml` | string | no | `null` |  |
| `view` | string or integer | no | `null` |  |
| `element_ids` | array of integer | no | `null` |  |
| `coordinates` | "shared" or "internal" | no | `null` |  |
| `parameters` | "all" or "elements" or "none" | no | `null` |  |
| `export_element_ids` | boolean | no | `null` |  |
| `convert_element_properties` | boolean | no | `null` |  |
| `export_parts` | boolean | no | `null` |  |
| `export_room_as_attribute` | boolean | no | `null` |  |
| `export_room_geometry` | boolean | no | `null` |  |
| `convert_lights` | boolean | no | `null` |  |
| `convert_linked_cad_formats` | boolean | no | `null` |  |
| `export_links` | boolean | no | `null` |  |
| `export_urls` | boolean | no | `null` |  |
| `divide_file_into_levels` | boolean | no | `null` |  |
| `find_missing_materials` | boolean | no | `null` |  |
| `faceting_factor` | number | no | `null` |  |
| `overwrite` | boolean | no | `false` |  |
| `dry_run` | boolean | no | `false` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |
| `confirm_token` | string | no | `null` |  |
| `timeout_seconds` | integer | no | `1800` |  |

#### `revit_issue_register`

Write a new local .xlsx issue register with element snapshots and review documents.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=false, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `output_path` | string | yes |  | New .xlsx issue register path, resolved on the machine running this server; existing files are refused. |
| `project` | object | yes |  |  |
| `issues` | array of object | yes |  |  |
| `pixel_size` | integer | no | `900` | PNG size in pixels along the fitted dimension, 32 to 4000 (default 900); Revit rejects smaller images. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

### Arguments: batch

#### `revit_process_models`

Open each model interactively, run steps and C# code, export, save as requested, and close.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `conditional`. In-place saves, and code without dry_run.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `paths` | array of string | no | `null` |  |
| `folder` | string | no | `null` |  |
| `recursive` | boolean | no | `false` |  |
| `pattern` | string | no | `"*.rvt"` |  |
| `open` | object | no | `null` |  |
| `steps` | array of object | no | `null` |  |
| `code` | object | no | `null` |  |
| `exports` | array of object | no | `null` |  |
| `save` | object | no | `null` |  |
| `stop_on_error` | boolean | no | `false` |  |
| `dry_run` | boolean | no | `false` |  |
| `confirm_token` | string | no | `null` |  |
| `timeout_seconds` | integer | no | `14400` |  |
| `process_id` | integer | no | `null` |  |

#### `revit_batch_start`

Start a persistent, read-only run over local, UNC or RSN models.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=false, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `paths` | array of string | no | `null` |  |
| `folder` | string | no | `null` |  |
| `recursive` | boolean | no | `false` |  |
| `parameter_rules` | array of object | no | `null` |  |
| `years` | array of integer | no | `null` |  |
| `open_timeout_minutes` | integer | no | `null` |  |
| `process_id` | integer | no | `null` |  |

#### `revit_batch_status`

Read durable run and model status; can record a stopped supervisor in the run's saved state.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `run_id` | string | yes |  |  |

#### `revit_batch_cancel`

Persist cancellation and prevent unstarted models from running.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=false, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `run_id` | string | yes |  |  |

#### `revit_batch_fetch`

Download completed snapshots to new local files without overwriting.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=false, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `run_id` | string | yes |  |  |
| `output_dir` | string | yes |  |  |

#### `revit_audit_report`

Write server-side XLSX, image-embedded HTML or BCF 2.1 from audit JSON; all selects all.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=false, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `audit` | string | yes |  |  |
| `output` | string | yes |  |  |
| `format` | "xlsx" or "html" or "both" or "bcf" or "all" | no | `"both"` |  |

#### `revit_build_report`

Build local snapshot Excel reports without Revit.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=false, idempotentHint=false. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `snapshots_dir` | string | yes |  | MCP-client directory of schema-v1 JSON snapshots. |
| `output_path` | string | yes |  | New .xlsx path, resolved on the machine running this server; existing files are refused. |
| `previous_dir` | string | no | `null` | Earlier snapshots, matched by model title (Changes sheet). |
| `findings` | array of object | no | `null` | Findings: model, severity, rule, element_ids (or elementIds), recommendation. |

### Arguments: code

#### `revit_api_lookup`

Look up public Revit API types and members.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `query` | string | yes |  |  |
| `kind` | "type" or "member" or "search" | no | `"search"` |  |
| `limit` | integer | no | `25` |  |
| `offset` | integer | no | `0` |  |
| `include_inherited` | boolean | no | `false` |  |
| `include_obsolete` | boolean | no | `true` |  |
| `detail` | "summary" or "full" | no | `null` |  |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_api_versions`

Revit years (2022-2027) that have an API type or member, such as ElementId.Value, or the changes from from_year to to_year, optionally within query.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `query` | string | no | `null` |  |
| `from_year` | integer | no | `null` |  |
| `to_year` | integer | no | `null` |  |
| `limit` | integer | no | `25` |  |
| `offset` | integer | no | `0` |  |

#### `revit_compile_code`

Compile-check C# for revit_execute_code against the running Revit without running it; works in read-only mode.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `code` | string | yes |  |  |
| `transaction` | "auto" or "group" or "read" or "none" | no | `"auto"` |  |
| `include_warnings` | boolean | no | `true` |  |
| `target_years` | array of integer | no | `null` |  |
| `timeout_seconds` | integer | no | `120` | Result wait in seconds. |
| `document` | string | no | `null` | doc: ID/path/title across several Revit instances. |
| `process_id` | integer | no | `null` | Revit PID; must match document. |

#### `revit_save_tool`

Compile C#/schema without execution; confirm to save.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `always`. Every save after code and schema review.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | string | yes |  |  |
| `description` | string | yes |  |  |
| `parameters` | object | yes |  |  |
| `code` | string | yes |  |  |
| `mode` | "read" or "action" | no | `"action"` |  |
| `tested_revit_years` | array of integer | no | `null` |  |
| `tests` | array of object | no | `null` | revit_test_tool cases; omit to keep stored ones, [] clears. |
| `confirm_token` | string | no | `null` |  |
| `process_id` | integer | no | `null` |  |

#### `revit_get_tool`

Return approved source and schema without execution.

Access: `read_only`. Annotations: readOnlyHint=true, destructiveHint=false, idempotentHint=true. Confirmation: `never`.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | string | yes |  |  |

#### `revit_run_tool`

Run saved C#; review via revit_get_tool.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `conditional`. First run in each Revit session, including read mode and dry_run; every committed action run.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | string | yes |  |  |
| `args` | object | yes |  |  |
| `transaction` | "auto" or "group" | no | `"auto"` |  |
| `dry_run` | boolean | no | `false` |  |
| `confirm_token` | string | no | `null` |  |
| `document` | string | no | `null` |  |
| `timeout_seconds` | integer | no | `600` |  |
| `process_id` | integer | no | `null` |  |
| `input_files` | object | no | `null` |  |
| `output_dir` | string | no | `null` |  |
| `preview_id` | string | no | `null` |  |

#### `revit_test_tool`

Test a saved tool (name; stored cases unless cases is given) or inline code.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `conditional`. First run of a saved tool in each Revit session; inline code and compile_only cases need no token.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | string | no | `null` |  |
| `code` | string | no | `null` |  |
| `cases` | array of object | no | `null` |  |
| `stop_on_failure` | boolean | no | `false` |  |
| `junit_path` | string | no | `null` | New .xml report on the client machine. |
| `confirm_token` | string | no | `null` |  |
| `timeout_seconds` | integer | no | `600` | Limit per case. |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |
| `process_id` | integer | no | `null` |  |

#### `revit_delete_tool`

Delete all revisions with confirm_token after a first confirmation challenge.

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `always`. Every deletion of a saved tool.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `name` | string | yes |  |  |
| `confirm_token` | string | no | `null` |  |

#### `revit_execute_code`

Run a C# body or public static Script.Execute(ScriptContext ctx).

Access: `modifying`. Annotations: readOnlyHint=false, destructiveHint=true, idempotentHint=false. Confirmation: `always`. Every call except dry_run.

| Argument | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `code` | string | yes |  |  |
| `transaction` | "auto" or "group" or "none" | no | `"auto"` |  |
| `document` | string | no | `null` | Open document title/file substring; required when ambiguous. |
| `dry_run` | boolean | no | `false` |  |
| `confirm_token` | string | no | `null` |  |
| `timeout_seconds` | integer | no | `600` |  |
| `max_seconds` | integer | no | `null` |  |
| `profile` | boolean | no | `false` |  |

<!-- END GENERATED TOOL REFERENCE -->
