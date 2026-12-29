---
description: "Model MCP validation evidence for releases, server packaging, Revit workflows, and client compatibility."
---

# Validation evidence

## Repeatable release check

I run the release check from a Windows checkout with elevated Windows PowerShell 5.1, `uv`, GitHub CLI, an interactive Windows logon and supported Revit installations.
The HTTP check creates and removes a URL reservation for its allocated loopback port.
I use disposable test models with exactly one `.rvt` in each `<model-directory>\<year>` directory; linked files belong in subdirectories.
I close Revit and the AI apps that use Model MCP; the check refuses to start while Revit is running.
I turn read-only off first; the check also refuses to start while it is on.
I do not use Model MCP in this Windows account until the check ends.

```powershell
.\build\release-smoke.ps1 -Tag v0.9.1 -ModelDirectory .\test-models
```

For a local checkout build, I replace `-Tag` with `-BuildDirectory .` and optionally select years with `-Years 2024,2026`.
The default selects all installed supported years.
Tag mode downloads the SingleUser MSI and checksums, verifies SHA256 and `gh attestation verify`, and installs the MSI in an account without an existing Model MCP MSI.
For an MSI that is not published yet, I replace `-Tag` with `-Msi <path to the SingleUser .msi>`; the `Package` row records its SHA256, and there is no attestation.
Local mode uses `install.ps1 -Source Build` and skips download and attestation.
The check closes only the Revit process it started, without saving, and turns automatic updates off for it.
In the dialog about an unsigned add-in, it selects `Always load` only for the Model MCP file it installed and `Do not load` for any other add-in; `dialogs.txt` of the year lists each dialog with file names only.

### Your files during the check

The check does not work with your files.
It renames them in place by adding `.release-check-saved`, starts with empty folders and renames your files back at the end.
This covers:

- `%LOCALAPPDATA%\RevitModelMcp` (settings and tools) and `%LOCALAPPDATA%\revit-model-mcp`;
- the logs in `Documents\RevitModelMcp\Logs`;
- the Model MCP add-in files of all years from 2022 to 2027 and `%LOCALAPPDATA%\Programs\Model MCP` in Tag and MSI modes, or the add-in files of the selected years in local mode.

The machine policy in `%ProgramData%` is not changed.
The check uninstalls exactly the MSI product it installed.
Only one check can run at a time.
Each step is written to `%LOCALAPPDATA%\RevitModelMcp-release-check\state.json`, and this folder is deleted when everything is back.

If the check is stopped (closed window, sign-out, power loss), your files keep the `.release-check-saved` names until you close Revit and put them back:

```powershell
.\build\release-smoke.ps1 -Restore
```

The next release check does the same before it starts and adds a `Recovery` row.
If the installer of the checked MSI is still running, `-Restore` returns only your logs and connector data, because the installer can still change the settings and add-ins; wait until it ends and run it again.
The row names what is not back yet.
The restore uses the paths written at the start of the check, so it also works if your Documents folder moved.
If Windows has an unfinished installation, your settings, tools and add-ins return only after you start the checked MSI again to finish it or roll it back, and then repeat `-Restore`.
If a step fails, the row names it; fix the cause and run the command again, and it repeats only the steps that are not done.
Files that appeared after the check stopped are not deleted: they are renamed with `.release-check-kept-` and listed in the row.
A Model MCP version that you installed after the check stopped stays, and your earlier add-in files get the `.release-check-kept-` name instead.

### Fixed result format

The terminal table and `summary.csv` use the columns `Year`, `Check`, `Result`, `Detail` in that order.
`Result` is `PASS` or `FAIL`; year `0` denotes a shared setup or installer check.
Each successful year has `Install/start`, `Ping`, `Move`, `Undo`, `Capture`, `Read-only`, `HTTP` and `Cleanup` rows.
A failed prerequisite adds `Setup`, `Smoke` or `Live checks`; subsequent dependent checks have no fabricated pass rows.
Any failed row produces exit code 1.
Evidence is retained in a timestamped directory below `%LOCALAPPDATA%\RevitModelMcp-release-checks`, or `-OutputDirectory` outside the folders above.
The directory contains the table, CSV, per-year JSON responses without confirmation tokens and model paths, and captured PNG.

### Revit 2024 local build: 2026-11-08

I ran `-BuildDirectory . -Years 2024` against main commit `c19beea` with `rac_basic_sample_project.rvt`.
The command returned exit code 0.
Download, checksum and attestation checks were not exercised in local build mode.
The capture was an 800 by 673 PNG (32,250 bytes).
The build completed with zero errors and one debug-information warning during assembly repacking.

| Year | Check | Result | Detail |
| --- | --- | --- | --- |
| 2024 | Install/start | PASS | Fresh test model heartbeat |
| 2024 | Ping | PASS | pong over pipe/1 |
| 2024 | Move | PASS | 25 mm; one element changed |
| 2024 | Undo | PASS | Element details restored |
| 2024 | Capture | PASS | Nonempty PNG with valid signature |
| 2024 | Read-only | PASS | Action refused; token unlock; element unchanged |
| 2024 | HTTP | PASS | HTTP 200; nonempty commands on allocated loopback port |
| 2024 | Cleanup | PASS | Read-only off; owned Revit closed without saving |
| 0 | Restore | PASS | Settings and selected add-in folders restored |


## Startup and assembly diagnostics

I measured checkout `80a94b2` on 2026-11-08 with no project open.
Each row records three new Revit processes after the initial unsigned add-in approval.
Times are seconds from process launch to pipe availability and the first successful `ping`.

| Revit | Pipe availability, three runs | First successful ping, three runs |
| --- | --- | --- |
| 2022 | 42.121, 43.961, 44.362 | 47.879, 49.686, 50.246 |
| 2025 | 38.603, 38.997, 41.462 | 42.965, 43.697, 46.309 |

I retain the initial 238.963-second 2022 run and 80.237-second 2025 run separately; both journals contain the unsigned add-in approval dialog.
Those first-run approval delays are not part of the three-run table.
In the initial three runs, the logged interval from the add-in startup message to pipe-listener readiness is 0.988-1.204 seconds on 2022 and 0.129-0.180 seconds on 2025.
The full process-launch timings include Revit and the other installed add-ins.
These measurements do not attribute a 90-second initialization delay to Model MCP.

The 2022 journal retains this diagnostic:

```text
API_ERROR { : Assembly version conflict in some references in RevitModelMcp.dll assembly
Addin's module System.Net.Http of version 4.2.0.0 conflicts with same preloaded module of version 4.0.0.0
Addin's module System.Collections.Immutable of version 8.0.0.0 conflicts with same preloaded module of version 1.2.2.0 }
```

The 2025 journal reports .NET assembly-reference differences, including `System.Runtime` 8.0.0.0 versus the preloaded 10.0.0.0, and Revit reference differences against the installed 25.5 assemblies.
The Revit API references remain pinned to the supported minimum version.
Every recorded ping succeeds and reports `2.0.0+80a94b2538bb40e1e5acb29975ab1444491d1d77`; each journal records `API_SUCCESS` for Model MCP after the reference diagnostic.
The missing `Assembly Version` field in the 2022 journal also occurs for other successfully loaded add-ins; the 2025 Model MCP entry explicitly reports `2.0.0.0`.
The reference diagnostics are non-blocking for startup in this configuration.
This check does not establish compatibility for commands that run after startup.
No startup implementation change is made for [issue #207](https://github.com/sharafutdinovdi/revit-model-mcp/issues/207).

## Historical validation matrix

Validation status as of 2026-10-06; ✅ denotes a completed check and - denotes no validation evidence for that check.
CI evidence includes the v0.1.0 release builds for R22-R26 and the R22/R26/R27 CI builds.
Local build evidence includes `Release.R26` and `Release.R27`, plus the Revit 2024 build through `install.ps1 -Source Build`.

| Revit year | Build in CI | Local build | Live reads | Live actions | Install script |
| --- | --- | --- | --- | --- | --- |
| 2022 | ✅ | - | ✅ | ✅ | ✅ |
| 2023 | ✅ | - | ✅ | ✅ | ✅ |
| 2024 | ✅ | ✅ | ✅ | ✅ | ✅ |
| 2025 | ✅ | - | ✅ | ✅ | ✅ |
| 2026 | ✅ | ✅ | ✅ | ✅ | ✅ |
| 2027 | ✅ | ✅ | ✅ | ✅ | ✅ |

Live checks use Revit 2026.5 build 26.5.0.55.
The September check used Autodesk's `Snowdon Towers Sample Architectural.rvt`, called from macOS over the SSH transport.
All 18 read tools, including the four coordinator tools, are live-validated.
Live action checks cover `select`, `show`, `isolate`, `move`, `create_wall`, `set_parameter`, `delete` and `batch`, with dry runs and real writes for actions that support them.
Installer checks cover `-Source Build` for 2024 and 2026 with `-SignThumbprint`, `-Source Release` for 2024 from v0.1.0, and `-Uninstall`.
Revit 2022 to 2027 were validated live with the v0.9.0 release artifacts, see [v0.9.0 live validation](#v090-live-validation).
The Install script column also covers the release installers for every year from that pass.
Screenshots and JSON responses are in the [validation archive](https://github.com/sharafutdinovdi/revit-model-mcp/tree/main/docs/screenshots/validation).
The Revit undo menu label for a group of actions (`MCP (<clientName>): <short summary>`) cannot be verified through the API.

## Scoped plan captures

I reproduced [issue #276](https://github.com/sharafutdinovdi/revit-model-mcp/issues/276) on Revit 2027 build 27.3.0.28 with a single door, 1500 mm padding and a 1200-pixel plan capture.
The source plan's scope box overrode the requested crop after regeneration.
Plan captures detach the scope box on the temporary duplicate before applying the element bounds.
The original plan's scope box and crop remain unchanged after capture.
The in-Revit regression checks the committed temporary crop against the padded door bounds and checks the original plan after rollback.

## Revit 2026 live validation

The October validation covered add-in builds `2db6698` through `7778d0c` on Revit 2026 build 26.5.0.55.
The consolidated record is tracked in [issue #23](https://github.com/sharafutdinovdi/revit-model-mcp/issues/23).

| Tool family | Result | Add-in build | Date |
| --- | --- | --- | --- |
| Interactive reads | Passed | `2db6698` | 2026-10-01 |
| Model snapshot and prompts | Passed | `2db6698` | 2026-10-01 |
| Safe actions | Passed | `2db6698` | 2026-10-01 |
| Batch collection | 11 completed; 2 stopped at error-severity dialogs that required a modifying answer | `7778d0c` | 2026-10-01 |
| Cancellation, worker crash recovery and running-instance isolation | Passed | `7778d0c` | 2026-10-01 |
| Report workbook and Changes sheet | Passed | `7778d0c` | 2026-10-01 |

### Batch collection

All source files remained unchanged.
Files saved in Revit 2022 through 2024 were opened in Revit 2026 and upgraded only in memory.

| Model | Size (MB) | Saved year | Result | Open (seconds) |
| --- | ---: | ---: | --- | ---: |
| M1 | 194 | 2022 | Completed | 1113 |
| M2 | 265 | 2022 | Failed at open: modifying answer required | - |
| M3 | 201 | 2022 | Completed | 727 |
| M4 | 155 | 2022 | Completed | 1055 |
| M5 | 155 | 2022 | Completed | 1050 |
| M6 | 206 | 2022 | Completed | 986 |
| M7 | 213 | 2022 | Completed | 987 |
| M8 | 50 | 2023 | Completed | 68.5 |
| M9 | 31 | 2024 | Completed | 54 |
| M10 | 20 | 2023 | Completed | 62 |
| M11 | 314 | 2022 | Failed at open: modifying answer required | - |
| M12 | 169 | 2022 | Completed | 1565 |
| M13 | 180 | 2022 | Completed | 1342 |

The worker peaked at about 7 GB of memory.
Completed 150-315 MB models opened in 12-26 minutes.
Error-severity dialogs stopped collection where the available continuation required `Disconnect` or `Delete`.
The unsigned add-in prompt must be accepted once per Revit year, followed by a normal Revit close to persist the choice.

## Batch checks

Core policy tests cover state transitions, cancellation and resume, year routing, deadlines, dialog decisions, and the read-only allowlist. Python boundary tests cover input validation, durable state visibility, selected PID, scheduled-task fallback, cancellation, fetch copy, and collisions. Windows CI restores the supervisor with a lock file and checks representative add-in builds, staged artifacts, and MSI contents for the supervisor executable and absence of Autodesk binaries. Live Revit scenarios remain tracked in issue #23; see [batch collection](batch.md).

## v0.9.0 live validation

I ran the published v0.9.0 release artifacts against Revit 2022 to 2027 on a Windows workstation.
The server was `revit-model-mcp==0.9.0` from PyPI, called from macOS over the SSH transport.
The add-in came from the installers attached to the release.
All 11 release assets matched `SHA256SUMS.txt` and carried a valid build provenance attestation.

| Revit year | Build | Started | Result |
| --- | --- | --- | --- |
| 2022 | 22.1.80.32 | ✅ | Reads, action with undo, capture |
| 2023 | not recorded | ✅ | Reads, action with undo, capture |
| 2024 | 24.3.40.26 | ✅ | Reads, action with undo, capture |
| 2025 | not recorded | ✅ | Reads, action with undo, capture |
| 2026 | 26.5.0.55 | ✅ | Everything below |
| 2027 | 27.3.0.28 | ✅ | Reads, action with undo, capture, NWC export |

The installers reported version 0.9.0.0 for all six years.
Revit 2023 and 2025 were started in a second pass, with the per-user and the per-machine installer.
The main model was Autodesk's Snowdon Towers sample, plus its Electrical, Facades, HVAC and Plumbing copies for multi-model runs.

### Results

| Area | Result |
| --- | --- |
| Element capture (`revit_capture_elements`) | Passed in 3D and plan mode. Targets are red, everything else is halftone. The document stayed unmodified and Undo stayed disabled |
| Issue register (`revit_issue_register`) | Passed. The workbook has Cover, Summary with a chart, Register with embedded snapshots and Elements. An invalid element ID became a warning, not a failure |
| Read-only mode | Capture and register work. All 43 action tools are refused by the server. 38 of them were also checked against the add-in gate file and refused there |
| Background jobs | An IFC run over four models returned a `jobId` after 40 seconds and polled to the final result. The result matched the files on disk byte for byte and was identical after a server restart |
| Job cancellation | Cancelling during the second model stopped the run with two models done and two IFC files written |
| Session control | Switching documents both ways kept the document count. Ambiguous view names are refused with candidates. Workset patterns, `audit=true` and `revit_new_document` passed |
| Exports | PDF, DWG, IFC and schedule CSV produced non-empty files. NWC export passed on Revit 2026 and 2027 and refused with a clear message on 2023 and 2025, which have no exporter |
| Highlight | Override, `halftone_others`, reset and one undo restored the view |
| Element edits, families, views, sheets, MEP runs, C# code and batch | Every write has a summary and one named undo entry, and `revit_undo_last` reverts it |
| Family placement at rooms | Passed on Revit 2026. Seven families were placed inside rooms and one undo removed them |
| Process models | Dry run, script, `output_dir` save and the in-place confirmation preview passed. A used token is refused |
| Installers | Both installers cleaned up after themselves. Revit 2019 gets no add-in folder from either one |
| Bundle | The `.mcpb` manifest validates, and the packaged server starts and lists all 77 tools |

### Screenshots

Capture in 3D. The six targets are red and the rest of the model is halftone.

![Element capture in a 3D view with six red elements and a halftone model](screenshots/revit-model-mcp_capture-elements_3d.png)

Capture in a plan. Only the door leaves and swings are red.

![Element capture in a plan view with red door swings](screenshots/revit-model-mcp_capture-elements_plan.png)

Highlighting a view and the Model MCP activity pane.

![Revit floor plan with the activity pane after a highlight run](screenshots/revit-model-mcp_highlight.png)

The same view after one undo. The activity pane lists the undone row.

![Revit floor plan restored after undo, with the undone row in the activity pane](screenshots/revit-model-mcp_highlight-undone.png)

### Bugs found

The validation found these problems. All of them are fixed on `main` and ship in the next release.

| Problem | Fix |
| --- | --- |
| `GET /health` returned HTTP 500 on the HTTP transport, so no tool call worked over it | [#178](https://github.com/sharafutdinovdi/revit-model-mcp/pull/178) |
| `revit_update_parameters` on doors inside model groups and `revit_walls_from_cad` with `join=true` passed the dry run but failed the real run | [#185](https://github.com/sharafutdinovdi/revit-model-mcp/pull/185) |
| Installing both installer scopes together left files that neither product removed | [#183](https://github.com/sharafutdinovdi/revit-model-mcp/pull/183) |
| A failed in-place confirmation gave a misleading message. `revit_execute_code` with a short `timeout_seconds` reported an error while the job ran. The `revit_jobs` limit of 50 seconds was not documented | [#184](https://github.com/sharafutdinovdi/revit-model-mcp/pull/184) |
| Cancelling during the last model reported `success: false` although every model finished. Several smaller response and wording problems | [#180](https://github.com/sharafutdinovdi/revit-model-mcp/pull/180) |

Related hardening from the same cycle is in [#179](https://github.com/sharafutdinovdi/revit-model-mcp/pull/179), [#181](https://github.com/sharafutdinovdi/revit-model-mcp/pull/181), [#182](https://github.com/sharafutdinovdi/revit-model-mcp/pull/182) and [#186](https://github.com/sharafutdinovdi/revit-model-mcp/pull/186).
The HTTP transport was not tested again after the fix.

### Not covered

- Importing the `.mcpb` bundle into Claude Desktop. I checked the manifest and the server start only.
- Revit 2019. The folder on the workstation has no `Revit.exe`.
- The HTTP transport after #178.
