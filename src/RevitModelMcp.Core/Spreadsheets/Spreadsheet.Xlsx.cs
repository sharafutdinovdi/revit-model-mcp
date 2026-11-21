using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace RevitModelMcp.Core.Spreadsheets;

public static partial class Spreadsheet
{
    private const int MaxEntryBytes = 32 * 1024 * 1024;
    private const int MaxExpandedBytes = 128 * 1024 * 1024;
    private const string SpreadsheetNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string DocumentRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";

    private static SpreadsheetTable ReadWorkbook(Stream input, CancellationToken cancellationToken)
    {
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, true);
        if (archive.Entries.Count > 256) throw new InvalidDataException("Workbook has too many ZIP entries.");
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        long declaredBytes = 0;
        foreach (var entry in archive.Entries)
        {
            ValidatePart(entry.FullName.TrimEnd('/'));
            if (!entries.TryAdd(entry.FullName, entry)) throw new InvalidDataException("Workbook has duplicate ZIP entries.");
            if (entry.Length > MaxEntryBytes || (declaredBytes += entry.Length) > MaxExpandedBytes) ExpansionExceeded();
        }

        var expandedBytes = 0;
        var workbookPart = Relationships("_rels/.rels").Values.SingleOrDefault(relation => relation.Type == DocumentRelationships + "/officeDocument").Target;
        if (workbookPart is null) throw new InvalidDataException("Workbook relationship is missing.");
        var separator = workbookPart.LastIndexOf('/');
        var workbookFolder = workbookPart.Substring(0, separator + 1);
        var workbookName = workbookPart.Substring(separator + 1);
        var workbookRelationships = Relationships(workbookFolder + "_rels/" + workbookName + ".rels", workbookFolder);
        string? firstSheetId = null;
        var sheetCount = 0;
        Visit(workbookPart, reader =>
        {
            if (!Is(reader, "sheet") || reader.Depth != 2) return;
            if (++sheetCount > 32) throw new InvalidDataException("Workbook has too many sheets.");
            if (sheetCount == 1) firstSheetId = reader.GetAttribute("id", DocumentRelationships);
        });
        if (firstSheetId is null || !workbookRelationships.TryGetValue(firstSheetId, out var sheet) ||
            sheet.Type != DocumentRelationships + "/worksheet") throw new InvalidDataException("First worksheet is missing.");

        var sharedStrings = new List<string>();
        var sharedPart = workbookRelationships.Values.SingleOrDefault(relation => relation.Type == DocumentRelationships + "/sharedStrings").Target;
        var sharedBudget = new TableBudget(cancellationToken);
        if (sharedPart is not null)
        {
            Visit(sharedPart, reader =>
            {
                if (!Is(reader, "si") || reader.Depth != 1) return;
                if (sharedStrings.Count == MaxCells) throw new InvalidDataException("Workbook has too many shared strings.");
                var text = ReadTextRuns(reader);
                sharedBudget.AddText(text);
                sharedStrings.Add(text);
            });
        }

        var rows = new List<object?[]>();
        var budget = new TableBudget(cancellationToken);
        Visit(sheet.Target, reader =>
        {
            if (!Is(reader, "row") || reader.Depth != 2) return;
            var rowNumber = rows.Count + 1;
            if (reader.GetAttribute("r") is string rowReference &&
                (!int.TryParse(rowReference, NumberStyles.None, CultureInfo.InvariantCulture, out rowNumber) || rowNumber <= rows.Count || rowNumber > MaxRows))
                throw new InvalidDataException("Worksheet row reference is out of order or exceeds the row limit.");
            while (rows.Count < rowNumber - 1) Add([]);
            var row = new List<object?>();
            using var cells = reader.ReadSubtree();
            while (cells.Read())
            {
                CheckDepth(cells, 2);
                if (!Is(cells, "c") || cells.Depth != 1) continue;
                var reference = cells.GetAttribute("r");
                var column = reference is null ? row.Count : ReadColumn(reference, rowNumber);
                if (column < row.Count || column >= MaxColumns) throw new InvalidDataException("Worksheet cell reference is out of order or exceeds the column limit.");
                while (row.Count < column) row.Add(null);
                row.Add(ReadCell(cells, sharedStrings));
            }
            Add(row.ToArray());
        });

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
        return WithHeaders(rows);

        void Add(object?[] row)
        {
            budget.AddRow(row);
            rows.Add(row);
        }

        Dictionary<string, (string Type, string Target)> Relationships(string part, string folder = "")
        {
            var relationships = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
            Visit(part, reader =>
            {
                if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1 || reader.LocalName != "Relationship" || reader.NamespaceURI != PackageRelationships) return;
                if (string.Equals(reader.GetAttribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase)) return;
                var id = reader.GetAttribute("Id") ?? throw new InvalidDataException("Relationship ID is missing.");
                var target = reader.GetAttribute("Target") ?? throw new InvalidDataException("Relationship target is missing.");
                var type = reader.GetAttribute("Type") ?? throw new InvalidDataException("Relationship type is missing.");
                if (type != DocumentRelationships + "/officeDocument" && type != DocumentRelationships + "/worksheet" && type != DocumentRelationships + "/sharedStrings") return;
                target = target.StartsWith("/", StringComparison.Ordinal) ? target.Substring(1) : folder + target;
                ValidatePart(target);
                if (!relationships.TryAdd(id, (type, target))) throw new InvalidDataException("Relationship ID is duplicated.");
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
            if (!entries.Remove(part, out var entry)) throw new InvalidDataException("A required workbook part is missing or reused.");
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
                    process(reader);
                }
            }
            catch (XmlException exception)
            {
                throw new InvalidDataException("Workbook XML is invalid or contains a prohibited DTD.", exception);
            }
        }
    }

    private static bool Is(XmlReader reader, string name) => reader.NodeType == XmlNodeType.Element &&
        reader.LocalName == name && reader.NamespaceURI == SpreadsheetNamespace;

    private static void CheckDepth(XmlReader reader, int parentDepth = 0)
    {
        if (reader.Depth + parentDepth > 32) throw new InvalidDataException("Workbook XML exceeds the depth limit.");
    }

    private static void ValidatePart(string name)
    {
        if (name.Contains('\\') || name.Contains(':') || name.Contains('%') || name.Contains('?') || name.Contains('#') ||
            name.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("Workbook contains an invalid ZIP part name or relationship.");
    }

    private static int ReadColumn(string reference, int row)
    {
        var column = 0;
        var index = 0;
        while (index < reference.Length && reference[index] is >= 'A' and <= 'Z')
        {
            column = column * 26 + reference[index++] - 'A' + 1;
            if (column > MaxColumns) throw new InvalidDataException("Worksheet exceeds the column limit.");
        }
        if (column == 0 || !int.TryParse(reference.Substring(index), NumberStyles.None, CultureInfo.InvariantCulture, out var referencedRow) || referencedRow != row)
            throw new InvalidDataException("Worksheet cell reference is invalid.");
        return column - 1;
    }

    private static object? ReadCell(XmlReader cell, List<string> sharedStrings)
    {
        var type = cell.GetAttribute("t");
        var text = default(string);
        using var reader = cell.ReadSubtree();
        while (reader.Read())
        {
            CheckDepth(reader, 3);
            if (reader.Depth != 1) continue;
            if (Is(reader, "is") && type == "inlineStr") text = ReadTextRuns(reader);
            else if (Is(reader, "v")) text = ReadText(reader);
        }
        if (text is null) return null;
        return type switch
        {
            "s" => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index >= 0 && index < sharedStrings.Count
                ? sharedStrings[index] : throw new InvalidDataException("Workbook contains an invalid shared string index."),
            "inlineStr" or "str" or "d" or "e" => text,
            "b" => text switch { "0" => false, "1" => true, _ => throw new InvalidDataException("Workbook contains an invalid boolean cell.") },
            null or "n" => text.Length == 0 ? null : Number(text),
            _ => throw new InvalidDataException("Workbook contains an unsupported cell type.")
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
                if (text.Length + run.Length > MaxCellLength) throw new InvalidDataException("Workbook exceeds the cell length limit.");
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
                throw new InvalidDataException("A cell value contains invalid XML markup.");
            if (reader.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)) continue;
            var remaining = MaxCellLength - text.Length;
            var buffer = new char[256];
            int count;
            while ((count = reader.ReadValueChunk(buffer, 0, Math.Min(buffer.Length, remaining + 1))) != 0)
            {
                remaining -= count;
                if (remaining < 0) throw new InvalidDataException("Workbook exceeds the cell length limit.");
                text.Append(buffer, 0, count);
            }
        }
        return text.ToString();
    }

    private static void ExpansionExceeded() => throw new InvalidDataException("Workbook exceeds the ZIP expansion limit.");

    private sealed class EntryStream(Stream? input, Action<int> countBytes, Stream? output = null, ZipArchiveEntry? entry = null) : Stream
    {
        private int _bytes;
#if !NETFRAMEWORK
        private static readonly uint[] CrcTable = CreateCrcTable();
        private uint _crc = uint.MaxValue;
#endif
        public override bool CanRead => input is not null;
        public override bool CanSeek => false;
        public override bool CanWrite => output is not null;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = input!.Read(buffer, offset, count);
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
            if (!valid) throw new InvalidDataException("Workbook ZIP expansion does not match its declared entry.");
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
            if ((_bytes += count) > MaxEntryBytes) ExpansionExceeded();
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
