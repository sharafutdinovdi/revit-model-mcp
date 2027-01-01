using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.Core.Tests.Tools;

public sealed class PackCatalogTests
{
    private static string Vector(string name) => Path.Combine(AppContext.BaseDirectory, "Tools", "ExchangeVectors", name);
    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static readonly string Digest = new('a', 64);
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

#if STORE_CHANNEL
    [Test]
    public async Task StoreBuildHasNoOnlineCatalog()
    {
        var core = typeof(ToolShare).Assembly;
        foreach (var type in new[] { "PackCatalog", "PackCatalogIndexEntry", "PackCatalogStatus" })
            await Assert.That(core.GetType("RevitModelMcp.Core.Tools." + type)).IsNull();
        var file = File.ReadAllBytes(core.Location);
        foreach (var text in new[] { "revit-model-mcp-packs", "REVIT_MCP_PACK_CATALOG_URL" })
            foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode })
                await Assert.That(file.AsSpan().IndexOf(encoding.GetBytes(text))).IsEqualTo(-1);
    }
#else
    private static JsonObject Entry() => new()
    {
        ["id"] = "studio.schedules",
        ["name"] = "Schedules",
        ["version"] = "1.2.0",
        ["description"] = "Schedule helpers.",
        ["publisher"] = "Studio",
        ["minProductVersion"] = "2.2.0",
        ["revitYears"] = new JsonArray(2024, 2025, 2026),
        ["capabilities"] = new JsonArray("read", "action"),
        ["toolCount"] = 3,
        ["fingerprint"] = Digest,
        ["downloadUrl"] = "https://example.com/studio.schedules.mcptools.json",
        ["sha256"] = Digest,
        ["sizeBytes"] = 1234
    };

    private static byte[] Index(params JsonObject[] entries) => Encoding.UTF8.GetBytes(new JsonObject
    {
        ["format"] = "revit-model-mcp/pack-catalog",
        ["formatVersion"] = 1,
        ["packs"] = new JsonArray(entries.Select(entry => (JsonNode)entry).ToArray())
    }.ToJsonString());

    private static PackCatalogIndexEntry Listed(byte[] file, long? size = null) => PackCatalog.Parse(Index(With(entry =>
    {
        entry["sha256"] = Hex(file);
        entry["sizeBytes"] = size ?? file.Length;
    }))).Single();

    private static JsonObject With(Action<JsonObject> change)
    {
        var entry = Entry();
        change(entry);
        return entry;
    }

    [Test]
    public async Task ValidIndexParsesEveryField()
    {
        var entry = PackCatalog.Parse(Index(Entry())).Single();
        await Assert.That(entry.Id).IsEqualTo("studio.schedules");
        await Assert.That(entry.Version).IsEqualTo("1.2.0");
        await Assert.That(entry.RevitYears.SequenceEqual([2024, 2025, 2026])).IsTrue();
        await Assert.That(entry.Capabilities.SequenceEqual(["read", "action"])).IsTrue();
        await Assert.That(entry.ToolCount).IsEqualTo(3);
        await Assert.That(entry.SizeBytes).IsEqualTo(1234);
        await Assert.That(PackCatalog.Parse(Index()).Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("http://example.com/p.mcptools.json")]
    [Arguments("https://user:secret@example.com/p.mcptools.json")]
    [Arguments("https://example.com/p.mcptools.json#frag")]
    [Arguments("/relative/p.mcptools.json")]
    [Arguments("file:///c:/p.mcptools.json")]
    public void UnsafeDownloadUrlIsRejected(string url) =>
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Index(With(entry => entry["downloadUrl"] = url))));

    [Test]
    [Arguments("sha256", "ABCDEF")]
    [Arguments("sha256", "")]
    [Arguments("fingerprint", "G000000000000000000000000000000000000000000000000000000000000000")]
    public void BadHashFormatIsRejected(string field, string value) =>
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Index(With(entry => entry[field] = value))));

    [Test]
    public void InvalidCapabilitiesAreRejected()
    {
        foreach (var capabilities in new[] { new JsonArray("write"), new JsonArray("read", "read"), new JsonArray(), new JsonArray("read", "action", "file-io", "csharp-code", "read") })
            Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Index(With(entry => entry["capabilities"] = capabilities))));
    }

    [Test]
    public async Task OfficialOriginIsDecidedBySourceRepositoryOrDownloadUrlNotPublisherName()
    {
        var community = PackCatalog.Parse(Index(With(entry => entry["publisher"] = "Model MCP"))).Single();
        await Assert.That(PackCatalog.IsOfficial(community)).IsFalse();
        var bySource = PackCatalog.Parse(Index(With(entry => entry["source"] = new JsonObject
        {
            ["repository"] = PackCatalog.OfficialRepository + "/",
            ["path"] = "packs/studio.schedules/studio.schedules.mcptools.json"
        }))).Single();
        await Assert.That(PackCatalog.IsOfficial(bySource)).IsTrue();
        var byUrl = PackCatalog.Parse(Index(With(entry => entry["downloadUrl"] =
            "https://raw.githubusercontent.com/sharafutdinovdi/revit-model-mcp-packs/main/packs/a.mcptools.json"))).Single();
        await Assert.That(PackCatalog.IsOfficial(byUrl)).IsTrue();
    }

    [Test]
    public async Task TestedRevitYearsAreOptionalAndMustBeASubsetOfRevitYears()
    {
        var plain = PackCatalog.Parse(Index(Entry())).Single();
        await Assert.That(plain.TestedRevitYears).IsNull();
        await Assert.That(PackCatalog.CompatibilitySummary(plain)).IsEqualTo("v1.2.0 · 3 tools · Revit 2024-2026");
        var tested = PackCatalog.Parse(Index(With(entry => entry["testedRevitYears"] = new JsonArray(2026)))).Single();
        await Assert.That(PackCatalog.CompatibilitySummary(tested)).IsEqualTo("v1.2.0 · 3 tools · Revit 2024-2026 · Tested: 2026");
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Index(With(entry => entry["testedRevitYears"] = new JsonArray(2030)))));
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Index(With(entry => entry["testedRevitYears"] = new JsonArray()))));
    }

    [Test]
    public async Task CapabilitiesAreSummarisedInPlainLanguage()
    {
        await Assert.That(PackCatalog.Effects(["read"])).IsEquivalentTo(["Read-only"]);
        await Assert.That(PackCatalog.Effects(["read", "csharp-code"])).IsEmpty();
        await Assert.That(PackCatalog.Effects(["csharp-code"])).IsEmpty();
        await Assert.That(PackCatalog.Effects(["file-io"])).IsEquivalentTo(["Reads or writes files"]);
        await Assert.That(PackCatalog.Effects(["read", "action"])).IsEquivalentTo(["Edits model"]);
        await Assert.That(PackCatalog.Effects(["read", "action", "file-io"])).IsEquivalentTo(["Edits model", "Reads or writes files"]);
        await Assert.That(PackCatalog.Effects(["read", "file-io"])).IsEquivalentTo(["Reads or writes files"]);
    }

    [Test]
    public async Task LiveShapeWithCatalogMetadataAndSourceParses()
    {
        var root = JsonNode.Parse(Index(With(entry => entry["source"] = new JsonObject
        {
            ["repository"] = "https://github.com/example/packs",
            ["path"] = "packs/studio.schedules/studio.schedules.mcptools.json"
        })))!.AsObject();
        root["catalogId"] = "official";
        root["name"] = "Official catalog";
        root["updatedAt"] = "2026-12-01T00:00:00Z";
        var entry = PackCatalog.Parse(Encoding.UTF8.GetBytes(root.ToJsonString())).Single();
        await Assert.That(entry.Source!.Repository).IsEqualTo("https://github.com/example/packs");
        await Assert.That(entry.Source.Commit).IsNull();
        root["catalogId"] = 1;
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Encoding.UTF8.GetBytes(root.ToJsonString())));
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Index(With(e => e["source"] = new JsonObject { ["repository"] = "x" }))));
    }

    [Test]
    public async Task StructuralViolationsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Index(With(entry => entry["extra"] = 1))));
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Index(With(entry => entry.Remove("publisher")))));
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Index(With(entry => entry["id"] = "Bad_Id"))));
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Index(With(entry => entry["version"] = "1.2"))));
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Index(With(entry => entry["sizeBytes"] = 0))));
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Index(With(entry => entry["sizeBytes"] = 16 * 1024 * 1024 + 1))));
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Index(Entry(), Entry())));
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Encoding.UTF8.GetBytes("{\"format\":\"other\",\"formatVersion\":1,\"packs\":[]}")));
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Encoding.UTF8.GetBytes("not json")));
        Assert.Throws<ArgumentException>(() => PackCatalog.Parse(new byte[2 * 1024 * 1024 + 1]));
        var many = Enumerable.Range(0, 501).Select(index => With(entry => entry["id"] = $"studio.pack-{index}")).ToArray();
        var refusal = Assert.Throws<ArgumentException>(() => PackCatalog.Parse(Index(many)));
        await Assert.That(refusal.Message).Contains("500");
    }

    [Test]
    public async Task VerifyDownloadChecksSizeAndHash()
    {
        var file = Encoding.UTF8.GetBytes("{\"pack\":true}");
        var entry = Listed(file);
        await Assert.That(PackCatalog.VerifyDownload(entry, file)).IsSameReferenceAs(file);
        var tampered = (byte[])file.Clone();
        tampered[2] ^= 1;
        Assert.Throws<ArgumentException>(() => PackCatalog.VerifyDownload(entry, tampered));
        Assert.Throws<ArgumentException>(() => PackCatalog.VerifyDownload(entry, [.. file, 0]));
        var huge = new byte[16 * 1024 * 1024 + 1];
        Assert.Throws<ArgumentException>(() => PackCatalog.VerifyDownload(Listed(file) with { SizeBytes = huge.Length, Sha256 = Hex(huge) }, huge));
    }

    [Test]
    public async Task StatusComparesAgainstInstalledVersion()
    {
        var entry = PackCatalog.Parse(Index(Entry())).Single();
        await Assert.That(PackCatalog.Status(entry, null)).IsEqualTo(PackCatalogStatus.Available);
        await Assert.That(PackCatalog.Status(entry, "1.1.9")).IsEqualTo(PackCatalogStatus.UpdateAvailable);
        await Assert.That(PackCatalog.Status(entry, "1.2.0")).IsEqualTo(PackCatalogStatus.Installed);
        await Assert.That(PackCatalog.Status(entry, "1.3.0")).IsEqualTo(PackCatalogStatus.Installed);
        await Assert.That(PackCatalog.Status(entry with { Version = "1.2.0-beta.1" }, "1.2.0")).IsEqualTo(PackCatalogStatus.Installed);
    }

    [Test]
    public async Task CatalogUrlOverrideRequiresHttps()
    {
        var previous = Environment.GetEnvironmentVariable(PackCatalog.UrlEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(PackCatalog.UrlEnvironmentVariable, null);
            await Assert.That(PackCatalog.ResolveUrl()).IsEqualTo(PackCatalog.DefaultUrl);
            Environment.SetEnvironmentVariable(PackCatalog.UrlEnvironmentVariable, "https://example.com/index.json");
            await Assert.That(PackCatalog.ResolveUrl()).IsEqualTo("https://example.com/index.json");
            foreach (var bad in new[] { "http://example.com/index.json", "https://u:p@example.com/index.json", "https://example.com/index.json#x" })
            {
                Environment.SetEnvironmentVariable(PackCatalog.UrlEnvironmentVariable, bad);
                Assert.Throws<ArgumentException>(() => PackCatalog.ResolveUrl());
            }
        }
        finally { Environment.SetEnvironmentVariable(PackCatalog.UrlEnvironmentVariable, previous); }
    }

    [Test]
    public async Task VerifyPackRequiresTheAdvertisedIdentity()
    {
        var file = File.ReadAllBytes(Vector("valid-v2.mcptools.json"));
        var exchange = ToolShare.ParsePack(file);
        var entry = Listed(file) with { Id = exchange.Pack.Id, Version = exchange.Pack.Version, Fingerprint = exchange.Fingerprint };
        await Assert.That(PackCatalog.VerifyPack(entry, file).Fingerprint).IsEqualTo(exchange.Fingerprint);
        Assert.Throws<ArgumentException>(() => PackCatalog.VerifyPack(entry with { Fingerprint = Digest }, file));
        Assert.Throws<ArgumentException>(() => PackCatalog.VerifyPack(entry with { Version = "9.9.9" }, file));
    }
#endif

    [Test]
    public async Task CapabilitiesAndSourceRoundTripAndChangeTheFingerprint()
    {
        var original = ToolShare.ParsePack(File.ReadAllBytes(Vector("valid-v2.mcptools.json")));
        var shares = original.Tools.Select(member => ToolShare.FromMember(member)).ToArray();
        await Assert.That(original.Pack.Capabilities).IsNull();
        await Assert.That(ToolShare.CreatePack(original.Pack, shares).Fingerprint).IsEqualTo(original.Fingerprint);

        var source = new PackManifestSource { Repository = "https://github.com/studio/packs", Path = "packs/schedules", Commit = Commit };
        var extended = ToolShare.CreatePack(original.Pack with { Capabilities = ["read", "action"], Source = source }, shares);
        await Assert.That(extended.Fingerprint).IsNotEqualTo(original.Fingerprint);
        var parsed = ToolShare.ParsePack(Encoding.UTF8.GetBytes(ToolShare.ToPackText(extended)));
        await Assert.That(parsed.Fingerprint).IsEqualTo(extended.Fingerprint);
        await Assert.That(parsed.Pack.Capabilities!.SequenceEqual(["read", "action"])).IsTrue();
        await Assert.That(parsed.Pack.Source).IsEqualTo(source);

        var capabilitiesOnly = ToolShare.CreatePack(original.Pack with { Capabilities = ["read"] }, shares);
        await Assert.That(capabilitiesOnly.Fingerprint).IsNotEqualTo(extended.Fingerprint);
    }

    [Test]
    [Arguments("capabilities-empty")]
    [Arguments("capabilities-unknown")]
    [Arguments("capabilities-duplicate")]
    [Arguments("source-http")]
    [Arguments("source-traversal")]
    [Arguments("source-absolute-path")]
    [Arguments("source-short-commit")]
    [Arguments("source-upper-commit")]
    public void InvalidCapabilitiesOrSourceAreRefused(string kind)
    {
        var original = ToolShare.ParsePack(File.ReadAllBytes(Vector("valid-v2.mcptools.json")));
        var source = new PackManifestSource { Repository = "https://github.com/studio/packs", Path = "packs/schedules", Commit = Commit };
        var manifest = kind switch
        {
            "capabilities-empty" => original.Pack with { Capabilities = [] },
            "capabilities-unknown" => original.Pack with { Capabilities = ["write"] },
            "capabilities-duplicate" => original.Pack with { Capabilities = ["read", "read"] },
            "source-http" => original.Pack with { Source = source with { Repository = "http://github.com/studio/packs" } },
            "source-traversal" => original.Pack with { Source = source with { Path = "packs/../secret" } },
            "source-absolute-path" => original.Pack with { Source = source with { Path = "/packs" } },
            "source-short-commit" => original.Pack with { Source = source with { Commit = "abc123" } },
            _ => original.Pack with { Source = source with { Commit = Commit.ToUpperInvariant() } }
        };
        Assert.Throws<ArgumentException>(() => ToolShare.CreatePack(manifest, original.Tools.Select(member => ToolShare.FromMember(member)).ToArray()));
    }
}
