using System.Text.Json;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.Core.Tests.Tools;

public sealed class PackExchangeTests
{
    private static string Vector(string name) => Path.Combine(AppContext.BaseDirectory, "Tools", "ExchangeVectors", name);

    [Test]
    public async Task LegacyVectorImportsAsLooseTools()
    {
        var entries = ToolShare.ParseFile(File.ReadAllBytes(Vector("valid-v1.mcptools.json")), out var manifest);
        var entry = entries.Single();

        await Assert.That(manifest is null && entry.Refusal is null && entry.Share?.Pack is null).IsTrue();
        await Assert.That(entry.Share!.Name).IsEqualTo("read_schedule");
    }

    [Test]
    public async Task V2VectorMatchesFrozenWireModelsAndCanonicalInputs()
    {
        var exchange = ToolJson.Deserialize<PackExchange>(File.ReadAllText(Vector("valid-v2.mcptools.json")));
        exchange.Pack.ValidateV2();
        var update = exchange.Tools[0];
        ToolFormBlock.ValidateV2(update.Form, update.Mode, ["limit"]);

        await Assert.That(exchange.Format).IsEqualTo(PackExchange.FormatName);
        await Assert.That(exchange.FormatVersion).IsEqualTo(PackExchange.Version);
        await Assert.That(exchange.Pack.Name).IsEqualTo("Cafe\u0301 🧰");
        await Assert.That(update.Form![3].Default).IsEqualTo(9007199254740993L);
        await Assert.That(exchange.Tools[1].Name).IsEqualTo("read_schedule");
        await Assert.That(ToolShare.StoredPng(exchange.Pack.Icon16!, 16).Length > 0).IsTrue();
        await Assert.That(ToolShare.StoredPng(exchange.Pack.Icon32!, 32).Length > 0).IsTrue();

        using var canonical = JsonDocument.Parse(File.ReadAllBytes(Vector("valid-v2.canonical.json")));
        var canonicalPack = canonical.RootElement.GetProperty("pack").GetString()!;
        await Assert.That(CodeSource.CodeHash(canonicalPack)).IsEqualTo(exchange.Fingerprint);
        var canonicalMembers = canonical.RootElement.GetProperty("members");
        await Assert.That(canonicalMembers.GetArrayLength()).IsEqualTo(exchange.Tools.Length);
        for (var index = 0; index < exchange.Tools.Length; index++)
            await Assert.That(CodeSource.CodeHash(canonicalMembers[index].GetString()!)).IsEqualTo(exchange.Tools[index].Fingerprint);
    }

    [Test]
    public async Task ForgedMemberRetainsOldFingerprintsAfterItsSourceChanges()
    {
        var valid = ToolJson.Deserialize<PackExchange>(File.ReadAllText(Vector("valid-v2.mcptools.json")));
        var forged = ToolJson.Deserialize<PackExchange>(File.ReadAllText(Vector("forged.mcptools.json")));
        var original = valid.Tools[0];
        var changed = forged.Tools[0];
        using var canonical = JsonDocument.Parse(File.ReadAllBytes(Vector("valid-v2.canonical.json")));
        var canonicalMember = canonical.RootElement.GetProperty("members")[0].GetString()!;
        var originalCode = CodeResultLimiter.ToJson(ToolDefinition.Normalize(original.Code));
        var changedCode = CodeResultLimiter.ToJson(ToolDefinition.Normalize(changed.Code));
        var forgedCanonicalMember = canonicalMember.Replace(originalCode, changedCode, StringComparison.Ordinal);

        await Assert.That(forged.Fingerprint).IsEqualTo(valid.Fingerprint);
        await Assert.That(changed.Fingerprint).IsEqualTo(original.Fingerprint);
        await Assert.That(canonicalMember).Contains(originalCode);
        await Assert.That(CodeSource.CodeHash(forgedCanonicalMember)).IsNotEqualTo(changed.Fingerprint);
    }

    [Test]
    public async Task OversizedVectorExceedsTheCollectionLimitByOneByte()
    {
        using var descriptor = JsonDocument.Parse(File.ReadAllBytes(Vector("oversized.json")));
        var baseFile = File.ReadAllBytes(Vector(descriptor.RootElement.GetProperty("base").GetString()!));
        var spaces = descriptor.RootElement.GetProperty("trailingSpaces").GetInt32();
        var bytes = new byte[checked(baseFile.Length + spaces)];
        baseFile.CopyTo(bytes, 0);
        bytes.AsSpan(baseFile.Length).Fill((byte)' ');

        await Assert.That(bytes.Length).IsEqualTo(descriptor.RootElement.GetProperty("bytes").GetInt32());
        await Assert.That(bytes.Length).IsEqualTo(ToolShare.MaxPackBytes + 1);
        var error = Assert.Throws<ArgumentException>(() => ToolShare.ParseFile(bytes));
        await Assert.That(error.Message).Contains("exceeds 16 MB");
    }

    [Test]
    public async Task BridgeSerializesFalseSeparatelyFromAbsentFields()
    {
        var request = new PackReviewRequest("install", new PackSource(Sha256: new string('a', 64)), AllowDowngrade: false);
        var wire = ToolJson.Serialize(request);
        using var json = JsonDocument.Parse(wire);
        var root = json.RootElement;

        await Assert.That(root.GetProperty("allowDowngrade").GetBoolean()).IsFalse();
        await Assert.That(root.TryGetProperty("replaceModified", out _)).IsFalse();
        await Assert.That(root.GetProperty("source").GetProperty("sha256").GetString()).IsEqualTo(request.Source!.Sha256);
        await Assert.That(ToolJson.Deserialize<PackReviewRequest>(wire)).IsEqualTo(request);
    }
}
