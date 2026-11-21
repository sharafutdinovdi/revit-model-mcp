using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Spreadsheets;

namespace RevitModelMcp.Core.Tests.Spreadsheets;

public sealed class SpreadsheetTests
{
    private const string SheetNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string OfficeRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";

    [Test]
    public async Task XlsxUsesWorkbookOrderAndReadsLiteralAndCachedCells()
    {
        using var stream = Workbook($"""
            <worksheet xmlns="{SheetNamespace}"><sheetData>
              <row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="inlineStr"><is><t>Mark</t></is></c><c r="C1" t="inlineStr"><is><t>Active</t></is></c><c r="D1" t="inlineStr"><is><t>Height</t></is></c></row>
              <row r="2"><c r="A2"><v>98765432109876543</v></c><c r="B2" t="inlineStr"><is><r><t>D-</t></r><r><t>01</t></r></is></c><c r="C2" t="b"><v>1</v></c><c r="D2"><f>1+2</f><v>3.25</v></c></row>
              <row r="4"><c r="A4"><v>42</v></c><c r="D4"><f>10+20</f></c></row>
            </sheetData></worksheet>
            """);
        var table = Spreadsheet.Read(stream, ".xlsx");
        await Assert.That(table.Columns).IsEquivalentTo(new[] { "ID", "Mark", "Active", "Height" });
        await Assert.That(table.Rows.Count).IsEqualTo(3);
        await Assert.That(table.Rows[0]).IsEquivalentTo(new object?[] { 98765432109876543L, "D-01", true, 3.25 });
        await Assert.That(table.Rows[1].Length).IsEqualTo(0);
        await Assert.That(table.Rows[2][3]).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CsvReadsQuotedLinesAndTypedValues(bool bom)
    {
        using var stream = Csv("ID,Mark,Active,Length\r\n100,\"Д-1, \"\"entry\"\"\r\n2\",true,2.5\r\n200,001,false,\r\n", bom);
        var table = Spreadsheet.Read(stream, ".csv");
        await Assert.That(table.Columns.Length).IsEqualTo(4);
        await Assert.That(table.Rows.Count).IsEqualTo(2);
        await Assert.That(table.Rows[0]).IsEquivalentTo(new object?[] { 100L, "Д-1, \"entry\"\r\n2", true, 2.5 });
        await Assert.That(table.Rows[1][1]).IsEqualTo("001");
        await Assert.That(table.Rows[1][3]).IsNull();
    }

    [Test]
    public async Task XlsxRejectsDtdBeforeResolvingAnyEntity()
    {
        using var stream = Workbook($"""
            <!DOCTYPE worksheet [<!ENTITY local SYSTEM "file:///made-up-location.txt">]>
            <worksheet xmlns="{SheetNamespace}"><sheetData>&local;</sheetData></worksheet>
            """);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(Spreadsheet.Read(stream, ".xlsx")));
        await Assert.That(error!.Message).Contains("DTD");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task XlsxRejectsOversizedExpansionEvenIfEntryMetadataLies(bool falsifyLength)
    {
        using var workbook = Workbook($"""
            <worksheet xmlns="{SheetNamespace}"><sheetData><row><c t="s"><v>0</v></c></row></sheetData></worksheet>
            """, archive =>
        {
            using var entry = archive.CreateEntry("xl/padding.bin", CompressionLevel.Fastest).Open();
            var block = new byte[1024 * 1024];
            for (var index = 0; index < 33; index++) entry.Write(block);
        });
        var bytes = workbook.ToArray();
        if (falsifyLength)
        {
            var needle = "xl/padding.bin"u8;
            for (var index = 46; index < bytes.Length - needle.Length; index++)
            {
                if (!bytes.AsSpan(index, needle.Length).SequenceEqual(needle) ||
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index - 46)) != 0x02014b50) continue;
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index - 46 + 24), 1);
                break;
            }
        }
        await Assert.That(bytes.Length).IsLessThan(300_000);
        using var input = new MemoryStream(bytes);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(Spreadsheet.Read(input, ".xlsx")));
        await Assert.That(error!.Message).Contains("ZIP expansion");
    }

    [Test]
    public async Task CsvRejectsCellColumnAndRowLimits()
    {
        using var longCell = Csv("Mark\n" + new string('x', Spreadsheet.MaxCellLength + 1));
        using var manyColumns = Csv(new string(',', Spreadsheet.MaxColumns) + "\n");
        using var manyRows = Csv("Mark\n" + string.Concat(Enumerable.Repeat("x\n", Spreadsheet.MaxRows)));
        await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(Spreadsheet.Read(longCell, ".csv")));
        await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(Spreadsheet.Read(manyColumns, ".csv")));
        await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(Spreadsheet.Read(manyRows, ".csv")));
    }

    [Test]
    public async Task XlsxRejectsSparseReferencesOutOfBounds()
    {
        using var wrongRow = Workbook($"""
            <worksheet xmlns="{SheetNamespace}"><sheetData><row r="200001"><c r="A200001" t="s"><v>0</v></c></row></sheetData></worksheet>
            """);
        using var wrongColumn = Workbook($"""
            <worksheet xmlns="{SheetNamespace}"><sheetData><row r="1"><c r="XFD1" t="s"><v>0</v></c></row></sheetData></worksheet>
            """);
        await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(Spreadsheet.Read(wrongRow, ".xlsx")));
        await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(Spreadsheet.Read(wrongColumn, ".xlsx")));
    }

    [Test]
    [Arguments(".csv")]
    [Arguments(".xlsx")]
    public async Task WriterProducesLiteralTextAndNeverOverwrites(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"spreadsheet-{Guid.NewGuid():N}{extension}");
        try
        {
            string[] text = ["=1+2", "+1", "-1", "@SUM(A1)", "\t=1", "\r=1", "001", "true", " text "];
            var table = new SpreadsheetTable(["Mark"], text.Select(value => new object?[] { value }).ToArray());
            Spreadsheet.WriteNew(path, table);
            var saved = File.ReadAllBytes(path);
            await Assert.ThrowsAsync<IOException>(() => { Spreadsheet.WriteNew(path, table); return Task.CompletedTask; });
            await Assert.That(File.ReadAllBytes(path)).IsEquivalentTo(saved);
            using var input = new MemoryStream(saved);
            var parsed = Spreadsheet.Read(input, extension);
            for (var index = 0; index < text.Length; index++)
                await Assert.That(parsed.Rows[index][0]).IsEqualTo(extension == ".csv" && index < 6 ? "'" + text[index] : text[index]);
            if (extension == ".xlsx")
            {
                input.Position = 0;
                using var archive = new ZipArchive(input);
                using var xml = new StreamReader(archive.GetEntry("xl/worksheets/sheet1.xml")!.Open());
                var sheet = xml.ReadToEnd();
                await Assert.That(sheet.Contains("<f", StringComparison.Ordinal)).IsFalse();
                await Assert.That(sheet).Contains("inlineStr");
            }
        }
        finally { File.Delete(path); }
    }

    [Test]
    public async Task RunTableJsonMatchesBothInlineAndSpillReaders()
    {
        var values = new object?[] { 98765432109876543L, true, 1.5, null, "Д-1" };
        var json = SpreadsheetJson.Write(new SpreadsheetTable(["ID", "Active", "Width", "Height", "Mark"], [values]));
        var inline = SpreadsheetJson.Read(json);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var spill = SpreadsheetJson.Read(stream);
        await Assert.That(inline.Rows[0]).IsEquivalentTo(spill.Rows[0]);
        await Assert.That(inline.Rows[0][0]).IsEqualTo(values[0]);
        await Assert.That(inline.Rows[0][1]).IsEqualTo(values[1]);
        await Assert.That(inline.Rows[0][3]).IsNull();
        await Assert.That(inline.Rows[0][4]).IsEqualTo(values[4]);
    }

    [Test]
    public async Task DoorSchedulesPassesExistingPackImport()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        const string relativePath = "packs-gallery/door-schedules/door-schedules.mcptools.json";
        while (!File.Exists(Path.Combine(directory.FullName, relativePath)))
            directory = directory.Parent ?? throw new FileNotFoundException("The door schedules pack fixture is missing.");
        var bytes = File.ReadAllBytes(Path.Combine(directory.FullName, relativePath));
        var entries = ToolShare.ParseFile(bytes, out var pack);
        await Assert.That(pack?.Name).IsEqualTo("Door schedules");
        await Assert.That(pack?.Publisher).IsEqualTo("Model MCP examples");
        await Assert.That(entries.Select(entry => entry.Name)).IsEquivalentTo(new[] { "export_door_schedule", "update_door_marks" });
        foreach (var entry in entries)
        {
            await Assert.That(entry.Refusal).IsNull();
            var share = entry.Share!;
            share.ToDefinition(entry.Name, "", "", "").Validate();
            await Assert.That(share.Form!.Any(block => block.Kind == "preview")).IsTrue();
            await Assert.That(share.Icon32.Length).IsGreaterThan(0);
        }
    }

    private static MemoryStream Csv(string contents, bool bom = false) =>
        new(bom ? [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(contents)] : Encoding.UTF8.GetBytes(contents));

    private static MemoryStream Workbook(string worksheet, Action<ZipArchive>? add = null)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            Part("_rels/.rels", $"""
                <Relationships xmlns="{PackageRelationships}"><Relationship Id="rId1" Target="xl/workbook.xml" Type="{OfficeRelationships}/officeDocument" /></Relationships>
                """);
            Part("xl/workbook.xml", $"""
                <workbook xmlns="{SheetNamespace}" xmlns:r="{OfficeRelationships}"><sheets><sheet r:id="rId2"/><sheet r:id="rId1"/></sheets></workbook>
                """);
            Part("xl/_rels/workbook.xml.rels", $"""
                <Relationships xmlns="{PackageRelationships}">
                  <Relationship Id="rId1" Target="worksheets/sheet1.xml" Type="{OfficeRelationships}/worksheet"/>
                  <Relationship Id="rId2" Target="/xl/worksheets/sheet2.xml" Type="{OfficeRelationships}/worksheet"/>
                  <Relationship Id="rId3" Target="sharedStrings.xml" Type="{OfficeRelationships}/sharedStrings"/>
                </Relationships>
                """);
            Part("xl/worksheets/sheet1.xml", $"<worksheet xmlns=\"{SheetNamespace}\"/>");
            Part("xl/worksheets/sheet2.xml", worksheet);
            Part("xl/sharedStrings.xml", $"<sst xmlns=\"{SheetNamespace}\"><si><r><t>I</t></r><r><t>D</t></r></si></sst>");
            add?.Invoke(archive);

            void Part(string path, string text)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(text);
            }
        }
        stream.Position = 0;
        return stream;
    }
}
