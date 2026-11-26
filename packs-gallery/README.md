# Pack gallery

Each gallery pack has its own directory and one `.mcptools.json` file ready for **My tools > Install from file…**.
The gallery has no runtime index or network installer.
Review the source of each member before installing.
Installation does not grant approval to run code.

[Door schedules](door-schedules/door-schedules.mcptools.json) exports a door workbook, updates door marks by element ID, and compares input marks with the target model.
The workbook contains `Element ID`, `Mark`, `Level`, `Type`, `Width (mm)`, and `Height (mm)` on the `Doors` sheet.
The update and comparison accept a workbook with the `Doors` sheet or a CSV with `Element ID` and `Mark` columns.
Enter nonblank marks in a copy of an export from the target document, then select **Preview changes** before applying an update.
The [duplicate Mark fixture](door-schedules/duplicate-marks.csv) verifies that **Compare doors by mark** declines an input that repeats a key before it reads the model.
The comparison also reports duplicate model matches without selecting a door.

[Model checks](model-checks/model-checks.mcptools.json) counts host-model doors, finds doors with empty marks, groups model warnings, and finds views not on sheets.
The three detail checks can produce CSV reports and do not write to the model.

See [Revit script library](../docs/script-library.md#managed-files) for typed input, output and receipt declarations.
