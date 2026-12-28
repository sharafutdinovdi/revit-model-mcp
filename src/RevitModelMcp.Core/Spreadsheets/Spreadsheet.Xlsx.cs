using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Spreadsheets;

public static partial class Spreadsheet
{
    private const int MaxEntryBytes = 32 * 1024 * 1024;
    private const int MaxExpandedBytes = 128 * 1024 * 1024;
    private const string SpreadsheetNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string DocumentRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";

    private static SpreadsheetTable ReadWorkbook(Stream input, string? sheetName, CancellationToken cancellationToken)
    {
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, true);
        if (archive.Entries.Count > 256) throw new InvalidDataException(Loc.Source("Workbook has too many ZIP entries."));
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        long declaredBytes = 0;
        foreach (var entry in archive.Entries)
        {
            ValidatePart(entry.FullName.TrimEnd('/'));
            if (entry.FullName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) &&
                entry.FullName.IndexOf("vba", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new InvalidDataException(Loc.Source("Remove macros and save the workbook as XLSX."));
            if (!entries.TryAdd(entry.FullName, entry)) throw new InvalidDataException(Loc.Source("Workbook has duplicate ZIP entries."));
            if (entry.Length > MaxEntryBytes || (declaredBytes += entry.Length) > MaxExpandedBytes) ExpansionExceeded();
        }

        var expandedBytes = 0;
        var workbookPart = FindPart(Relationships("_rels/.rels"), "officeDocument");
        if (workbookPart is null) throw new InvalidDataException(Loc.Source("Workbook relationship is missing."));
        var separator = workbookPart.LastIndexOf('/');
        var workbookFolder = workbookPart.Substring(0, separator + 1);
        var workbookName = workbookPart.Substring(separator + 1);
        var workbookRelationships = Relationships(workbookFolder + "_rels/" + workbookName + ".rels", workbookFolder);
        var sheets = new List<(string? Name, string? Id)>();
        var sheetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var epoch1904 = false;
        Visit(workbookPart, reader =>
        {
            if (Is(reader, "workbookPr") && reader.Depth == 1)
                epoch1904 = reader.GetAttribute("date1904") is "1" or "true";
            if (!Is(reader, "sheet") || reader.Depth != 2) return;
            if (sheets.Count == 32) throw new InvalidDataException(Loc.Source("Workbook has too many sheets."));
            var name = reader.GetAttribute("name");
            if (string.IsNullOrWhiteSpace(name) || !sheetNames.Add(name!))
                throw new InvalidDataException(Loc.Source("The workbook contains a missing or duplicate worksheet name."));
            sheets.Add((name, reader.GetAttribute("id", DocumentRelationships)));
        });
        var selected = sheetName is null ? 0 : sheets.FindIndex(sheet => string.Equals(sheet.Name, sheetName, StringComparison.OrdinalIgnoreCase));
        if (selected < 0)
            throw new InvalidDataException(Loc.Source("The workbook has no {0} sheet. Rename the worksheet or choose another workbook.", sheetName));
        if (sheets.Count == 0) throw new InvalidDataException(Loc.Source("This workbook has no worksheet."));

        var sharedStrings = new List<string>();
        var sharedPart = FindPart(workbookRelationships, "sharedStrings");
        var sharedBudget = new TableBudget(cancellationToken);
        if (sharedPart is not null)
        {
            Visit(sharedPart, reader =>
            {
                if (!Is(reader, "si") || reader.Depth != 1) return;
                if (sharedStrings.Count == MaxCells) throw new InvalidDataException(Loc.Source("Workbook has too many shared strings."));
                var text = ReadTextRuns(reader);
                sharedBudget.AddText(text);
                sharedStrings.Add(text);
            });
        }
        var dates = new WorkbookDates(epoch1904);
        if (FindPart(workbookRelationships, "styles") is string stylesPart) Visit(stylesPart, dates.ReadStyle);

        var selectedRows = new List<object?[]>();
        var budget = new TableBudget(cancellationToken);
        for (var sheetIndex = 0; sheetIndex < sheets.Count; sheetIndex++)
        {
            if (sheets[sheetIndex].Id is not string sheetId || !workbookRelationships.TryGetValue(sheetId, out var sheet))
                throw new InvalidDataException(Loc.Source("A worksheet is missing from the workbook."));
            if (sheet.Type != DocumentRelationships + "/worksheet")
            {
                if (sheetIndex == selected) throw new InvalidDataException(Loc.Source("Choose a workbook with a data worksheet."));
                continue;
            }
            var lastRow = 0;
            var keep = sheetIndex == selected;
            Visit(sheet.Target, reader =>
            {
                if (!Is(reader, "row") || reader.Depth != 2) return;
                var rowNumber = lastRow + 1;
                if (reader.GetAttribute("r") is string rowReference &&
                    (!int.TryParse(rowReference, NumberStyles.None, CultureInfo.InvariantCulture, out rowNumber) || rowNumber <= lastRow || rowNumber > MaxRows))
                    throw new InvalidDataException(Loc.Source("Worksheet row reference is out of order or exceeds the row limit."));
                while (++lastRow < rowNumber) Add([], keep);
                var row = new List<object?>();
                using var cells = reader.ReadSubtree();
                while (cells.Read())
                {
                    CheckDepth(cells, 2);
                    if (!Is(cells, "c") || cells.Depth != 1) continue;
                    var reference = cells.GetAttribute("r");
                    var column = reference is null ? row.Count : ReadColumn(reference, rowNumber);
                    if (column < row.Count || column >= MaxColumns) throw new InvalidDataException(Loc.Source("Worksheet cell reference is out of order or exceeds the column limit."));
                    while (row.Count < column) row.Add(null);
                    row.Add(ReadCell(cells, sharedStrings, dates));
                }
                Add(row.ToArray(), keep);
            });
        }

        foreach (var entry in entries.Values)
        {
            if (entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
                ReadXml(entry, static _ => { });
            else
            {
                using var stream = Open(entry);
                stream.CopyTo(Stream.Null);
            }
        }
        return WithHeaders(selectedRows) with { ReadBudget = budget.Totals };

        void Add(object?[] row, bool keep)
        {
            budget.AddRow(row);
            if (keep) selectedRows.Add(row);
        }

        static string? FindPart(Dictionary<string, (string Type, string Target)> relationships, string type)
        {
            var relationshipType = DocumentRelationships + "/" + type;
            string? target = null;
            foreach (var relation in relationships.Values)
            {
                if (relation.Type != relationshipType) continue;
                if (target is not null) throw new InvalidDataException(Loc.Source("The workbook has duplicate relationships for a required part."));
                target = relation.Target;
            }
            return target;
        }

        Dictionary<string, (string Type, string Target)> Relationships(string part, string folder = "")
        {
            var relationships = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
            Visit(part, reader =>
            {
                if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1 || reader.LocalName != "Relationship" || reader.NamespaceURI != PackageRelationships) return;
                var id = reader.GetAttribute("Id") ?? throw new InvalidDataException(Loc.Source("Relationship ID is missing."));
                var target = reader.GetAttribute("Target") ?? throw new InvalidDataException(Loc.Source("Relationship target is missing."));
                var type = reader.GetAttribute("Type") ?? throw new InvalidDataException(Loc.Source("Relationship type is missing."));
                if (!type.StartsWith(DocumentRelationships + "/", StringComparison.Ordinal) ||
                    type.Substring(DocumentRelationships.Length + 1) is not ("officeDocument" or "worksheet" or "sharedStrings" or "chartsheet" or "styles")) return;
                target = target.StartsWith("/", StringComparison.Ordinal) ? target.Substring(1) : folder + target;
                ValidatePart(target);
                if (!relationships.TryAdd(id, (type, target))) throw new InvalidDataException(Loc.Source("Relationship ID is duplicated."));
            });
            return relationships;
        }

        EntryStream Open(ZipArchiveEntry entry) => new(entry.Open(), count =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((expandedBytes += count) > MaxExpandedBytes) ExpansionExceeded();
        }, entry: entry);

        void Visit(string part, Action<XmlReader> process)
        {
            if (!entries.Remove(part, out var entry)) throw new InvalidDataException(Loc.Source("A required workbook part is missing or reused."));
            ReadXml(entry, process);
        }

        void ReadXml(ZipArchiveEntry entry, Action<XmlReader> process)
        {
            using var stream = Open(entry);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxEntryBytes
            });
            try
            {
                while (reader.Read())
                {
                    CheckDepth(reader);
                    if (reader.NodeType == XmlNodeType.Element && reader.NamespaceURI == PackageRelationships &&
                        reader.LocalName == "Relationship" && reader.GetAttribute("TargetMode") is string mode &&
                        string.Equals(mode, "External", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(Loc.Source("Remove external links from the workbook and choose it again."));
                    if (reader.NodeType == XmlNodeType.Element && reader.NamespaceURI == ContentTypes &&
                        reader.GetAttribute("ContentType") is string type &&
                        (type.IndexOf("macroEnabled", StringComparison.OrdinalIgnoreCase) >= 0 || type.IndexOf("vbaProject", StringComparison.OrdinalIgnoreCase) >= 0))
                        throw new InvalidDataException(Loc.Source("Remove macros and save the workbook as XLSX."));
                    if (Is(reader, "f"))
                        throw new InvalidDataException(Loc.Source("The workbook contains formulas. Replace formulas with values and choose it again."));
                    process(reader);
                }
            }
            catch (XmlException exception)
            {
                throw new InvalidDataException(Loc.Source("Workbook XML is invalid or contains a prohibited DTD."), exception);
            }
        }
    }

    private static bool Is(XmlReader reader, string name) => reader.NodeType == XmlNodeType.Element &&
        reader.LocalName == name && reader.NamespaceURI == SpreadsheetNamespace;

    private static void CheckDepth(XmlReader reader, int parentDepth = 0)
    {
        if (reader.Depth + parentDepth > 32) throw new InvalidDataException(Loc.Source("Workbook XML exceeds the depth limit."));
    }

    private static void ValidatePart(string name)
    {
        if (name.Contains('\\') || name.Contains(':') || name.Contains('%') || name.Contains('?') || name.Contains('#') ||
            name.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException(Loc.Source("Workbook contains an invalid ZIP part name or relationship."));
    }

    private static int ReadColumn(string reference, int row)
    {
        var column = 0;
        var index = 0;
        while (index < reference.Length && reference[index] is >= 'A' and <= 'Z')
        {
            column = column * 26 + reference[index++] - 'A' + 1;
            if (column > MaxColumns) throw new InvalidDataException(Loc.Source("Worksheet exceeds the column limit."));
        }
        if (column == 0 || !int.TryParse(reference.Substring(index), NumberStyles.None, CultureInfo.InvariantCulture, out var referencedRow) || referencedRow != row)
            throw new InvalidDataException(Loc.Source("Worksheet cell reference is invalid."));
        return column - 1;
    }

    private static object? ReadCell(XmlReader cell, List<string> sharedStrings, WorkbookDates dates)
    {
        var type = cell.GetAttribute("t");
        var style = cell.GetAttribute("s");
        var text = default(string);
        using var reader = cell.ReadSubtree();
        while (reader.Read())
        {
            CheckDepth(reader, 3);
            if (Is(reader, "f")) throw new InvalidDataException(Loc.Source("The workbook contains formulas. Replace formulas with values and choose it again."));
            if (reader.Depth != 1) continue;
            if (Is(reader, "is") && type == "inlineStr") text = ReadTextRuns(reader);
            else if (Is(reader, "v")) text = ReadText(reader);
        }
        if (text is null) return null;
        return type switch
        {
            "s" => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index >= 0 && index < sharedStrings.Count
                ? sharedStrings[index] : throw new InvalidDataException(Loc.Source("Workbook contains an invalid shared string index.")),
            "inlineStr" or "str" or "d" or "e" => text,
            "b" => text switch { "0" => false, "1" => true, _ => throw new InvalidDataException(Loc.Source("Workbook contains an invalid boolean cell.")) },
            null or "n" => text.Length == 0 ? null : dates.Format(style, Number(text)),
            _ => throw new InvalidDataException(Loc.Source("Workbook contains an unsupported cell type."))
        };
    }

    private static string ReadTextRuns(XmlReader current)
    {
        var text = new StringBuilder();
        using var reader = current.ReadSubtree();
        var richRun = false;
        while (reader.Read())
        {
            CheckDepth(reader, 4);
            if (reader.Depth == 1) richRun = Is(reader, "r");
            if (Is(reader, "t") && (reader.Depth == 1 || reader.Depth == 2 && richRun))
            {
                var run = ReadText(reader);
                if (text.Length + run.Length > MaxCellLength) throw new InvalidDataException(Loc.Source("Workbook exceeds the cell length limit."));
                text.Append(run);
            }
        }
        return text.ToString();
    }

    private static string ReadText(XmlReader current)
    {
        var text = new StringBuilder();
        using var reader = current.ReadSubtree();
        while (reader.Read())
        {
            if (reader.Depth > 1 || reader.Depth == 1 && reader.NodeType == XmlNodeType.Element)
                throw new InvalidDataException(Loc.Source("A cell value contains invalid XML markup."));
            if (reader.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)) continue;
            var remaining = MaxCellLength - text.Length;
            var buffer = new char[256];
            int count;
            while ((count = reader.ReadValueChunk(buffer, 0, Math.Min(buffer.Length, remaining + 1))) != 0)
            {
                remaining -= count;
                if (remaining < 0) throw new InvalidDataException(Loc.Source("Workbook exceeds the cell length limit."));
                text.Append(buffer, 0, count);
            }
        }
        return text.ToString();
    }

    private static void ExpansionExceeded() => throw new InvalidDataException(Loc.Source("Workbook exceeds the ZIP expansion limit."));

    private sealed class EntryStream(Stream? input, Action<int> countBytes, Stream? output = null, ZipArchiveEntry? entry = null, long limit = MaxEntryBytes) : Stream
    {
        private long _bytes;
#if !NETFRAMEWORK
        private static readonly uint[] CrcTable = CreateCrcTable();
        private uint _crc = uint.MaxValue;
#endif
        public override bool CanRead => input is not null;
        public override bool CanSeek => false;
        public override bool CanWrite => output is not null;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            // .NET Framework ZipArchive reads Position of a non-seekable output stream on dispose.
            get => output is not null ? _bytes : throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read;
            try
            {
                read = input!.Read(buffer, offset, count);
            }
            catch (InvalidDataException) when (entry is not null)
            {
                // Runtimes verify the declared CRC and size themselves and fail with their own message.
                throw new InvalidDataException(Loc.Source("Workbook ZIP expansion does not match its declared entry."));
            }
            Count(read);
            if (entry is null) return read;
#if !NETFRAMEWORK
            var end = offset + read;
            for (var index = offset; index < end; index++)
                _crc = CrcTable[(_crc ^ buffer[index]) & 0xFF] ^ (_crc >> 8);
#endif
            if (read != 0 || count == 0) return read;
            // Some runtimes stop decompressing at the length declared in the ZIP directory.
            var valid = _bytes == entry.Length;
#if !NETFRAMEWORK
            valid &= ~_crc == entry.Crc32;
#endif
            if (!valid) throw new InvalidDataException(Loc.Source("Workbook ZIP expansion does not match its declared entry."));
            return read;
        }
        public override void Write(byte[] buffer, int offset, int count)
        {
            Count(count);
            output!.Write(buffer, offset, count);
        }

#if !NETFRAMEWORK
        private static uint[] CreateCrcTable()
        {
            var table = new uint[256];
            for (var index = 0; index < table.Length; index++)
            {
                var value = (uint)index;
                for (var bit = 0; bit < 8; bit++)
                    value = (value & 1) == 0 ? value >> 1 : 0xEDB88320 ^ (value >> 1);
                table[index] = value;
            }
            return table;
        }
#endif
        private void Count(int count)
        {
            if ((_bytes += count) > limit)
            {
                if (limit == MaxEntryBytes) ExpansionExceeded();
                throw new InvalidDataException(Loc.Source("The output exceeds its file size limit."));
            }
            countBytes(count);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() => output?.Flush();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { input?.Dispose(); output?.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
