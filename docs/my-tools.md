---
description: "Save, inspect, and reuse reviewed Model MCP C# procedures as personal tools in Revit."
---

# My tools

My tools saves an approved C# procedure with parameters on the Revit workstation.
The MCP catalog stays fixed: saved procedures run through `revit_run_tool`, without dynamic tool registration.
The `code` toolset contains the saved tool commands.

## The My tools window { #the-my-tools-window-in-30 }

The **My tools** window has two tabs.

- **My tools** lists your own tools under **Made by you**, then each installed pack as a section.
- **Get packs** lists the packs in the online catalog.

The Autodesk App Store build does not include the online catalog, so its window has no tabs. Install packs from a file there.

![My tools window with a search box and an On ribbon switch for every tool](assets/v4/my-tools.png)

The search box looks in the names and descriptions of all tools.
Each row has an **On ribbon** switch, a **Run** button and a **⋯** menu.
Tools that change the model have an **Edits model** label next to the name.
Your own tools also have a **Group** list that says where the button sits on the ribbon.

The buttons at the top open the other windows:

- **Arrange ribbon** sets up the ribbon for your own tools. See [Arrange the ribbon](#arrange-the-ribbon).
- **What AI can use** opens the settings for the tool sets your AI app can use.
- **Install pack from file…** installs a pack from a file.

The switch in a pack heading shows or hides all buttons of the pack.
**Small ribbon buttons** and **Large ribbon buttons** in the **⋯** menu of the pack set the button size for the whole pack.
Large buttons become a menu when a pack has three or more buttons.
Small buttons are stacked by three.

### Export and install a pack

Use **Export as pack…** in the **⋯** menu of **Made by you** to write selected tools to a `.mcptools.json` pack.
Use **Install pack from file…** to review and install a pack from a colleague.
The review lists every tool, its source and its fingerprint before anything is saved.
Installing never runs the code and never grants approval to run it.

![Install pack review window listing the tools in a pack](assets/v3/install-pack.png)

AI apps can do the same through `revit_export_pack`, `revit_install_pack`, `revit_diff_packs` and `revit_remove_pack`.
Pack files live in the exchange folder `~/Documents/Model MCP/Packs` on the computer that runs the server.
`revit_install_pack` takes the file name and its `sha256`, so the reviewed file is the file that gets installed.
The first call reviews the change and installs nothing.
The AI app shows the review, and only an explicit yes lets it repeat the call with `confirm_token`.
See [managed pack actions](actions.md#managed-pack-actions) for the full contract.

### Pack catalog

The Autodesk App Store build does not include the online catalog: it has no `revit_catalog_packs` tool and no `catalog_pack_id` argument. Install packs from a file there.

`revit_catalog_packs` lists the packs in the online pack catalog: id, name, version, description, publisher, capabilities, tool count, supported Revit years and fingerprint.
It filters by `query` (text in id, name or description) and `revit_year`.
When Revit is connected, each of the first 25 matches also reports whether the pack is installed, its installed version and a status of `installed`, `update-available`, `available` or `unknown`.
The catalog is `https://raw.githubusercontent.com/sharafutdinovdi/revit-model-mcp-packs/main/index.json`.
Set `REVIT_MCP_PACK_CATALOG_URL` to an HTTPS URL without credentials or a fragment to read another catalog, for example an internal mirror.
The catalog file is limited to 2 MiB and 500 packs, and a pack file to 16 MiB.

`revit_install_pack` takes either `file` with `sha256`, or `catalog_pack_id`.
With `catalog_pack_id` the server downloads the pack file into the exchange folder before the review.
It checks the size and SHA-256 from the catalog first, then the pack's own fingerprints, id and version.
A file that fails a check is discarded and nothing is written.
An existing file is never overwritten; a different file with the same name gets a numbered name.
The download is not an installation: the same review, `confirm_token` and explicit yes apply as for a local file.
The confirming call repeats `catalog_pack_id` and reuses the downloaded file.
These tools contact the catalog and download URLs only when called.
Machine policy has no network setting for these tools; `ToolDeny` can block either one.

### Pack manifest fields for catalogs

A pack can declare two optional manifest fields, both covered by the pack fingerprint:

- `capabilities`: a distinct, non-empty list of `read`, `action`, `file-io` and `csharp-code`.
- `source`: where the pack was published, with `repository` (an HTTPS URL without credentials), `path` (relative, no `..`) and `commit` (40 lowercase hexadecimal characters).

[`schemas/pack.schema.json`](https://github.com/sharafutdinovdi/revit-model-mcp/blob/main/schemas/pack.schema.json) describes the file structure.
A schema cannot verify fingerprints, so check a file offline with the server command:

```sh
revit-model-mcp pack check path/to/pack.mcptools.json
```

It prints `OK <id> <version> fingerprint <fingerprint> tools <count>` and exits with 0.
For an invalid or forged file it prints `error: <reason>` to standard error and exits with 1; a usage error exits with 2.
The command does not start the MCP server and does not contact Revit.
Revit validates the pack again before it installs it.

### Model QA Starter example pack

[`examples/model-qa-starter.mcptools.json`](https://github.com/sharafutdinovdi/revit-model-mcp/blob/main/examples/model-qa-starter.mcptools.json) is a ready pack with three QA tools: a linked clash check, a pre-issue model cleanup and a hidden element diagnostic.
Copy it into the exchange folder, then ask your AI app to review and install it, or use **Install pack from file…** in the window.
To build your own pack, use the [tool pack builder skill](https://github.com/sharafutdinovdi/revit-model-mcp/blob/main/skills/revit-tool-pack-builder/SKILL.md).

### Result cards and tables

Tool results use Design Kit result cards with a short summary, a status and the returned values.
Tabular results appear in a sortable `DataGrid`.

![Result card with a status, summary and key values](assets/v3/result-cards.png)
![Result table in a DataGrid](assets/v3/result-table.png)

## Save a procedure

After a successful multi-step or C# procedure, the agent offers once to save it as a parameterized tool.
Saving requires the user's explicit yes.
The agent chooses a name matching `^[a-z][a-z0-9_]{2,47}$`, a description, a parameter schema, and mode `read` or `action`.
The name remains the internal identifier.
An optional root `title` in the parameter schema supplies the default button label.
The optional `tested_revit_years` records years actually verified by the author, from 2022 through 2027.
An empty list claims no tested years.

`revit_save_tool` compiles the source and validates the schema without running the script.
The first call returns `data.needsConfirmation`, `data.confirmToken`, a summary, and `data.tool` with the full source and SHA-256 revision.
The agent shows the source, parameters, mode, and confirmation text to the user.
Only after explicit approval does it repeat the identical call with `confirm_token`.
Tokens are single use, expire after five minutes, and bind the tool name, source revision, description, parameter schema, mode, and tested years.
A changed definition requires a new review.

The source accepts the same method body or public static `Script.Execute(ScriptContext ctx)` compilation unit as `revit_execute_code`.
Parameters are available through `ctx.Args` as `string`, `long`, `double`, and `bool` values.

```json
{
  "name": "count_walls",
  "description": "Count walls whose name contains a supplied label.",
  "parameters": {
    "type": "object",
    "title": "Count matching walls",
    "properties": {
      "label": { "type": "string", "title": "Wall name contains", "maxLength": 100 }
    },
    "required": ["label"],
    "additionalProperties": false
  },
  "code": "var label = (string)ctx.Args[\"label\"]; return new FilteredElementCollector(ctx.Document).OfClass(typeof(Wall)).Count(wall => wall.Name.Contains(label));",
  "mode": "read",
  "tested_revit_years": []
}
```

The schema supports an object with primitive `string`, `number`, `integer`, and `boolean` properties.
Supported root keywords are `type`, `title`, `properties`, `required`, and `additionalProperties`.
Supported property keywords are `type`, `title`, `description`, `enum`, `minimum`, `maximum`, and `maxLength`.
The root type must be `object`; `additionalProperties`, when supplied, must be `false`.
Root and property titles must contain 1 to 80 characters after trimming, without control or Unicode Format characters.
Saving or importing a tool also rejects Unicode line and paragraph separators (U+2028 and U+2029) in titles.
Previously stored tools with those separators remain loadable and runnable; saving a new revision requires a single-line title.
A property `title` labels its form field; argument keys remain the property names.
Nested objects, arrays, references, patterns, defaults, and other schema keywords are rejected.
Unsupported keyword errors name the offending keywords and list the supported keywords.
MCP argument errors report the parameter name, including missing required arguments, type mismatches, and violated bounds.
The ribbon parameter form reports the field label, using its title when present.
Integer arguments must fit `Int64`.
Schemas and argument objects are limited to 64 KB UTF-8 each.
Source is limited to 256 KB UTF-8, and the active catalog holds at most 200 tools.

## Review and run

`revit_list_tools` lists names, descriptions, parameters, modes, revisions, tested years, authors, and revision dates without source.
`revit_get_tool(name)` returns the full active revision for review.
The list returns valid entries in `tools` and damaged folders in `invalid`, with a name and generic reason.
A damaged folder does not prevent listing or confirmed deletion, and cannot run.
The `parameters` field in workstation responses contains JSON schema text.

`revit_run_tool(name, args, dry_run, confirm_token)` validates arguments and verifies approval before compilation or execution.
Action mode uses the same confirmation flow as `revit_execute_code`: a first real call runs nothing and returns a token, and a confirmed retry runs the identical revision and arguments.
On the regular build and the administrator-authorized Store route, the first run of each execution binding in each Revit process requires a `confirm_token`, including read mode and dry runs.
Execution tokens bind `dry_run` as well as the code, transaction mode, tool revision, approval, and arguments.
A preview token cannot authorize a commit, and a commit token cannot authorize a preview.
A supplied token is always checked and consumed, even after the first confirmed run.
The confirmation shows the tool name, mode, short revision hash, saved timestamp, replaced revision hash when present, and validated arguments truncated to 300 characters.
After a confirmed run, read mode and dry runs require no further token for that revision in that session.
Action runs that commit changes still require confirmation for each call.
Read mode and dry runs roll back model changes.
Both modes require an open target document and use `document` for addressing.
`transaction="auto"` owns the transaction; the script must not start a Transaction.
`transaction="group"` opens no outer Transaction and permits script-owned transactions and native edit scopes.
Every script-owned scope must finish before return; errors and unfinished scopes roll back the group.
See [transaction ownership](actions.md#execute-c-code) for the shared runner and workstation validation requirements.
A committed model change has one undo entry named `Model MCP: <tool name>`, an Activity record, and a summary.
A procedure that changes nothing leaves no undo entry.
Long calls can return `status:running`, or `status:waiting_approval` when Revit is waiting for local consent.
Polling `revit_jobs` with the returned job ID retrieves the original result.
A timeout or failed verification can follow a committed change.
Resubmitting can repeat that change.

The first local run of an execution binding in each Revit process opens an approval window named **Run &lt;label&gt;**.
A changed definition or transaction mode requires a new review.
The window shows the complete source inline with line numbers and wrapping.
**Approve and run** becomes available after the window has been in the foreground for 1.5 seconds.
**Deny** or Escape leaves the tool unapproved.
Managed input digests appear before the selected snapshot is parsed.
The ribbon review set is separate from the MCP token-confirmed set.
A local approval never waives an MCP token, and an MCP token never waives the local review.

In the Store distribution without administrator policy, **Code** starts off each session.
With the switch on, each chat run requires a separate approval in Revit, even for a reviewed revision, read mode, or a dry run.
An AI app confirmation token, a saved-tool signature, and pack installation do not grant this approval.
The approval click comes from the person controlling the Revit desktop; it is not a sandbox.

Tools with inputs open a schema-generated form with typed controls, optional-field labels and a hint below each field.
The window title is the tool label.
A parameter without a title shows its name as words: `max_count` becomes **Max count**.
An optional yes or no input is a list with **Not set**, **Yes** and **No**.
Validation uses the same Core validator as `revit_run_tool` and identifies the field by its label in errors.
An empty or whitespace-only text box is omitted from arguments; a required field then reports its missing field label before execution.
Optional blank text boxes and enum fields without a selection are also omitted.
The form remembers the last validated arguments for the current Windows user.
**Run** executes the tool; **Cancel** closes the form.
Action tools with inputs also offer **Preview**, which rolls back Revit model changes and displays the result.
Preview cannot undo changes to files or data sent over the network.
Transaction mode comes from **Edit…** in the **My tools** window, not from a per-run choice.
Tools without inputs skip the form and use the stored transaction mode.
Action tools without inputs require **Run &lt;label&gt;?** confirmation before execution.
Read tools run with rollback.
Execution displays a wait cursor and a status window.
The result window shows **Done**, **Preview** or **Failed**, followed by the summary.
A preview also shows **The model was not changed.**
If Revit does not confirm the rollback, it shows **Changes may remain in the model. Check the model before you save it.** instead.
It shows the returned value and log when present, truncated for display with **Copy result**.

![Run form of an action tool with one text input, Preview and Run](screenshots/my-tools-run-form.png)
![Result card of a read tool with the returned value and Copy result](assets/v3/result-cards.png)

## Test a tool

`revit_test_tool` runs test cases and reports what each one proved.
Pass `name` for a saved tool or `code` for an inline script.
A suite holds 1 to 50 cases with distinct names.

```json
{
  "name": "count_walls",
  "cases": [
    { "name": "compiles", "compile_only": true, "expect": { "max_script_warnings": 0 } },
    {
      "name": "counts concrete walls",
      "args": { "label": "Concrete" },
      "expect": {
        "max_seconds": 5,
        "blast_radius": { "added": { "max": 0 }, "modified": { "max": 0 } },
        "result": [{ "path": "$", "equals": 12 }]
      }
    },
    { "name": "needs a label", "expect": { "error_contains": "args.label" } }
  ]
}
```

| Case field | Meaning |
| --- | --- |
| `name` | Required label, up to 120 characters. |
| `args` | Arguments of a saved tool. Inline code takes none. |
| `transaction` | `auto` (default) or `group`. An installed pack fixes its own mode. |
| `compile_only` | Compile the source and never run it. |
| `expect.compiled` | Default `true`. |
| `expect.success` | Default `true`, or `false` when `error_contains` is set. |
| `expect.error_contains` | Text in the script error, or in a compile error when `compiled` is `false`. |
| `expect.max_script_warnings` | Limit for the script warnings of the compile check. |
| `expect.max_seconds` | Limit for the measured script time, without compilation or waiting. |
| `expect.blast_radius` | `min` and `max` for `added`, `modified` and `deleted` elements. |
| `expect.result` | List of `path`, `equals` and an optional numeric `tolerance`. Paths support `$`, `.key`, `['key']` and `[0]`. |

Every case that runs is a dry run. There is no option to commit.
Rollback covers model changes only. It does not undo file, process or network effects.
In a workshared model, rolled-back edits can leave elements borrowed. The report warns about it; use a detached copy for tests.

### Read the report

| Status | Meaning |
| --- | --- |
| `passed` | The response proves every assertion and the rollback. |
| `failed` | At least one assertion is wrong. `failedAssertions` lists the expected and actual values. |
| `uncertain` | Evidence is missing. `unproven` gives the reason. |
| `needs_confirmation` | The suite waits for a token. |

Each case reports `compileMs`, `executeMs`, `scriptWarnings` and `blastRadius`. Script and compile errors carry the line in your source.
The suite is `failed` when any case failed, and otherwise `uncertain` when any case is uncertain.
An unknown outcome or an unverified rollback stops the suite, because later cases could see a changed model.
`stop_on_failure=true` also stops after the first case that did not pass.
Cases that did not run are listed in `skipped` with `skippedCount`.
A case whose response has skipped, truncated or partial data is `uncertain`, unless the full result is available. The report keeps `skipped` and `skippedCount`.
`timeout_seconds` limits each case, from the compile check to the last poll. A case that is still running after that is `uncertain`, and its `jobId` works with `revit_jobs`.

With several Revit processes, cases that run need `process_id` or a `doc:` document ID, like any other action.
Each run of a saved tool names the definition that was read. If the tool changed since then, the add-in refuses the run and the case is `uncertain`.

A saved tool that is not yet confirmed in this Revit session returns the usual challenge with `status: "needs_confirmation"`.
Repeat the same call with `confirm_token`. Finished cases are kept, and the suite continues from the waiting case.
A changed request needs a new token, including another `junit_path` or `timeout_seconds`. Pending suites are lost when the MCP server restarts.

`junit_path` writes a JUnit XML report on the client machine when the suite finishes.
It must be a new `.xml` file, inside `REVIT_MCP_OUTPUT_ROOT` when that is set.
Failed cases become `failure`, uncertain cases `error`, and cases that did not run `skipped`.

`compile_only` cases work while the read-only lock is on, for saved tools and inline code.
Machine policy that disables C# code also blocks reading saved tools. Pass `code` with `compile_only` cases there.
Tools with a managed form accept `compile_only` cases only.

### Store cases with the tool

`revit_save_tool` accepts the same list as `tests`. `revit_test_tool(name)` without `cases` runs the stored list.
Omit `tests` to keep the stored cases of the previous revision. Pass `[]` to remove them.
Stored cases are part of the approved definition. Changing them needs the same confirmation as changing the tool, and the next run asks for a new token.
`revit_get_tool` returns them, and the import and save reviews show them.
Stored cases are limited to 64 KB.
With `REVIT_MCP_REDACT_PATHS=1` on the AI-side server, stored cases run with their original paths and are shown redacted.
When path redaction on the Revit workstation changes the stored cases, they do not run. Pass `cases` instead.
Do not save redacted cases back, because that replaces the stored paths.
Assertions compare the original text. When the Revit workstation already redacted that text, the assertion is `uncertain`.

Exported files and packs keep the cases, and the fingerprint covers them.
Older versions still run saved tools that have cases, but they drop the cases when they save a new revision.
Older versions refuse shared files and packs that contain cases. Remove the cases before sharing with them.
A pack with cases also needs this version in every Revit that shares the same Windows user's tool store.

## Tool UI and Design Kit

Saved tool forms, code views and result dialogs follow [the Model MCP Design Kit](design/ui-kit.md).
MCP clients read the same rules at `revit://guides/ui-kit`.

## Ribbon and saved tools

Packs and saved tools that you put on the ribbon appear on the single **Model MCP** tab, right next to the **Model MCP** panel.
There is no separate **My tools** tab.
The ribbon refreshes at startup, after a save or deletion through MCP in this process, and after the **My tools** window closes.
Each refresh reads the shared per-user store, including changes made by another Revit process.
The **My tools** window opens without a document; tool buttons require an active document.

![Model MCP ribbon tab in Revit 2026 with favorites, groups and small buttons](assets/v4/ribbon.png)

Your own tools that are on the ribbon come first in **Made by you**, in ribbon order.
Other valid tools follow by label; invalid tools appear last with a reason.
A tool that is switched off stays available to AI apps and **Run**.
**Show details** in the **⋯** menu opens the full description, the inputs, **Read-only** or **Edits model**, the saved date and **View code**.
**View code** opens a read-only source viewer with metadata and **Copy code**.

The **⋯** button or a right click opens **Run…**, **Edit…**, **Export…** and **Delete…**.
Your own ribbon tools also have **Move up** and **Move down** for the order inside their group.
**Edit…** opens **Edit tool** with a label of 1 to 80 characters, **Load PNG…**, **Use default** and **This tool manages its own model changes**.
The label overrides the schema root title; the MCP name remains the identifier.
That checkbox stores `group` when ticked and `auto` otherwise.
The default transaction mode is `auto`.
Icons use the default script icon or an imported, single-frame PNG of at most 256 KB and 1024 pixels per dimension.
Imported icons are resized into 16 px and 32 px copies.
Stored and imported PNG dimensions are checked before full pixel decoding.

`Ctrl+F` focuses search; `Esc` clears a nonempty search.
On a focused row, `Enter` runs the tool, `F2` opens **Edit tool**, `Delete` requests deletion, `Alt+Up` and `Alt+Down` move ribbon tools, and the menu key opens actions.
The read-only lock disables changes to presentation, import, deletion and execution.
Policy refusals disable the corresponding import, export, source-view, run and delete controls.
Disabled controls carry the refusal as a tooltip.
Invalid tools cannot run or be edited or exported, but allow confirmed deletion.
**Delete…** requires confirmation.
The windows have no animation.
An empty list explains how to save or import the first tool.
Load errors appear in the window.

`revit_delete_tool(name)` returns a confirmation challenge.
A confirmed repeat deletes the tool and all its saved versions.
Deletion cannot be undone in Revit.

### Arrange the ribbon

You choose the groups, their names and their tools.
There are three kinds of groups for your own tools:

| Group | Looks like | Room |
| --- | --- | --- |
| **Favorites** | Large buttons on the **Favorites** panel | 8 tools |
| Menu | One menu with your label on the **All tools** panel | 15 tools |
| Small buttons | A panel with your label and small buttons stacked by three | 15 tools |

You can have **Favorites** and up to 12 more groups in any mix, so the ribbon holds up to 188 of your own tools.
A tool sits in one group.
Tool packs have their own panels and do not use these groups.

Select **Arrange ribbon** in the **My tools** window.
**Ribbon groups** on the left lists the groups with counts such as `12 / 15`.
There you use **New group…**, **Rename…** and **Delete…**, move groups, and choose **Menu** or **Small buttons**.
The right side lists the tools of the selected group.
There you use **Add tools…**, **Hide from ribbon** and **Move to…**, and move tools up and down.
A hidden tool stays in **My tools**.
When you delete a group with tools, choose whether they move to another group or leave the ribbon.
The preview at the top shows the result.
Nothing is saved until you select **Save**.
If another window or another Revit saved a layout in the meantime, the dialog asks before it replaces that layout.

For one tool, the **Group** list in the **My tools** window does the same.
**New group…** in that list adds a group.

Until you arrange anything, the first 8 tools on the ribbon are favorites and the rest go to the menus **More**, **More 2** and so on.
This is also what you see after an update from version 3.
After you save a layout, a new tool goes to the group marked **Put new tools in this group**.
If no group is marked or it is full, the tool goes to an automatic **More** menu.
When there is no free place, the tool stays in the list only and the window says so.

#### Which changes need a restart

| Change | When it applies |
| --- | --- |
| Names, order and tools of Favorites and groups | At once |
| New and deleted groups | At once |
| **Menu** to **Small buttons** or back | At once while Revit still has a free group place in this session |
| The same change when all 12 group places were already used in this session | After a Revit restart |
| Position of a new small button panel next to pack panels | After a Revit restart |

Revit cannot remove or convert a button that it already shows.
When a restart is needed, the window says **Restart Revit to apply the new layout.**
Until then the tools stay in the old kind of group and keep working.

## Share a tool

**Export as pack…** in the **⋯** menu of **Made by you** lists every valid tool with checkboxes and **Select all**.
All tools are selected by default.
**Export…** in a tool's actions opens the same list with only that tool selected.
One selected tool is written to `<name>.mcptool.json`.
Two or more selected tools are written to one `.mcptools.json` pack, with the default filename `model-mcp-tools.mcptools.json`.
Export follows `get-tool` policy and remains available under the workstation read-only lock.
The export warning lists possible file paths, web addresses, email addresses, local user or computer names, and open model or project names embedded in the tool text.
The scan is a heuristic, not a privacy guarantee; the author still reads the label, description, parameters and source before sharing.
An unfinished scan is reported explicitly; export still requires confirmation when the scan cannot finish.
Cancel is the default when the warning appears.

**Import tools…** in the **⋯** menu of **Made by you** accepts several single-tool files and packs at once, even with an empty list or no open document.
Import follows `save-tool` policy and the workstation read-only lock.
Before anything is saved, the review lists each tool with a checkbox and a state:

| State | Selection |
| --- | --- |
| **New** | Ticked by default |
| **Replaces existing** | Unticked by default; selecting it displays a replacement warning |
| **Already installed** | Cannot be selected |
| **Cannot import** | Cannot be selected; the expanded row gives the reason |

Expanding a valid row shows the editable tool name, metadata, full source, inputs and fingerprint.
A name collision replaces the active revision; changing the tool name imports a separate tool.
Identical exported content is **Already installed**.
**Select all** selects eligible tools, including replacements.
If the installed revision changes during review, import refuses that tool's save.
Compilation happens only after the user confirms import, without executing the source.
Import saves the ticked tools individually as new local saves.
Stopping import leaves completed saves in place; a failed entry does not undo other imports.
Import signs each save with the importing Windows user's local approval key.
Replacement preserves existing visibility, order and remembered arguments.
New tools go on the ribbon while it has room; the others stay in the list only, and the window says how many.
Approval data is not transferred.
The first local run of an unreviewed name and revision still requires review, and the first MCP run still requires its independent confirmation token.
Imported C# retains the Windows user's file, network and Revit API rights.
Import only code that has been read or comes from a trusted author.

![Install pack review listing the tools to install and their states](assets/v3/install-pack.png)

Chat exchange uses the `Documents/Model MCP/Packs` folder on the computer running the AI-side server.
The server creates it on first use.
`REVIT_MCP_EXCHANGE_ROOT` can select an existing user-scoped folder instead.
The local and SSH transports accept file names or absolute paths inside this folder; HTTP accepts basenames only.
Install and diff require the `.mcptools.json` file in this folder.
Exports create a new file in the same folder and never replace an existing file.

The version 1 file is one flat UTF-8 JSON object without a BOM.
Import tolerates a leading UTF-8 BOM and files up to 4 MB.
Each tool inside a pack has the same 4 MB limit.
A pack is a UTF-8 JSON object with `format` set to `revit-model-mcp/tool-pack`, `formatVersion` set to `1`, and a `tools` array of single-tool objects.
Packs contain 1 to 100 tools and at most 16 MB.

| Member | Type | Content |
| --- | --- | --- |
| `format` | string | `revit-model-mcp/tool` |
| `formatVersion` | number | `1` |
| `name` | string | Tool identifier |
| `label` | string | Display label |
| `description` | string | Tool description |
| `mode` | string | `read` or `action` |
| `testedRevitYears` | array of numbers | Distinct ascending years |
| `transaction` | string | `auto` or `group` |
| `parameters` | string | JSON schema text |
| `code` | string | Normalized source |
| `icon16` | string | Base64 16x16 PNG or empty |
| `icon32` | string | Base64 32x32 PNG or empty |
| `tests` | string | Optional JSON text with the [test cases](#test-a-tool) |
| `fingerprint` | string | Lowercase SHA-256 of canonical exported values |

Both icons are present or both are empty; stored PNG headers are checked before pixel decoding.
Single-tool files and packs never contain remembered arguments, hidden flags, presentation order, author, creation dates, revision history, approval signatures or the approval key.
Hard-coded private data in exported text is still part of the file.
The fingerprint checks integrity and permits comparison between people; it is not a signature and does not authenticate the author.
Its canonical payload contains every other member in ordinal alphabetical order with deterministic JSON escaping and no whitespace.
File whitespace, escaping, BOM and line endings do not affect that fingerprint.

## Storage and security

Revisions live under `%LOCALAPPDATA%\RevitModelMcp\tools\<name>\<revision>.json` for the current Windows user.
The `active` file selects one revision.
Writes use temporary files, flush to disk, and atomically replace each destination.
A store lock serializes saves and deletions across Revit processes.
Each tool retains at most 20 revisions.
Saves delete the oldest non-active revisions above that limit.
Lock acquisition retries for up to two seconds and then reports `My tools store is busy` without a path.
The revision hash covers source normalized to LF line endings with outer whitespace removed and one final newline.
Approval also covers metadata and schema with a store-local HMAC signature.
A changed source, signature, schema, mode, or pointer causes `revision not approved` at run time.
Copying revision files from another store does not approve them; use **Import tools…** or **Install pack from file…** with source review or the MCP save confirmation flow.
The local approval key remains in the per-user tools directory.

Presentation lives separately under `%LOCALAPPDATA%\RevitModelMcp\tool-presentation\<name>.json`.
It contains the display label, resized PNG copies, hidden flag, sort order, transaction mode and last arguments.
The default label uses the schema root `title` when present; otherwise, it replaces underscores in the internal name with spaces and capitalizes the first letter.
An existing presentation label takes precedence over the root title.
Saving a presentation change, such as visibility or order, preserves the current label.
The ribbon layout is one file in the tool store, `%LOCALAPPDATA%\RevitModelMcp\tools-v2\.ribbon-layout.json`, of at most 64 KB.
It holds the groups, their labels and the order of tools; the hidden flag stays in the presentation file.
A damaged layout file gives the default arrangement and a notice; the next save keeps a copy as `.ribbon-layout.damaged.json`.
A layout file from a newer version is never overwritten.
Presentation never changes an approved revision, its hash or its signature.
Missing or corrupt presentation files use defaults and do not damage the approved catalog.
Deleting a tool also attempts to delete its presentation file.
A missing presentation file or folder is harmless; a locked or read-only file leaves a neutral cleanup note without changing the successful tool-deletion result.
The ribbon refreshes after deletion even when presentation cleanup cannot finish.
Labels and last used arguments are stored unencrypted in the Windows user's profile.
Secrets do not belong in tool arguments or display labels.
Shared-file import accepts single-tool files up to 4 MB and packs of at most 100 tools and 16 MB.

Saved C# has full Revit API access and the Windows user's file and network rights.
Neither read mode nor dry run is a sandbox for file or network operations.
The approval files defend against accidental edits and unapproved imports, not an attacker who controls the Windows account and its approval key.
The workstation read-only lock blocks saving, deleting, and running tools, including read-mode and dry-run execution, just as it blocks `revit_execute_code` with `dry_run=true`.
List and review remain available while locked.
All saved tool commands inherit `ExecuteCode`, channel defaults, and restrictions on `execute-code` in addition to their own tool policies.
An administrator's policy cannot be lifted through chat or ribbon.
Response path redaction preserves tool source, parameters, and description in save and get previews.
Model paths elsewhere in responses remain redacted.
The add-in log has one line for each tool run: name, first 12 characters of the revision, input names without values, and where it was started (the ribbon or the AI app).
Validation rejects Unicode Format characters in source, names, descriptions, and parameter names.
Saved source itself remains local user data and must not contain credentials.

## My tools threat model

Approval protects against silent tool replacement between sessions by requiring a first-run confirmation in every Revit session.
The confirmed set exists only in Revit process memory and distinguishes execution bindings, not just source hashes.
Saving a revision with a valid HMAC does not add it to that set.
The approval key is readable by code executing as the Windows user.
Approval does not protect against a client that can already execute code in the current session.
`execute_code` dry-run semantics remain unchanged; rollback covers Revit model changes and does not sandbox file or network access.
Internal `ToolStore` and `ToolDefinition` types prevent direct script calls through the Core assembly surface as defense in depth, not as a security guarantee.
My tools use the same machine policy, workstation read-only lock, transport authentication, and execution gates as `execute_code`.
Import review is the only barrier against a hostile shared file.
The fingerprint does not authenticate its source or limit the imported code's rights.

A click in Revit is a local human action, not an MCP token exchange.
It enters the same `run-tool` execution pipeline with approval/HMAC, active revision, argument validation, machine policy, store-channel rules, workstation lock, transaction ownership, named Undo and Activity gates.
The revision is checked again after the local dialogs; replacing it during review refuses execution.
The first-run review protects against unnoticed revision changes and untested Revit years.
It does not prove that the source is safe or limit its capabilities.
Saved C# retains full Revit API access and the Windows user's file, network and process rights.

## Verification

Core tests cover normalized hashes, argument validation, approval binding, tamper refusal, persistence, atomic file cleanup, catalog limits, presentation defaults and corruption, ribbon layout and limits, form validation, independent session confirmations, refusal mapping, cross-store sharing, canonical fingerprints, malformed share refusals and private-data scan limits.
Python tests cover schemas, confirmation forwarding, annotations, policy refusals, and the test case runner.
Run the following workstation checklist in Revit 2022 and 2026 at minimum; other supported years also require workstation verification.

1. Check Favorites, menu groups and small button groups at 0, 24 and 120 tools, the restart message, hidden and overflow tools, zero-document **My tools** window, and refresh after MCP save/delete, **My tools** close and changes in another Revit process.
2. Check first-use revision review, tested-year warnings, independent MCP tokens and ribbon review, and confirmation of every action run.
3. Check typed fields, named validation errors, remembered arguments, Preview rollback, and stored `auto`/`group` modes both with and without a parameter form.
4. Check the workstation lock, `ExecuteCode=off`, `ToolDeny` for `run-tool`, ToolAllow, and both Store authorization routes.
5. Check **Arrange ribbon** by keyboard, a layout change in a second Revit process, label editing, Move up/down, ribbon switches, default and custom icons, oversized or corrupt stored/imported PNG rejection before pixel decoding, keyboard order, both themes and no animation.
6. Delete through MCP and the **My tools** window without prior presentation data, then with locked or read-only presentation data; verify successful deletion, a neutral note without local paths, and immediate ribbon refresh.
7. Check named Activity rows, one named Undo entry, audit source without argument values, result copying and truncation, and wait feedback during long execution.
8. Export under one Revit year and Windows user, then import under another year and user; check source, parameters, icons and local approval.
9. Check identical-content import, name collision replacement, rename during import, and refusal when the installed revision changes during review.
10. Check locked import refusal, locked export, `save-tool` and `get-tool` policy refusals, broken or oversized files, and invalid icons.
11. Check the untested-year warning, compile errors after Import, cancellation without compilation, and independent first-run local review and MCP confirmation after import.

## Queued requests after local dialogs

MCP requests can remain queued while a modal Revit command is open.
Pending requests also use Revit's Idling API context after the command returns.
The same execution guard services native ExternalEvent callbacks and idle recovery; a delayed callback cannot replay an already serviced request.
An exception while raising a native wake-up does not discard the pending request.

To verify recovery in Revit 2022 and 2026:

1. Start a fresh session and confirm that MCP ping and list-tools complete.
2. Open the **My tools** window, then **Edit…**, and submit an MCP ping while **Edit tool** remains open.
3. Close **Edit tool** and the **My tools** window; verify that the queued ping completes once after Revit becomes idle, then submit another ping and list-tools.
4. Repeat with an overflow tool run from the **My tools** window, label editing, **Use default**, valid PNG, rejected PNG imports, **View code** and keyboard navigation before closing the dialogs.
5. Compare with the earlier build using the same sequence and inspect request completion and Activity; a fresh heartbeat alone is not proof of working dispatch.

## Approval across Revit versions

Approval belongs to the Windows user's store, not to an individual Revit year or .NET runtime.
All installed Revit versions need an add-in containing the cross-runtime approval fix.
The HMAC uses the UTF-8 text stored in the revision file without reserializing the parsed definition.
New saves use fixed member order, deterministic string escaping and invariant number formatting.
The source revision hash and the existing store-local approval key are unchanged.
Unmodified legacy revision files and their signatures remain valid, including files written with either .NET Framework control-character escape policy.
Editing or reformatting a signed revision file requires source review and approval again; restoring the original signed file also restores its approval.

Core tests pin the canonical UTF-8 payload hash, HMAC and confirmation binding to fixed vectors and exercise both legacy escaping policies.
These tests execute on modern .NET.
Workstation verification must save and approve a tool with multiline source and non-ASCII metadata in Revit 2026, list and run it in Revit 2022, then repeat in the reverse direction without changing the shared key or approving again.
