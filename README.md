<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/logo-white.svg">
    <img alt="Model MCP logo" src="docs/assets/logo.svg" width="84">
  </picture>
</p>

<h1 align="center">Model MCP for Autodesk Revit</h1>

<p align="center">Ask, check and change live Autodesk® Revit® projects from Claude Desktop, Claude Code or any MCP client that starts a stdio server.</p>

<p align="center">
  <a href="https://github.com/sharafutdinovdi/revit-model-mcp/actions/workflows/ci.yml"><img alt="CI" src="https://img.shields.io/github/actions/workflow/status/sharafutdinovdi/revit-model-mcp/ci.yml?style=flat-square"></a>
  <a href="https://github.com/sharafutdinovdi/revit-model-mcp/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/sharafutdinovdi/revit-model-mcp?style=flat-square"></a>
  <a href="https://pypi.org/project/revit-model-mcp/"><img alt="PyPI" src="https://img.shields.io/pypi/v/revit-model-mcp?style=flat-square"></a>
  <img alt="Revit 2022-2027" src="https://img.shields.io/badge/Revit-2022--2027-368EF5?style=flat-square">
  <a href="https://scorecard.dev/viewer/?uri=github.com/sharafutdinovdi/revit-model-mcp"><img alt="OpenSSF Scorecard" src="https://api.scorecard.dev/projects/github.com/sharafutdinovdi/revit-model-mcp/badge"></a>
  <a href="LICENSE"><img alt="MIT" src="https://img.shields.io/badge/license-MIT-5C6F88?style=flat-square"></a>
  <a href="https://www.bestpractices.dev/projects/15861"><img alt="OpenSSF Best Practices" src="https://www.bestpractices.dev/projects/15861/badge"></a>
  <a href="https://github.com/sharafutdinovdi/revit-model-mcp/releases"><img alt="GitHub Downloads" src="https://img.shields.io/github/downloads/sharafutdinovdi/revit-model-mcp/total?style=flat-square"></a>
  <a href="https://pypi.org/project/revit-model-mcp/"><img alt="PyPI downloads" src="https://img.shields.io/pypi/dm/revit-model-mcp?style=flat-square"></a>
</p>

Model MCP is a Revit MCP server (Model Context Protocol) that connects Claude Desktop, Claude Code, Codex, Cursor or any MCP client that starts a stdio server to a live Revit project.
Ask questions about the model, check it, and change it in plain language.
Committed transactional model edits create one named Undo entry in Revit.
Read-only mode is one switch away.

## What's new in 4.0

<table>
  <tr>
    <td width="50%"><img src="docs/assets/v4/my-tools.png" alt="My tools window with a search box and an On ribbon switch for every tool" width="100%"><br><b>My tools.</b> One list for your own tools and packs. It opens and searches quickly with more than 100 tools.</td>
    <td width="50%"><img src="docs/assets/v4/arrange-ribbon.png" alt="Arrange ribbon window with favorites and groups" width="100%"><br><b>Your ribbon.</b> Choose up to 8 favorites and put the other tools in your own groups.</td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/assets/v4/connect-ai-app.png" alt="Connect AI app window with one row for each AI app" width="100%"><br><b>Connect AI app.</b> One row for each AI app shows if it is connected. Your own settings stay as they are.</td>
    <td width="50%"><img src="docs/assets/v3/result-table.png" alt="Structured audit result table with inline progress" width="100%"><br><b>Safer scripts.</b> Check code without running it, test saved tools without changing the model, and stop a runaway loop (<a href="docs/actions.md#execute-c-code">limits</a>).</td>
  </tr>
</table>

![Model MCP ribbon tab in Revit 2026 with favorites, groups and small buttons](docs/assets/v4/ribbon.png)

The server and the add-in must have the same major version: update both.
See the [upgrade notes](docs/roadmap.md#version-400) for the full list.

Review of a pack before it is installed, as shown in Revit 2026:

<img src="docs/assets/v3/install-pack.png" alt="Install pack dialog in Revit 2026" width="100%">

Try the ready-to-install starter pack [`examples/model-qa-starter.mcptools.json`](examples/model-qa-starter.mcptools.json): linked clash check, model cleanup and hidden element diagnostics.
See the [My tools guide](docs/my-tools.md) and the [changelog](CHANGELOG.md).

## Install in five minutes

Use Windows 10 or 11 with Revit 2022-2027 and an installed local MCP client.

1. Close Revit and download `RevitModelMcp-<version>-SingleUser.msi` from the [latest release](https://github.com/sharafutdinovdi/revit-model-mcp/releases/latest).
2. Run the MSI.
   It installs the add-in and its own server; no Python, uv or .NET SDK is needed.
   Windows may warn about an unknown publisher: the release files are not code-signed.
   Continue only for a download from the official release.
3. Open Revit, choose **Always Load** for Model MCP, and open a model.
   This separate Revit prompt permits the unsigned add-in to run inside Revit.
4. Click **Model MCP > Model MCP > Connect AI app**, then **Connect** for your app.
   Fully restart the app.
5. Ask: **Call `revit_ping`, then tell me which model is open.**
   A successful ping proves access to Revit; the model response confirms access to the open project.
   A **Connected** label alone is not a live connection test.

Connect supports Claude Desktop, Cursor, VS Code and local Codex configuration.
It does not provide a separate ChatGPT Desktop integration.
See [tested clients](https://sharafutdinovdi.github.io/revit-model-mcp/tested-clients/) for recorded validation and untested clients.

<details>
<summary>Optional: verify the download</summary>

Download `SHA256SUMS.txt` from the same release and follow [download verification](https://sharafutdinovdi.github.io/revit-model-mcp/security/#verify-downloads).

</details>

For MultiUser, ZIP, MCPB and remote workstations, see [requirements and installation](https://sharafutdinovdi.github.io/revit-model-mcp/install/), or [install with an AI agent](docs/agent-install.md).
WinGet publication is pending; use the release MSI.
For updates, the release add-in checks GitHub daily and notifies by default; see [updates](https://sharafutdinovdi.github.io/revit-model-mcp/updates/).
Report bugs in [Issues](https://github.com/sharafutdinovdi/revit-model-mcp/issues/new/choose), ask questions in [Discussions](https://github.com/sharafutdinovdi/revit-model-mcp/discussions), and report vulnerabilities through [SECURITY.md](SECURITY.md).

## Why Model MCP

- **Undo and read-only lock.** Transactional model edits create one named Undo entry, and one workstation lock enables read-only mode.
- **Confirmation first.** Saving, syncing and other irreversible steps wait for your explicit approval.
- **Shareable tool packs.** Save reviewed C# procedures as named tools, then install and export them as packs.
- **Native MSI and SSH from a Mac.** MSI installers with SCCM, Intune and Group Policy guides. MCP stdio runs through SSH, so no port opens.

## Try these prompts

Paste any of these into your MCP client with a model open in Revit.
The last column names the tools each prompt uses.

| Goal | Prompt | Tools |
| --- | --- | --- |
| Review | "Give me an overview of the open model: levels, element counts by category, links and the biggest problems." | `revit_document_info`, `revit_list_catalog`, `revit_aggregate_elements`, `revit_list_warnings` |
| Health check | "Run a health check before we issue this model and list what fails." | `revit_model_health`, `revit_parameter_fill_check` |
| Find and show | "Find the doors on this floor and show me where they are in 3D." | `revit_query_elements`, `revit_capture_elements` |
| Highlight | "Colour those doors red on the L2 plan and fade everything else." | `revit_activate_view`, `revit_override_graphics` |
| Change, then undo | "Move the selected elements 500 mm along X. Preview it first, then do it, then undo it." | `revit_move` with `dry_run`, `revit_undo_last` |
| Batch over a folder | "Collect read-only snapshots of every model in this folder and tell me which ones have parameters left empty." | `revit_batch_start`, `revit_batch_status`, `revit_build_report` |
| ISO 19650 register | "Check this model against our EIR and write an issue register to Excel with element snapshots." | `revit_issue_register`, with the [ISO 19650 skill](skills/iso19650-issue-register/SKILL.md) |
| Export | "Export the L2 plan as PDF, and a Navisworks file of the whole model." | `revit_export`, `revit_export_nwc` |
| Run from a Mac | "Call revit_ping and tell me which model is open on the workstation." | `revit_ping`, over SSH (see [remote workstations](#remote-workstations)) |

The tables list every tool by name; the [tool reference](https://sharafutdinovdi.github.io/revit-model-mcp/tools/) has arguments, units and limits.

<table>
  <tr>
    <td width="50%"><img src="docs/assets/gallery/build.webp" alt="The building rising in a Revit 3D view, columns first, then walls, floors and roof" width="100%"><br><em>"Show the building going up in construction order."</em></td>
    <td width="50%"><img src="docs/assets/gallery/assemble.webp" alt="Building elements flying into place in a Revit 3D view while the camera orbits" width="100%"><br><em>"Bring the building together piece by piece."</em></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/assets/gallery/air.webp" alt="Supply and return air moving through the duct network in blue and orange" width="100%"><br><em>"Show supply and return air moving through the building."</em></td>
    <td width="50%"><img src="docs/assets/gallery/warnings.webp" alt="Elements in a Revit 3D view coloured by model warnings while the view turns" width="100%"><br><em>"Colour the model by warnings."</em></td>
  </tr>
</table>

## Tool reference

The tables list every tool by name; the [tool reference](https://sharafutdinovdi.github.io/revit-model-mcp/tools/) has arguments, units and limits.

<a id="tools"></a>

### Review a model

Read the model, find problems and show them in Revit.
Reads change nothing in the document.

<details markdown="1">
<summary>Tools for reviewing a model</summary>

| Task | Tools |
| --- | --- |
| Check the connection and open documents | `revit_ping`, `revit_ui_state`, `revit_documents`, `revit_document_info`, `revit_list_instances` |
| Find and count elements | `revit_list_catalog`, `revit_aggregate_elements`, `revit_query_elements`, `revit_element_details`, `revit_list_relations` |
| Read views and schedules | `revit_list_views`, `revit_view_info`, `revit_view_summary`, `revit_view_elements`, `revit_schedule_data`, `revit_list_sheets` |
| Read warnings | `revit_list_warnings`, `revit_view_warnings` |
| Check model quality | `revit_model_health`, `revit_parameter_fill_check`, `revit_family_audit`, `revit_model_audit` |
| Get a picture | `revit_export_view`, `revit_capture_elements` |
| Point at things in Revit | `revit_activate_view`, `revit_select`, `revit_show`, `revit_isolate`, `revit_override_graphics` |

</details>

### Coordinate links and datums

Compare and align grids and levels with linked models, inspect links and shared coordinates, and prepare CAD and Navisworks hand-overs.

<details markdown="1">
<summary>Tools for links and datums</summary>

| Task | Tools |
| --- | --- |
| Inspect links and coordinates | `revit_links_status`, `revit_shared_coordinates` |
| Compare and align datums | `revit_compare_link_datums`, `revit_align_link_datums` |
| Work with CAD links | `revit_link_cad`, `revit_walls_from_cad` |
| Remove links | `revit_remove_links` |
| Navisworks export | `revit_nwc_settings_check`, `revit_export_nwc` |

</details>

### Change the model safely

Edit elements, families, views and sheets.
Committed transactional model edits create one named Undo entry.
High-risk MCP calls use a client token handshake.
Ribbon runs do not use the client token handshake: a person at the workstation reviews the revision in a Revit dialog on first use per session and confirms action runs.
All other execution gates are identical.
`ExecuteCode=off` or `ToolDeny` for `run-tool` disables both saved-tool paths; there is no separate switch for local runs only.
The same machine-policy rule applies in the store channel.
Labels and last used arguments are stored unencrypted in the user's profile; secrets do not belong in tool arguments or labels.
See [safety](#safety).

<details markdown="1">
<summary>Tools for changing the model</summary>

| Task | Tools |
| --- | --- |
| Edit elements | `revit_move`, `revit_rotate`, `revit_copy`, `revit_mirror`, `revit_change_type`, `revit_set_parameter`, `revit_update_parameters`, `revit_delete` |
| Control the workstation lock | `revit_set_read_only` |
| Save, discover, review, run, test, and delete approved procedures | `revit_save_tool`, `revit_list_tools`, `revit_get_tool`, `revit_run_tool`, `revit_test_tool`, `revit_delete_tool` |
| Run many steps as one undo | `revit_run_actions` |
| Create elements | `revit_create_wall`, `revit_create_mep_run` |
| Work with families | `revit_load_family`, `revit_place_family`, `revit_place_families`, `revit_edit_families` |
| Work with views and sheets | `revit_create_view`, `revit_duplicate_view`, `revit_apply_view_template`, `revit_set_view_visibility`, `revit_create_sheet`, `revit_place_views_on_sheet` |
| Tag elements and create schedules | `revit_tag_elements`, `revit_create_schedule` |
| Open, save and close documents | `revit_open_document`, `revit_new_document`, `revit_activate_document`, `revit_close_views`, `revit_close_document`, `revit_save_document`, `revit_sync_document` |
| Export files | `revit_export` |
| Look up the API and run C# in Revit | `revit_api_lookup`, `revit_execute_code` |
| Undo | `revit_undo_last` |

</details>

### Process many models at once

Run the same checks, edits, exports and saves over a folder of models, or collect read-only snapshots from many models in a persistent run.
Long jobs return a `jobId` that survives client restarts.

<details markdown="1">
<summary>Tools for many models</summary>

| Task | Tools |
| --- | --- |
| Open, change, export and save many models | `revit_process_models` |
| Collect snapshots without changing models | `revit_batch_start`, `revit_batch_status`, `revit_batch_cancel`, `revit_batch_fetch` |
| Follow and cancel long jobs | `revit_jobs`, `revit_cancel_job` |

</details>

### Write an issue register with snapshots

Review a model against your requirements and write an Excel register with severity totals, element rows and element snapshots.
Snapshots also let you audit models later without Revit running.

<details markdown="1">
<summary>Tools for registers and reports</summary>

| Task | Tools |
| --- | --- |
| Take a snapshot of a model | `revit_model_snapshot` |
| Write an issue register | `revit_issue_register` |
| Build a report from snapshots | `revit_build_report` |
| Report saved audit results | `revit_audit_report` |

</details>

### My tools

Successful C# procedures can be saved as named tools with validated parameters after explicit source review and confirmation.
The **My tools** ribbon pulldown runs approved tools locally; **What AI can use** chooses the built-in tools your AI app may use, and **Manage my tools** offers Run, Export, Import, Show code, display labels, icons, ribbon visibility and confirmed deletion.
Local runs and MCP clients share the execution, read-only lock, policy and Undo pipeline; local review and MCP token confirmation remain independent.
See [My tools](docs/my-tools.md) for saving, running, reviewing, deleting, and the security model.

### Prompts and skills

The [prompts and coordinator guide](docs/prompts.md) describes read-only model review workflows.
For Claude Code, copy `skills/revit-model-coordinator` into `~/.claude/skills/`.
For Claude Desktop, zip that skill folder and upload it as a skill.

The hand-written [ISO 19650 issue register skill](skills/iso19650-issue-register/SKILL.md) reviews a model against EIR/BEP requirements and writes an Excel register with element snapshots.
Install it the same way: copy `skills/iso19650-issue-register` into `~/.claude/skills/`, or zip the folder and upload it in Claude Desktop.

The [daily QA skill](skills/revit-daily-qa/SKILL.md) checks model health, warnings, links, parameters, and families without changing the model.
The [tool pack builder skill](skills/revit-tool-pack-builder/SKILL.md) guides authoring, live checking, and sharing reusable ribbon tools as `.mcptools.json` packs.
The [family authoring skill](skills/revit-family-authoring/SKILL.md) creates and checks families against company rules, with Revit flex, hosting, and connector evidence.
The [family authoring evaluation profile](docs/evaluation.md#family-authoring-evaluation) supports controlled workstation checks.
The evaluation guide documents verifier coverage and cases that still need calibration.
No live comparative result is published.
The [sheet set skill](skills/revit-sheet-set/SKILL.md) resolves a sheet list, confirms the layout, and creates sheets with placed views.
Install these folders with the same copy or ZIP procedure.

## Safety

<a id="actions-opt-in"></a>

- **Actions are on by default.** The workstation read-only lock refuses ordinary actions across clients and running Revit versions for the Windows user. Enable it with the Read-only ribbon button or `revit_set_read_only`. Chat unlock requires explicit confirmation. Action tools stay listed. User locks return `errorCode: "read_only"`; enforced machine policy returns `policy_blocked`. Policy overrides the user lock. See [actions](docs/actions.md#read-only-mode).
- **One Undo entry per transactional model edit.** Committed edits appear in Revit's Undo list and the Activity pane with a summary. Session operations, saves, synchronization, exports, and link removal have separate limits. Link removal cannot be undone. `revit_undo_last` works only while the latest Revit change remains eligible; temporary isolation also makes it ineligible.
- **Confirmation tokens.** For MCP calls, tokens guard saves, synchronization, committed C#, real link removal, saved-tool saves and deletions, first saved-tool runs per Revit session, and every committed action-mode saved-tool run. Conditional gates cover destructive closes, large deletions, existing-file overwrites, and batch writes or code. See [confirmation exceptions](docs/actions.md#confirmation-tokens-for-irreversible-actions) for dry runs and detached documents. The first call changes nothing and returns confirmation text. The AI app returns the token on retry. Tokens are single use and expire after five minutes. Ribbon runs use local revision review and action confirmation instead of MCP tokens.
- **Dry runs.** Model-changing tools such as `revit_move`, `revit_delete`, `revit_run_actions`, `revit_export`, and `revit_process_models` accept `dry_run` to preview the result without committing it.
  The first saved-tool run per name and revision in each Revit process still requires confirmation for read mode and dry runs.
  Execution tokens bind `dry_run` intent; a preview token cannot authorize a commit.
- **Summaries and verification.** Completed actions report a summary. Model-editing actions include verification where supported. A timeout or failed verification can follow a committed change; inspect Revit before retrying.
  Recover a lost reply with the original request ID through `revit_jobs`; progress notifications are not final results.
  Missing or expired retry journals refuse re-execution instead of repeating an uncertain action.
- **Path redaction.** `REVIT_MCP_REDACT_PATHS=1` hides directories in response path fields. Names, parameter values, and errors can still contain sensitive data.
- **Unreachable workstation.** `errorCode: "transport_unavailable"` with `retryable: true` means the transport cannot reach Revit. If an action may have been submitted, inspect its job and the model before resubmitting. See [errors and refusals](https://sharafutdinovdi.github.io/revit-model-mcp/tools/#errors-and-refusals).
- **HTTP.** Every route, including `/health`, requires the bearer token. Unauthenticated health returns HTTP 401 without instance details. Reads and authenticated `set-read-only` remain available while locked. Ordinary actions are refused by either the user lock or enforced policy.
- **Files and completeness.** Client report and download destinations are write-new, including when another process creates the destination during publication.
  Read completeness includes `skipped`, `skippedCount`, nested diagnostics, `partial`, `truncated` and paging indicators.
  See the [contract evidence](docs/actions.md#contract-evidence) for implementations and workstation-only validation limits.

For unattended runs, switch on read-only mode.
confirm_token is a two-step handshake with the AI app. The AI app is expected to show the action to you; Model MCP does not show its own dialog. The token does not prove human approval.

A confirmation token guards against mistakes and injected instructions, but a client that confirms by itself can send it back.
See [actions](https://sharafutdinovdi.github.io/revit-model-mcp/actions/) for gates, exceptions and verification failures, [security details](https://sharafutdinovdi.github.io/revit-model-mcp/security/) for authentication and privacy boundaries, and [SECURITY.md](SECURITY.md) to report a vulnerability.

## Remote workstations

Local Windows clients use `REVIT_MCP_HOST=local` under the Revit user's account.
Remote clients run the whole server on the workstation over SSH, as the same Windows user that runs Revit.
Install it there once with `uv tool install revit-model-mcp`, then register `ssh` as the command:

```json
{
  "mcpServers": {
    "revit-model-mcp": {
      "command": "ssh",
      "args": ["revit-pc", "revit-model-mcp", "--redact-paths"]
    }
  }
}
```

Replace `revit-pc` with the workstation's SSH host alias.
MCP stdio flows through the SSH session and the remote server uses the named pipe, so no port opens.
`REVIT_MCP_HOST=ssh:<alias>` (file channel over SSH) and HTTP through an SSH tunnel remain available; every HTTP route requires a bearer token and the listener binds to loopback by default.
See [transport setup](https://sharafutdinovdi.github.io/revit-model-mcp/transport/).

## Compatibility

Revit 2022 to 2027 on Windows 10 and 11.
The add-in targets .NET Framework 4.8 for Revit 2022-2024, .NET 8 for 2025 and 2026, and .NET 10 for 2027.
Every year builds, installs and runs live reads and actions.
The add-in speaks the language of Revit: English, Russian, German, Spanish, Czech, French, Italian, Polish, Brazilian Portuguese, Simplified Chinese, Japanese and Korean.
Ukrainian and any other language of the list can be chosen by hand; see [interface languages](https://sharafutdinovdi.github.io/revit-model-mcp/languages/).
The MSI bundles a server executable for Windows that needs no separate Python or uv installation.
The PyPI server needs Python 3.11 or newer and runs on Windows, macOS or Linux; uv can start it with `uvx revit-model-mcp`.
See [validation evidence](https://sharafutdinovdi.github.io/revit-model-mcp/validation/) for dates and limits, and [known gaps](https://sharafutdinovdi.github.io/revit-model-mcp/roadmap/#known-gaps).

## Privacy

Model MCP returns requested model data to the selected MCP client.
The bundle enables response path redaction by default.
The project has no telemetry.
The [privacy policy](https://sharafutdinovdi.github.io/revit-model-mcp/privacy/) covers collection, update checks, the AI client data flow, storage, retention and contact information.
The server checks for a newer stable release once a day; set `REVIT_MCP_NO_UPDATE_CHECK=1` to opt out.

## For administrators

The [deployment guide](https://sharafutdinovdi.github.io/revit-model-mcp/admin/deployment/) covers silent MSI installs, SCCM, Intune, Group Policy, offline server installs and proxies.
The [policy reference](https://sharafutdinovdi.github.io/revit-model-mcp/admin/policy-reference/) lists every setting and its precedence.
For security reviews, use the [security whitepaper](https://sharafutdinovdi.github.io/revit-model-mcp/admin/security-whitepaper/) and the [questionnaire answers](https://sharafutdinovdi.github.io/revit-model-mcp/admin/security-questionnaire/).
See also the [MCP specifications](https://sharafutdinovdi.github.io/revit-model-mcp/mcp-specifications/), the [tested clients](https://sharafutdinovdi.github.io/revit-model-mcp/tested-clients/) and [what Model MCP deliberately does not do](https://sharafutdinovdi.github.io/revit-model-mcp/not-doing/).

## Code signing policy

Release builds are not code-signed yet, so Revit asks whether to load the add-in after install and after each update.
Verify downloads with `SHA256SUMS.txt` and the build provenance attestation; see the [code signing policy](https://sharafutdinovdi.github.io/revit-model-mcp/code-signing/) and [download verification](https://sharafutdinovdi.github.io/revit-model-mcp/security/#verify-downloads).
See [automatic updates](https://sharafutdinovdi.github.io/revit-model-mcp/updates/) for update modes and installation.

## Used in production

Are you a BIM team, coordinator or engineer using Model MCP in production? Share your workflow.

- Read [ADOPTERS.md](ADOPTERS.md) for adopters and case studies.
- Open a [Case study issue](https://github.com/sharafutdinovdi/revit-model-mcp/issues/new?template=case-study.yml) (four short fields).
- Post in [GitHub Discussions](https://github.com/sharafutdinovdi/revit-model-mcp/discussions) under `Show and tell`.

Anonymous entries are welcome when an NDA applies.

## Contributing and support

[Documentation](https://sharafutdinovdi.github.io/revit-model-mcp/) covers setup, tools and transport.
Start with [CONTRIBUTING.md](CONTRIBUTING.md), ask questions in [Discussions](https://github.com/sharafutdinovdi/revit-model-mcp/discussions), or report bugs and request features through the [issue forms](https://github.com/sharafutdinovdi/revit-model-mcp/issues/new/choose).
CI runs the C# and Python test suites and builds the supported Revit configurations.
If Model MCP saves you time, a :star: on GitHub helps other Revit users find it.

## Citation

If you use Model MCP in research or a report, cite it with the metadata in [`CITATION.cff`](CITATION.cff). GitHub shows a **Cite this repository** button from that file.

## FAQ

<details>
<summary>Which Revit versions are supported?</summary>

Revit 2022-2027 on Windows 10 and 11.

</details>

<details>
<summary>Which AI clients work with Model MCP?</summary>

Claude Desktop, Claude Code, Codex, Cursor, VS Code and any MCP client that starts a stdio server.

</details>

<details>
<summary>Can I control Revit from macOS?</summary>

Yes. The MCP server runs over stdio through SSH to the Windows workstation, so no port opens.

</details>

<details>
<summary>Is it safe to run on production models?</summary>

Each committed edit creates one named Undo entry, and one click switches on the Read-Only lock. Saving, syncing and other irreversible steps need a confirmation token. Model MCP sends no telemetry.

</details>

## License

[MIT](LICENSE), maintained by Dinar Sharafutdinov.
See [third-party notices](THIRD-PARTY-NOTICES.md) for dependency licenses.

## Trademarks

Autodesk and Revit are registered trademarks or trademarks of Autodesk, Inc., and/or its subsidiaries and/or affiliates in the USA and/or other countries. Model MCP is an independent project and is not affiliated with or endorsed by Autodesk.
