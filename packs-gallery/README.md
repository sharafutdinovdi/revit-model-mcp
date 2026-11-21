# Pack gallery

Each gallery pack has its own directory and one `.mcptools.json` file ready for **My tools > Install from file…**.
The gallery has no runtime index or network installer.
Review the source of each member before installing.
Installation does not grant approval to run code.

[Door schedules](door-schedules/door-schedules.mcptools.json) exports a door workbook and updates door marks by element ID.
The exported workbook contains `Element ID`, `Mark`, `Level`, `Type`, `Width (mm)` and `Height (mm)`.
The update accepts either `Element ID` or `ID` plus `Mark` in the first sheet of an XLSX file or in a UTF-8 CSV.
Edit the marks on a copy of an export from the target document, then choose **Preview changes** before applying the update.

## Run form contract

- A `file` input uses two optional string parameters: the block `name` for inline table JSON, and `name` plus `Path` for a product-managed spill file.
  Exactly one parameter is populated for the field.
  `Lib.ReadTable(inline, path)` returns the ordered columns and typed rows.
- An `elements` block passes a JSON array of captured element IDs in the string parameter named by the block.
  An omitted argument means the tool's default scope; an empty array means an explicitly empty selection.
- An `options` block passes the selected choice or boolean to the parameter named by the block.
- A `preview` block runs the installed revision in the existing dry-run transaction path.
  A receipt returns `checkedCount`, `appliedCount`, `skippedCount`, `actionLabel`, and optional four-cell `rows` (source row, element ID, status, change or reason).
  Use `Skipped` as the status for a skipped row.
- A `file` output block uses the block name as a key in the receipt's `files` object.
  Return `Lib.Table(columns, rows)` for the corresponding value, or `null` when the user opted out.
  The form publishes the completed file after execution; it does not pass an output folder to the script.

The prototype supports local run forms.
The spreadsheet upload and download contract for external AI apps does not apply to these forms.
