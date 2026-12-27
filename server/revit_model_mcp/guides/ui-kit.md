# Model MCP Design Kit

## Purpose

The Design Kit keeps Revit UI predictable and ergonomic.
It covers saved tools, tool packs and native add-in dialogs.

## Designing saved tools with `revit_save_tool`

No manual WPF is needed.
Model MCP builds the first-run review dialog, parameter form, progress window and result window from the tool definition and return value.

- Keep `name` short and `snake_case`. Put a short human-readable button label in `parameters.title`.
- Give each parameter a clear `title` and a one-sentence `description`.
- Use `enum` for fixed choices and `boolean` for toggles.
- Use `minimum`, `maximum` and `maxLength` for validation bounds.
- Parameters are primitive: `string`, `number`, `integer` or `boolean`.
- Do not open ad-hoc WinForms, MessageBox or unstyled WPF windows when parameters and return values cover the workflow.
- Return a short plain-language summary plus structured rows, or the path of a written report.
- Useful row fields: `elementId`, `level`, `family`, `oldValue`, `newValue`, `skipReason`.
- Support `dry_run` so users can preview changes before committing.

The built-in result window shows the status, the run summary, the returned value as text and the log.
It does not turn returned rows into tables or links, so keep keys readable and the output short.

## Pack form blocks

A version 2 pack member declares a `form` array. Model MCP owns the window and uses the blocks in declaration order.
`revit_save_tool` creates plain saved tools; it does not accept pack form blocks.
A saved tool appears in My tools under Made by you. It also gets a button on the Model MCP tab while the ribbon has room.
No MCP tool arranges ribbon buttons. Never use desktop or GUI automation to pin a button. Tell the user to open My tools, use the On ribbon switch and the Group list of that tool, or select Arrange ribbon.
To get the table window instead of raw text, return `Lib.Receipt` with optional `columns` (2 to 6 headers) and `rows`. That needs a version 2 pack; a plain saved tool shows a string return as plain multi-line text and other values as JSON.
A managed form belongs in a version 2 exchange file. `revit_export_pack` packages ordered saved tools or re-exports an installed pack; it does not invent a managed form.
Use the [door schedules pack](https://github.com/sharafutdinovdi/revit-model-mcp/blob/main/packs-gallery/door-schedules/door-schedules.mcptools.json) as an exchange example and the [script library reference](https://github.com/sharafutdinovdi/revit-model-mcp/blob/main/docs/script-library.md) for the supported `Lib` calls.

Each block has a unique `name`, a short sentence-case `label`, and a `kind`.
Use a label such as "Door marks", "Scope", or "Excel report".
Do not repeat the tool name or put an instruction inside a label.

| Block | Contract | Rendering |
| --- | --- | --- |
| `file`, `direction: in` | Declares `extensions` (`.csv` or `.xlsx`) and a Boolean `required`. | Spreadsheet drop area and a file picker share the same review, staging, and validation. The form shows the file name, not the staging path. |
| `table` | References one input file by `file` and declares `columns` with `name`, `type` (`text`, `number`, `integer`, or `boolean`), and `required`. Optional `sheet` names an XLSX worksheet; `uniqueKey` names a declared column. | Validates the spreadsheet before the tool runs. The table block does not show a second copy of the input grid. |
| `elements` | Optionally declares a Revit `category`. | Shows the model-wide scope, an interactive picker, and a current-selection action. |
| `options` | Names an existing scalar schema property and can declare `choices` and a `default`. | Shows a Boolean switch, a choice list, or a text field validated by the property schema. |
| `file`, `direction: out` | Declares `extensions` (`.csv` or `.xlsx`). The script supplies a basename and format with `Lib.WriteTable`. | Shows a local output-folder chooser. The result displays the readable file name with Open and Folder actions; the unique run folder is storage only. |
| `preview` | Declares one preview. An action with an input file or element selection requires this block. | Shows result rows on the right with All and Skipped filters, plus Ready for model edits. Changed inputs invalidate the preview. |

Return `Lib.Receipt` with the checked, applied, and skipped counts, a short verb-led action label, and row details in source row, element ID, status, and detail order.
Use `Ready` or `Accepted` for applicable preview rows and `Skipped` with a concrete reason for rejected rows.
Add an optional `columns` array of 2 to 6 header strings to the result object when a domain-specific preview or result table needs its own headings. When `columns` is omitted, the table keeps the four default columns: Source row, Element ID, Status, and Change or reason.
Supply numeric Revit IDs for rows that can be highlighted, selected, or copied.
Use a plain report basename such as `Door marks report`, not a GUID, and let the runtime append the extension.
Progress reports the current phase; Stop takes effect at a safe point.
A result starts with a single line such as "21 rows updated · 3 skipped · 24 checked" and shows the report and skipped rows below.
Use a failure message that identifies the rejected field or row and the next valid action.

## Typography and WPF rendering

| Role | Font | Size |
| --- | --- | --- |
| Display headings (window titles only) | `Archivo` ExtraBold (`KitDisplayFont`) | 18-22 px |
| Interface, controls, tables, body text | `Inter` (`KitFont`, covers Cyrillic) | 12-13 px |
| Element IDs, revisions, hashes, C# code | `Cascadia Mono, Consolas` (`MonoFont`) | 11.5-13 px |

Mandatory rendering settings:

- `TextOptions.TextFormattingMode="Ideal"`
- `TextOptions.TextRenderingMode="Auto"`
- `TextOptions.TextHintingMode="Auto"`
- `RenderOptions.ClearTypeHint="Enabled"`
- `UseLayoutRounding="True"` for crisp 1 px hairlines

Never use `TextFormattingMode.Display` with `Inter` or `Archivo`.
It causes jagged edges and uneven kerning.

## Light and dark palettes

The style is flat and editorial, with hairline borders.

| Token | Light | Dark |
| --- | --- | --- |
| `Surface` | `#F2F5FA` | `#1C2026` |
| `Raised` | `#FFFFFF` | `#242931` |
| `Border` | `#D9E1EC` | `#323B48` |
| `TextHeading` | `#081C38` | `#F1F5FA` |
| `TextBody` | `#23344D` | `#D3DCE8` |
| `Muted` | `#4A5C76` | `#95A4BA` |
| `PrimaryFill` | `#081C38` | `#5BA8FF` |
| `OnPrimary` | `#FFFFFF` | `#081C38` |
| `Accent` | `#368EF5` | `#5BA8FF` |
| `Link` | `#1659AA` | `#7AB9FF` |
| `BrandCyan` | `#3CC7D4` | `#4FD6E2` |
| `Success` | `#15803D` | `#4ADE80` |
| `Warning` | `#B45309` | `#FBBF24` |
| `Error` | `#B91C1C` | `#F87171` |

All dialogs call `KitTheme.Apply(window)`.
The palette follows the Revit theme in Revit 2024 and later and the Windows app theme in Revit 2022 and 2023.
On Windows 11 the title bar and rounded corners match the theme.

## Ergonomics and anti-noise rules

- Place inputs on the left and the preview table on the right. Place the primary action at the bottom right.
- Use a concise, verb-led tool name such as "Update door marks" and report a single result summary before details.
- Show the model title once. Label each input once and keep warnings specific to the action.
- Use "Edits model" and "Writes files" to identify effects. Use errors to identify the failure and recovery action, not internal implementation details.
- Pair a bordered Cancel button with the primary action for working dialogs. Keep product links in My tools and About.
- Use sentence case. Avoid em dashes and en dashes.

## BIM Icon Kit

The BIM Icon Kit supplies vector glyphs for the add-in. Model MCP chooses a domain glyph from the tool name and uses `code-script` when no domain matches.
Each pack member can override its glyph with the `icon16` and `icon32` fields. Supply both as base64 PNGs at the named sizes. Saved tools can import a PNG from My tools.
Glyph names are design references, not additional manifest fields.

| Domain | Icon names |
| --- | --- |
| Doors and elements | `door-sync`, `window-elem`, `wall-elem`, `param-tag` |
| Excel and reports | `excel-export`, `excel-import`, `report-doc`, `schedule-table`, `folder-out` |
| QA and review | `qa-shield`, `warning-audit`, `family-audit`, `room-check` |
| Views and layout | `view-filter`, `sheet-pack`, `grid-datum`, `measure-dim` |
| Coordination and MEP | `link-coord`, `clash-check`, `mep-duct`, `compass-coord` |
| Code and utility | `code-script`, `batch-layers`, `cleanup-broom` |

Accent names: `Blue`, `Cyan`, `Emerald`, `Amber`, `Slate`.

## Custom add-in windows

These types in `RevitModelMcp.Ui.Kit` serve windows built inside the add-in.
Saved C# procedures rely on the generated windows instead.

- Call `KitTheme.Apply(window)`.
- Bind tokens dynamically with `DynamicResource` or `SetResourceReference`. Never copy color values into static snapshots.
- Use `CodeDiffViewer` for C# source and diff views.
- Use `KitDialog` for simple confirmations and notices.
