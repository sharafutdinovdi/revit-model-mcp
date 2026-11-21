# Revit script library

`Lib` is available without imports in both a script body and `public static object Execute(ScriptContext ctx)`.
Model helpers use the target document, not whichever document happens to be active.
IDs are `long`.
Numbers use mm, m2, m3, or degrees for length, area, volume, or angle; plain numbers are unchanged.
Other measurable parameters return Revit-formatted text and do not support writes through `Lib`.
Only string, integer, and double parameters support writes.
Writes require a transaction already open in `auto` or `group` mode and use the script's existing confirmation and rollback rules.

- `Lib.Query(string category, params string[] parameters) -> IReadOnlyList<Lib.ElementRow>`: Category instance rows with `Id` and case-insensitive `Values[name]`; accepts Revit category labels, English aliases, or names such as `OST_Walls`.
- `Lib.GetParameter(long id, string name) -> object?`: Reads a named parameter from an instance or its type; returns `string`, `int`, `double`, `long` for an element reference, or `null` for a missing or unset value.
- `Lib.SetParameter(long id, string name, object value) -> bool`: Writes a matching instance parameter first, then looks on the type; a type write affects all instances of that type. A return value of `false` reports a skipped write.
- `Lib.Levels() -> IReadOnlyList<Lib.LevelRow>`: `Id`, `Name`, and `ElevationMm`, ordered by elevation.
- `Lib.Views(string? type = null, string? nameContains = null) -> IReadOnlyList<ViewListItem>`: Non-template views with `Id`, `Name`, `Type`, `Level`, `Scale`, and `Template`; type and name filters ignore case.
- `Lib.Sheets() -> IReadOnlyList<SheetListItem>`: Sheets with `Id`, `Number`, `Name`, `TitleBlock`, `RevisionCount`, `ViewportCount`, and `ViewIds`; `ViewIds` includes placed schedules.
- `Lib.Rooms() -> IReadOnlyList<Lib.RoomRow>`: Rooms with `Id`, `Number`, `Name`, `Level`, `AreaM2`, and `VolumeM3`; includes unplaced rooms and excludes boundaries.
- `Lib.Selection() -> IReadOnlyList<long>`: Selected IDs in the target UI document; returns an empty list and records an omission if there is no target UI document.
- `Lib.Table(string[] columns, IEnumerable<object?[]> rows) -> object`: An object with `columns` and `rows`; each row must contain one cell per column.
- `Lib.ReadTable(string? inline, string? path) -> SpreadsheetTable`: Reads one table from the run form's inline argument or its registered spill path; supply exactly one. `Columns` holds the headers and `Rows` holds cells in header order (missing trailing cells are omitted).
- `Lib.Skipped -> IReadOnlyList<SkippedRead>`: Reported omissions for this execution, with `What` and `Reason`.

Parameter lookup accepts visible names, built-in names or aliases, and shared parameter GUIDs.
An instance match takes precedence over a type match.
Absent or ambiguous parameter names are reported as skipped; unset parameters return `null` without an omission.
When any omission occurs, `returnValue` contains `skipped`, `skippedCount`, and `value` (the script's original return value); at most 100 skip details are listed.

## Query category and return a table

```csharp
var walls = Lib.Query("OST_Walls", "Mark");
var cells = walls.Select(wall => new object[] { wall.Id, wall.Values["Mark"] });
return Lib.Table(new[] { "ID", "Mark" }, cells);
```

## Read a parameter on the first selected element

```csharp
var selection = Lib.Selection();
var mark = selection.Count == 0 ? null : Lib.GetParameter(selection[0], "Mark");
return mark;
```

## Set a wall height in millimeters

```csharp
var selection = Lib.Selection();
var changed = selection.Count > 0 && Lib.SetParameter(selection[0], "WALL_USER_HEIGHT_PARAM", 2700d);
return changed;
```

## List sheets and levels

```csharp
var sheets = Lib.Sheets();
var levels = Lib.Levels();
return new { sheets, levels };
```

## List rooms and floor plans

```csharp
var rooms = Lib.Rooms();
var plans = Lib.Views(type: "FloorPlan");
return new { rooms, plans };
```
