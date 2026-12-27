---
description: "Model MCP planned work and current scope for Revit integration and coordination workflows."
---

# Roadmap

Review date: 2026-12-24.

Model MCP is an add-in plus an MCP server that lets a coordinator's AI client drive a live Revit session.
I keep actions confirm-first for irreversible steps and undo-first for model changes.
See [what Model MCP does not do](not-doing.md) for the project boundaries.

## How work ships

Releases go out weekly on Monday (Europe/Moscow).
Each Monday release has a milestone named by its date, and unscheduled work lives in `Backlog`.
An urgent fix can ship on another day with the `hotfix-release` label on the release pull request.
The roadmap states direction, not versions: what lands in a release is what is merged by then.
release-please maintains the release pull request and version history.
See [CHANGELOG.md](changelog.md) for what shipped in each version.

## Shipped

### 0.9.x

- Revit session actions, including document control, exports, model edits, and multi-model processing ([#169](https://github.com/sharafutdinovdi/revit-model-mcp/pull/169)).
- Confirmation token and job polling fixes from live validation ([#184](https://github.com/sharafutdinovdi/revit-model-mcp/pull/184)).

### 0.10.0

- Confirmation tokens for link removal, overwriting exports, C# scripts, and deletions above 500 elements ([#242](https://github.com/sharafutdinovdi/revit-model-mcp/pull/242), [#253](https://github.com/sharafutdinovdi/revit-model-mcp/pull/253)).
- Batch start and cancel obey read-only mode, closing [#26](https://github.com/sharafutdinovdi/revit-model-mcp/issues/26) ([#241](https://github.com/sharafutdinovdi/revit-model-mcp/pull/241)).
- Bulk dry runs predict group failures, closing [#191](https://github.com/sharafutdinovdi/revit-model-mcp/issues/191) ([#228](https://github.com/sharafutdinovdi/revit-model-mcp/pull/228)).
- Toolsets and shorter tool descriptions reduce the client's tool context ([#275](https://github.com/sharafutdinovdi/revit-model-mcp/pull/275)).
- Machine policy and ADMX templates support managed deployments ([#275](https://github.com/sharafutdinovdi/revit-model-mcp/pull/275)).
- MSI installers bundle a server executable, and Connect AI app registers it ([#279](https://github.com/sharafutdinovdi/revit-model-mcp/pull/279)).
- `revit_batch` becomes `revit_run_actions` ([#257](https://github.com/sharafutdinovdi/revit-model-mcp/pull/257)).
- Tag and schedule creation tools extend model coordination ([#275](https://github.com/sharafutdinovdi/revit-model-mcp/pull/275)).
- The 1.x stability promise defines compatible tool and response changes ([#255](https://github.com/sharafutdinovdi/revit-model-mcp/pull/255)).

### 1.0.0

- Autodesk App Store build artifacts include the MCP manifest with tool input schemas ([#279](https://github.com/sharafutdinovdi/revit-model-mcp/pull/279), [#286](https://github.com/sharafutdinovdi/revit-model-mcp/pull/286)).

### 2.0.0

- A dedicated Model MCP ribbon tab provides client setup, Activity, product links, themed icons, and contextual tooltips.
- One workstation read-only lock covers all running Revit versions for the Windows user.
  The ribbon and `revit_set_read_only` control it.
  Chat unlock requires explicit confirmation, and machine policy remains enforced.
- `revit_model_audit` evaluates single-model rules with evidence, immutable history, and comparisons.
  `revit_audit_report` writes XLSX and HTML reports.
  See [model audit](model-audit.md).
- `revit_list_sheets` reads sheets, title blocks, revisions, placed views, and unplaced views.
- `revit_api_lookup` returns public types and members from the loaded Revit API.
- MCP progress notifications report queue state, Revit API availability, and batch step counters during long requests.
- Document tab borders identify active MCP work and restore the previous appearance after completion.
- Coordinator, daily QA, sheet set, and ISO 19650 issue register skills provide reusable workflows.
- Eligible text parameter batches share one transaction and regeneration.
  Other action batches retain their existing transaction boundaries.
- Document-switch recovery, bounded catalog results, read caches, deferred report imports, and compact family audit summaries improve reads.
- Transport loss returns retryable `transport_unavailable` responses.
- Revit SDK and Polyfill dependencies are updated.
  Benchmarks, an LLM evaluation harness, in-Revit add-in tests, and a Windows installer smoke script support validation.

### 3.0.0

- The Design Kit UI covers every Revit window in Light and Dark themes.
- Packs and saved tools share the single `Model MCP` ribbon tab, with **Show on ribbon** and **Large / Compact** layouts.
- Tool packs export and install after review through the **My tools** window and the pack actions.
- **Connect** registers Claude Code in one click, and **Check connection** verifies the server and detected apps.
- `revit_audit_report` exports BCF 2.1 findings next to XLSX and HTML reports. See [#216](https://github.com/sharafutdinovdi/revit-model-mcp/issues/216).

## Version 4.0.0

- **My tools** is one list for your own tools and packs. It opens and searches without freezing Revit, and a repeated script starts faster.
- **Arrange ribbon** sets up to 8 favorites and your own groups for more than 100 tools.
- Scripts with runaway loops stop at a time limit or on request and roll back. Blocking Revit calls and `goto` loops still run to the end; see [the limits](actions.md#execute-c-code).
- `revit_compile_code` checks code without running it.
- `revit_api_versions` shows which Revit versions from 2022 to 2027 have an API member. `revit_compile_code` with `target_years` reports members that are missing in those versions.
- Exact API lookups add remarks, exceptions, related types and transaction hints when Revit's reference data has them.
- `revit_test_tool` tests saved tools without changing the model.
- A deletion preview lists everything that Revit removes with the selected elements.
- Numbers with an ambiguous thousands separator, such as `1,500`, are refused instead of guessed.
- Schedules can target an area scheme, and areas open in the area plan of their own scheme.
- **Connect AI app** has one row for each AI app, keeps the user's own settings and shows Claude Desktop from the Microsoft Store.
- **Connect** updates an unchanged agent skill from an earlier release.
- The server and the add-in must have the same major version. Update both.

## Next

Version 4.0.0 completes the planned feature work.
After it I focus on reported problems and support for new Revit versions.

- [#219](https://github.com/sharafutdinovdi/revit-model-mcp/issues/219): sign release builds to remove the unsigned add-in prompt (`help wanted`).

## Known gaps

- The add-in is not signed, so Revit asks for permission when it loads for the first time ([#219](https://github.com/sharafutdinovdi/revit-model-mcp/issues/219)).
- NWC export needs the Navisworks exporter. The Revit 2023 and 2025 installations on the validation workstation did not have it; see [validation evidence](validation.md).
- Batch undo: the Revit undo menu label (`MCP (<clientName>): <short summary>`) cannot be verified through the API.
- Parameter batches are bounded by Revit regeneration: about 11 s for 50 wall edits on Snowdon.
- Printing a 3D view of a whole model to PDF can take several minutes in Revit. The export continues as a job that `revit_jobs` reports.

## How an item gets here

File an [issue](https://github.com/sharafutdinovdi/revit-model-mcp/issues/new/choose).
I assign a priority label from `P0` to `P3`; [CONTRIBUTING.md](contributing.md#labels-and-milestones) defines the levels.
Items marked `needs-design` need an agreed design before code.
`help wanted` marks items where outside contributions are welcome.
