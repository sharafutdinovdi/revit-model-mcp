using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Tools;

internal enum PackCatalogStatus { Available, Installed, UpdateAvailable }

internal sealed record PackCatalogIndexEntry(
    string Id, string Name, string Version, string Description, string Publisher, string MinProductVersion,
    int[] RevitYears, string[] Capabilities, int ToolCount, string Fingerprint, string DownloadUrl, string Sha256, long SizeBytes,
    PackCatalogSource? Source = null, int[]? TestedRevitYears = null);

internal sealed record PackCatalogSource(string Repository, string Path, string? Commit);

/// <summary>Reads the public pack catalog index and verifies pack downloads. Revit-independent.</summary>
internal static class PackCatalog
{
    internal const string Format = "revit-model-mcp/pack-catalog";
    internal const int FormatVersion = 1;
    internal const int MaxCatalogBytes = 2 * 1024 * 1024;
    internal const int MaxPackBytes = 16 * 1024 * 1024;
    internal const int MaxPacks = 500;
    internal const string DefaultUrl = "https://raw.githubusercontent.com/sharafutdinovdi/revit-model-mcp-packs/main/index.json";
    internal const string UrlEnvironmentVariable = "REVIT_MCP_PACK_CATALOG_URL";
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(15);

    private static readonly string[] Required =
    [
        "id", "name", "version", "description", "publisher", "minProductVersion", "revitYears", "capabilities", "toolCount",
        "fingerprint", "downloadUrl", "sha256", "sizeBytes"
    ];

    private static readonly string[] OptionalRoot = ["catalogId", "name", "updatedAt"];

    internal static string ResolveUrl()
    {
        var overrideUrl = Environment.GetEnvironmentVariable(UrlEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(overrideUrl)) return DefaultUrl;
        ValidateDownloadUrl(overrideUrl.Trim());
        return overrideUrl.Trim();
    }

    internal static void ValidateDownloadUrl(string? url)
    {
        PackManifest.ValidateText(url, 2048);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host.Length == 0 ||
            !uri.IsWellFormedOriginalString() || uri.UserInfo.Length != 0 || url!.IndexOf('#') >= 0 ||
            url.Substring(8).Split('/', '?')[0].IndexOf('@') >= 0)
            throw new ArgumentException(Loc.Source("Catalog URLs must be absolute HTTPS URLs without credentials or fragments."));
    }

    internal static IReadOnlyList<PackCatalogIndexEntry> Parse(byte[] bytes)
    {
        if (bytes is null) throw new ArgumentNullException(nameof(bytes));
        if (bytes.Length > MaxCatalogBytes) throw new ArgumentException(Loc.Source("The pack catalog exceeds 2 MB."));
        object? root;
        try { root = PackCanonicalJson.Parse(PackCanonicalJson.Decode(bytes, MaxCatalogBytes)); }
        catch (ArgumentException exception) { throw new ArgumentException(Loc.Source("The pack catalog is not valid JSON: {0}", exception.Message), exception); }
        if (root is not Dictionary<string, object?> fields || fields.Keys.Any(key => key is not ("format" or "formatVersion" or "packs") && Array.IndexOf(OptionalRoot, key) < 0) ||
            !fields.TryGetValue("format", out var format) || !Equals(format, Format) ||
            !fields.TryGetValue("formatVersion", out var version) || version is not PackCanonicalJson.JsonNumber { Text: "1" } ||
            !fields.TryGetValue("packs", out var packs) || packs is not List<object?> list)
            throw new ArgumentException(Loc.Source("The pack catalog must be a {0} version 1 object with a packs array.", Format));
        foreach (var key in OptionalRoot) if (fields.TryGetValue(key, out var meta)) Text(fields, key);
        if (list.Count > MaxPacks) throw new ArgumentException(Loc.Source("The pack catalog can list at most {0} packs.", MaxPacks));
        var entries = list.Select(ReadEntry).ToArray();
        if (entries.Select(entry => entry.Id).Distinct(StringComparer.Ordinal).Count() != entries.Length)
            throw new ArgumentException(Loc.Source("The pack catalog lists a pack id more than once."));
        return entries;
    }

    internal static byte[] VerifyDownload(PackCatalogIndexEntry entry, byte[] bytes)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));
        if (bytes is null) throw new ArgumentNullException(nameof(bytes));
        if (bytes.Length > MaxPackBytes) throw new ArgumentException(Loc.Source("The downloaded pack exceeds 16 MB."));
        if (bytes.Length != entry.SizeBytes) throw new ArgumentException(Loc.Source("The downloaded pack size does not match the catalog."));
        string hash;
        using (var sha = SHA256.Create()) hash = ToHex(sha.ComputeHash(bytes));
        if (!string.Equals(hash, entry.Sha256, StringComparison.Ordinal))
            throw new ArgumentException(Loc.Source("The downloaded pack does not match the catalog SHA-256 and was discarded."));
        return bytes;
    }

    /// <summary>Verifies the bytes, then checks that the pack inside is the one the catalog advertised.</summary>
    internal static PackExchange VerifyPack(PackCatalogIndexEntry entry, byte[] bytes)
    {
        var exchange = ToolShare.ParsePack(VerifyDownload(entry, bytes));
        if (!string.Equals(exchange.Pack.Id, entry.Id, StringComparison.Ordinal) ||
            !string.Equals(exchange.Pack.Version, entry.Version, StringComparison.Ordinal) ||
            !string.Equals(exchange.Fingerprint, entry.Fingerprint, StringComparison.Ordinal))
            throw new ArgumentException(Loc.Source("The downloaded pack does not match the id, version or fingerprint listed in the catalog."));
        return exchange;
    }

    internal const string OfficialRepository = "https://github.com/sharafutdinovdi/revit-model-mcp-packs";
    private const string OfficialDownloadPrefix = "https://raw.githubusercontent.com/sharafutdinovdi/revit-model-mcp-packs/";

    /// <summary>True when the pack comes from the official packs repository. The publisher name alone is self-declared and proves nothing.</summary>
    internal static bool IsOfficial(PackCatalogIndexEntry entry)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));
        var repository = entry.Source?.Repository.TrimEnd('/');
        return string.Equals(repository, OfficialRepository, StringComparison.OrdinalIgnoreCase) ||
            entry.DownloadUrl.StartsWith(OfficialDownloadPrefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     What a pack declares in plain words, for example "Edits model" and "Reads or writes files". "Read-only" needs
    ///     <c>read</c> and nothing else. Other declarations get no label, because nothing safe can be said about them.
    /// </summary>
    internal static IReadOnlyList<string> Effects(IReadOnlyCollection<string> capabilities)
    {
        if (capabilities is null) throw new ArgumentNullException(nameof(capabilities));
        var parts = new List<string>();
        if (capabilities.Contains("action")) parts.Add(Loc.T("Edits model"));
        else if (capabilities.Count == 1 && capabilities.Contains("read")) parts.Add(Loc.T("Read-only"));
        if (capabilities.Contains("file-io")) parts.Add(Loc.T("Reads or writes files"));
        return parts;
    }

    /// <summary>Compatibility line such as "v1.0.0 · 3 tools · Revit 2022-2027 · Tested: 2026".</summary>
    internal static string CompatibilitySummary(PackCatalogIndexEntry entry)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));
        var years = entry.RevitYears.Length == 0 ? "" : entry.RevitYears.Length == 1 || entry.RevitYears.Min() == entry.RevitYears.Max()
            ? $" · Revit {entry.RevitYears[0]}" : $" · Revit {entry.RevitYears.Min()}-{entry.RevitYears.Max()}";
        var tested = entry.TestedRevitYears is { Length: > 0 } ? " · " + Loc.F("Tested: {0}", string.Join(", ", entry.TestedRevitYears)) : "";
        return $"v{entry.Version} · {Loc.N("{0} tool", "{0} tools", entry.ToolCount)}{years}{tested}";
    }

    internal static PackCatalogStatus Status(PackCatalogIndexEntry entry, string? installedVersion)
    {
        if (entry is null) throw new ArgumentNullException(nameof(entry));
        if (installedVersion is null) return PackCatalogStatus.Available;
        return PackManifest.CompareVersions(entry.Version, installedVersion) > 0 ? PackCatalogStatus.UpdateAvailable : PackCatalogStatus.Installed;
    }

    /// <summary>Downloads at most <paramref name="maxBytes"/> over HTTPS; redirects must stay on HTTPS.</summary>
    internal static async Task<byte[]> FetchAsync(string url, int maxBytes, CancellationToken cancellation)
    {
        ValidateDownloadUrl(url);
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(FetchTimeout);
        var current = url;
        for (var hop = 0; hop <= 3; hop++)
        {
            using var response = await client.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                var next = location.IsAbsoluteUri ? location.AbsoluteUri : new Uri(new Uri(current), location).AbsoluteUri;
                ValidateDownloadUrl(next);
                current = next;
                continue;
            }
            if (!response.IsSuccessStatusCode) throw new IOException(Loc.Source("The server answered HTTP {0}.", (int)response.StatusCode));
            if (response.Content.Headers.ContentLength > maxBytes) throw new ArgumentException(Loc.Source("The download is larger than allowed."));
            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var body = await BoundedBodyReader.ReadAsync(stream, maxBytes, FetchTimeout, timeout.Token).ConfigureAwait(false);
            return body.Status switch
            {
                BodyReadStatus.Complete => body.Body,
                BodyReadStatus.TooLarge => throw new ArgumentException(Loc.Source("The download is larger than allowed.")),
                _ => throw new TimeoutException(Loc.Source("The download timed out."))
            };
        }
        throw new IOException(Loc.Source("Too many redirects."));
    }

    private static PackCatalogIndexEntry ReadEntry(object? value)
    {
        if (value is not Dictionary<string, object?> fields || Required.Any(key => !fields.ContainsKey(key)) ||
            fields.Keys.Any(key => key is not ("source" or "testedRevitYears") && Array.IndexOf(Required, key) < 0))
            throw new ArgumentException(Loc.Source("A catalog entry has missing or unknown fields."));
        var id = Text(fields, "id");
        var entry = new PackCatalogIndexEntry(id, Text(fields, "name"), Text(fields, "version"), Text(fields, "description"),
            Text(fields, "publisher"), Text(fields, "minProductVersion"), Integers(fields, "revitYears"),
            Strings(fields, "capabilities"), (int)Number(fields, "toolCount", 0, 1000), Hex(fields, "fingerprint"),
            Text(fields, "downloadUrl"), Hex(fields, "sha256"), Number(fields, "sizeBytes", 1, MaxPackBytes),
            fields.ContainsKey("source") ? ReadSource(fields["source"]) : null,
            fields.ContainsKey("testedRevitYears") ? Integers(fields, "testedRevitYears") : null);
        // Reuse the manifest rules for id, versions, display text, years and capabilities.
        new PackManifest
        {
            Id = entry.Id,
            Name = entry.Name,
            Version = entry.Version,
            Publisher = entry.Publisher,
            Description = entry.Description,
            MinProductVersion = entry.MinProductVersion,
            RevitYears = entry.RevitYears,
            Capabilities = entry.Capabilities
        }.ValidateV2();
        if (entry.TestedRevitYears is { } tested && (tested.Length == 0 || tested.Any(year => Array.IndexOf(entry.RevitYears, year) < 0)))
            throw new ArgumentException(Loc.Source("Catalog field testedRevitYears must be a non-empty subset of revitYears."));
        ValidateDownloadUrl(entry.DownloadUrl);
        return entry;
    }

    private static PackCatalogSource ReadSource(object? value)
    {
        if (value is not Dictionary<string, object?> source || !source.ContainsKey("repository") || !source.ContainsKey("path") ||
            source.Keys.Any(key => key is not ("repository" or "path" or "commit")))
            throw new ArgumentException(Loc.Source("Catalog field source must list repository, path and optional commit."));
        return new PackCatalogSource(Text(source, "repository"), Text(source, "path"), source.ContainsKey("commit") ? Text(source, "commit") : null);
    }

    private static string Text(Dictionary<string, object?> fields, string name) =>
        fields[name] as string ?? throw new ArgumentException(Loc.Source("Catalog field {0} must be a string.", name));

    private static string Hex(Dictionary<string, object?> fields, string name)
    {
        var text = Text(fields, name);
        if (text.Length != 64 || text.Any(character => character is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))))
            throw new ArgumentException(Loc.Source("Catalog field {0} must be 64 lowercase hexadecimal characters.", name));
        return text;
    }

    private static long Number(Dictionary<string, object?> fields, string name, long min, long max) =>
        fields[name] is PackCanonicalJson.JsonNumber number && long.TryParse(number.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
        parsed >= min && parsed <= max ? parsed : throw new ArgumentException(Loc.Source("Catalog field {0} must be an integer from {1} to {2}.", name, min, max));

    private static int[] Integers(Dictionary<string, object?> fields, string name) =>
        fields[name] is List<object?> items ? items.Select(item => item is PackCanonicalJson.JsonNumber number &&
            int.TryParse(number.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed :
            throw new ArgumentException(Loc.Source("Catalog field {0} must contain integers.", name))).ToArray() :
        throw new ArgumentException(Loc.Source("Catalog field {0} must be an array.", name));

    private static string[] Strings(Dictionary<string, object?> fields, string name) =>
        fields[name] is List<object?> items ? items.Select(item => item as string ??
            throw new ArgumentException(Loc.Source("Catalog field {0} must contain strings.", name))).ToArray() :
        throw new ArgumentException(Loc.Source("Catalog field {0} must be an array.", name));

    private static string ToHex(byte[] hash)
    {
        var builder = new System.Text.StringBuilder(hash.Length * 2);
        foreach (var value in hash) builder.Append(value.ToString("x2", CultureInfo.InvariantCulture));
        return builder.ToString();
    }
}
