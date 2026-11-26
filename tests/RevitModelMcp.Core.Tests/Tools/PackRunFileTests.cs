using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using RevitModelMcp.Core.Spreadsheets;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.Core.Tests.Tools;

public sealed class PackRunFileTests
{
    private static readonly ToolFormBlock Input = new()
    {
        Name = "workbook",
        Kind = "file",
        Direction = "in",
        Label = "Door schedule",
        Required = true,
        Extensions = [".csv", ".xlsx"]
    };

    private static readonly ToolFormBlock Table = new()
    {
        File = "workbook",
        Name = "doors",
        Kind = "table",
        Label = "Doors",
        Sheet = "Doors",
        UniqueKey = "Element ID",
        Columns = [new("Element ID", "integer", true), new("Mark", "text", true), new("Width", "number", false), new("Open", "boolean", false)]
    };

    private static readonly ToolFormBlock Output = new()
    {
        Name = "report",
        Kind = "file",
        Direction = "out",
        Label = "Report",
        Extensions = [".csv", ".xlsx"]
    };

    [Test]
    public async Task TypedRowsPreserveTextAndLongIds()
    {
        using var input = Stage("Mark;Element ID;Width;Open\r\n001;98765432109876543;2,75;true\r\n", utf16: true);
        var result = Validate(input);
        await Assert.That(result.Hashes[Input.Name]).IsEqualTo(input.Sha256);
        await Assert.That(result.ReadTable("doors").Rows[0]).IsEquivalentTo(new object?[] { 98765432109876543L, "001", 2.75, true });
        await Assert.That(result.ReadTable("workbook")).IsSameReferenceAs(result.ReadTable("doors"));
    }

    [Test]
    [Arguments("Element ID\n22\n", "Mark column")]
    [Arguments("Element ID,Mark\nsecret,Mark 22\n", "column Element ID, needs a whole number")]
    [Arguments("Element ID,Mark\n22,First\n22,Second\n", "repeats a value in Element ID")]
    public async Task SelectionRejectsBadHeaderTypeOrKeyWithoutEchoingCells(string text, string reason)
    {
        using var input = Stage(text);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(Validate(input)));
        await Assert.That(error!.Message).Contains(reason);
        await Assert.That(error.Message).DoesNotContain("secret");
    }

    [Test]
    public async Task WorkshopSheetAndLiteralTextRoundTrip()
    {
        var destination = NewRoot();
        try
        {
            var publisher = new PackRunArtifacts(destination);
            publisher.Declare([Output], "report", "Literal marks", ".xlsx", ["Element ID", "Mark"], [["22", "=1+2"]], default, sheet: "Doors");
            var publication = publisher.Publish([Output], default);
            var saved = publication.Files.Single();
            await Assert.That(publication.Omitted).IsEqualTo(0);
            await Assert.That(publication.Error).IsNull();
            using var bytes = File.OpenRead(saved.Path);
            using var staged = PackRunInputs.Stage(bytes, ".xlsx", saved.Sha256, default);
            await Assert.That(Validate(staged).ReadTable("doors").Rows[0][1]).IsEqualTo("=1+2");
            var invalidSheet = Table with { Sheet = "Wrong sheet" };
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(Validate(staged, invalidSheet)));
            await Assert.That(error!.Message).Contains("no Wrong sheet sheet");
        }
        finally { Directory.Delete(destination, recursive: true); }
    }

    [Test]
    public async Task XlsxMarkTextUsesInvariantPlainNumbersAndUppercaseBoolean()
    {
        var destination = NewRoot();
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var publisher = new PackRunArtifacts(destination);
            publisher.Declare([Output], "report", "Edited marks", ".xlsx", ["Element ID", "Mark"],
                [["22", 102L], ["23", 103d], ["24", 0.00275d], ["25", true], ["26", false]], default, sheet: "Doors");
            var saved = publisher.Publish([Output], default).Files.Single();
            using var bytes = File.OpenRead(saved.Path);
            using var staged = PackRunInputs.Stage(bytes, ".xlsx", saved.Sha256, default);
            var rows = Validate(staged).ReadTable("doors").Rows;

            await Assert.That(rows[0][0]).IsEqualTo(22L);
            await Assert.That(rows.Select(row => row[1]).ToArray()).IsEquivalentTo(
                new object?[] { "102", "103", "0.00275", "TRUE", "FALSE" });
            await Assert.That(rows[0][1]).IsEqualTo("102");
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            Directory.Delete(destination, recursive: true);
        }
    }

    [Test]
    public async Task PreviewDigestRejectsSubstitutedBytes()
    {
        using var first = Stage("Element ID,Mark\n22,First\n");
        using var replacement = Stage("Element ID,Mark\n22,Second\n");
        await Assert.That(PackRunInputs.Match(Validate(first).Hashes, Validate(replacement).Hashes)).IsFalse();
        using var substituted = new MemoryStream(Encoding.UTF8.GetBytes("Element ID,Mark\n22,Second\n"));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(PackRunInputs.Stage(substituted, ".csv", first.Sha256, default)));
        await Assert.That(error!.Message).Contains("approved SHA-256");
    }

    [Test]
    public async Task SelectionChecksSizeBeforeCopying()
    {
        var destination = NewRoot();
        try
        {
            var path = Path.Combine(destination, "large.xlsx");
            using (var file = File.Create(path)) file.SetLength(Spreadsheet.MaxFileBytes + 10_000_000L);
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => Task.FromResult(PackRunInputs.Stage(path, [".xlsx"], default)));
            await Assert.That(error!.Message).Contains("60 MB");
            await Assert.That(error.Message).Contains("50 MB");
        }
        finally { Directory.Delete(destination, recursive: true); }
    }

    [Test]
    [Arguments("../escape")]
    [Arguments("CON")]
    [Arguments("workbook.")]
    [Arguments("other:stream")]
    public async Task ScriptCannotSelectAnUnsafeOutputName(string name)
    {
        var publisher = new PackRunArtifacts();
        await Assert.ThrowsAsync<ArgumentException>(() =>
        {
            publisher.Declare([Output], "report", name, ".csv", ["Mark"], [["x"]], default);
            return Task.CompletedTask;
        });
    }

    [Test]
    public async Task RepeatedPublicationNeverOverwritesAndReportsMissingOutputs()
    {
        var destination = NewRoot();
        try
        {
            var publisher = new PackRunArtifacts(destination);
            publisher.Declare([Output], "report", "Marks", ".csv", ["Mark"], [["=1+2"]], default);
            var first = publisher.Publish([Output], default).Files.Single();
            var second = publisher.Publish([Output], default).Files.Single();
            await Assert.That(first.Path == second.Path).IsFalse();
            await Assert.That(first.Sha256).IsEqualTo(second.Sha256);
            await Assert.That(first.Bytes).IsEqualTo(new FileInfo(first.Path).Length);
            await Assert.That(first.Sha256).IsEqualTo(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(first.Path))).ToLowerInvariant());
            await Assert.That(File.ReadAllText(first.Path)).Contains("'=1+2");
            var missing = publisher.Publish([Output with { Name = "missing" }], default);
            await Assert.That(missing.Omitted).IsEqualTo(1);
            await Assert.That(missing.Files.Length).IsEqualTo(0);
            await Assert.That(missing.Error!).Contains("did not supply");
        }
        finally { Directory.Delete(destination, recursive: true); }
    }

    private static PackRunInputs Validate(PackStagedInput input, ToolFormBlock? declaration = null) =>
        PackRunInputs.Validate([Input, declaration ?? Table], new Dictionary<string, PackStagedInput> { [Input.Name] = input }, default);

    private static PackStagedInput Stage(string text, bool utf16 = false)
    {
        var bytes = utf16 ? Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(text)).ToArray() : Encoding.UTF8.GetBytes(text);
        using var stream = new MemoryStream(bytes);
        return PackRunInputs.Stage(stream, ".csv", Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), default);
    }

    private static string NewRoot() => Directory.CreateDirectory(Path.Combine(PackRunDirectory.Root, "test-" + Guid.NewGuid().ToString("N"))).FullName;
}
