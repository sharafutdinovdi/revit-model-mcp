using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// Builds the Revit API version index from the reference packages in the local NuGet cache.
// Run from the repository root: dotnet run --project build/ApiVersionIndex [-- --check]
// --check rebuilds the index from the package versions it records and fails when the committed file differs.
const int firstYear = 2022;
const int lastYear = 2027;
const string output = "server/revit_model_mcp/data/revit_api_versions.txt.gz";
const string hintsPath = "build/ApiVersionIndex/replacement-hints.json";
string[] packageNames = ["nice3point.revit.api.revitapi", "nice3point.revit.api.revitapiui"];

if (args is not ([] or ["--check"]))
{
    Console.Error.WriteLine("Usage: ApiVersionIndex [--check]");
    return 2;
}
var check = args.Length == 1;
var years = Enumerable.Range(firstYear, lastYear - firstYear + 1).ToArray();

try
{
    var committed = check ? Unpack(File.ReadAllBytes(output)) : null;
    var cache = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured ? configured
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
    var versions = years.Select(year => committed is null ? LatestVersion(cache, year) : RecordedVersion(committed, year)).ToArray();
    var surfaces = versions.Select(version => ApiSurface.Read(packageNames.Select(name => AssemblyPath(cache, name, version)))).ToArray();
    var hints = JsonSerializer.Deserialize<HintFile>(File.ReadAllText(hintsPath), JsonSerializerOptions.Web)
        ?? throw new InvalidDataException($"{hintsPath} is empty.");
    var text = Build(versions, surfaces, hints);
    if (check)
    {
        if (text != committed) throw new InvalidDataException($"{output} is out of date. Run: dotnet run --project build/ApiVersionIndex");
        Console.WriteLine($"PASS: {output} matches {string.Join(", ", versions)}.");
        return 0;
    }
    var packed = Pack(text);
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    File.WriteAllBytes(output, packed);
    Console.WriteLine($"Wrote {output}: {packed.Length} bytes, {text.Count(character => character == '\n')} lines, {string.Join(", ", versions)}.");
    return 0;
}
catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or BadImageFormatException)
{
    Console.Error.WriteLine($"ERROR: {exception.Message}");
    return 1;
}

string LatestVersion(string cache, int year)
{
    var folders = packageNames.Select(name => Path.Combine(cache, name)).Select(folder =>
        Directory.Exists(folder) ? Directory.GetDirectories(folder, year + ".*").Select(item => Path.GetFileName(item)) : []);
    return folders.Aggregate((first, second) => first.Intersect(second)).Where(item => Version.TryParse(item, out _)).MaxBy(Version.Parse)
        ?? throw new InvalidDataException($"No {year} reference packages in {cache}. Restore {string.Join(" and ", packageNames)}.");
}

string RecordedVersion(string text, int year) =>
    Regex.Match(text, $@"^package\t{year}\t(\S+)$", RegexOptions.Multiline) is { Success: true } match ? match.Groups[1].Value
        : throw new InvalidDataException($"{output} does not record a package for {year}.");

string AssemblyPath(string cache, string package, string version)
{
    var folder = Path.Combine(cache, package, version, "ref");
    var files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.dll", SearchOption.AllDirectories) : [];
    return files.Length == 1 ? files[0]
        : throw new InvalidDataException($"Expected one reference assembly for {package} {version} in {cache}, found {files.Length}.");
}

// One line per type, then one line per member: key, status, hint, extra, tab separated without trailing tabs.
// status has one character per year: '+' supported, 'o' obsolete, '-' missing. A member without one follows its type.
// extra lists base types for a type, and the shape per first year for a member whose shape changed.
string Build(string[] versions, ApiSurface[] surfaces, HintFile hints)
{
    var types = new SortedDictionary<string, SortedDictionary<string, Line>>(StringComparer.Ordinal);
    foreach (var name in surfaces.SelectMany(surface => surface.PublicTypes).Distinct())
    {
        var declared = surfaces.Select(surface => surface.PublicTypes.Contains(name) ? surface.Types[name] : null).ToArray();
        var bases = declared.Last(type => type is not null)!.Bases.Where(item => surfaces.Any(surface => surface.PublicTypes.Contains(item)));
        var status = Status(declared.Select(type => type?.Entry));
        var lines = new SortedDictionary<string, Line>(StringComparer.Ordinal) { [""] = new(status, string.Join(";", bases)) };
        var presence = status.Replace('o', '+');
        foreach (var member in declared.SelectMany(type => type?.Members.Keys.AsEnumerable() ?? []).Distinct())
        {
            var entries = surfaces.Select((surface, index) => declared[index] is null ? null : surface.Find(name, member)).ToArray();
            var memberStatus = Status(entries);
            lines[member] = new(memberStatus == presence ? "" : memberStatus, Shapes(entries));
        }
        types.Add(name, lines);
    }

    var known = types.SelectMany(type => type.Value.Keys.Where(member => member.Length > 0)
        .Select(member => Simple(type.Key) + "." + member[2..].Split('(', '`')[0])).ToHashSet(StringComparer.Ordinal);
    foreach (var (group, removedEarlier) in hints.Hints.Select(item => (item, false)).Concat(hints.RemovedBeforeFirstYear.Select(item => (item, true))))
    {
        if (Regex.Matches(group.Hint, @"\b[A-Z]\w*\.[A-Z]\w*").FirstOrDefault(match => !known.Contains(match.Value)) is { } unknown)
            throw new InvalidDataException($"The hint \"{group.Hint}\" names {unknown.Value}, which is not in the index.");
        foreach (var pattern in group.Members)
        {
            var (type, member) = Split(pattern.TrimEnd('*'), types, removedEarlier);
            if (removedEarlier)
            {
                if (!types.TryGetValue(type, out var target)) types.Add(type, target = new(StringComparer.Ordinal));
                if (!target.TryAdd(member, new(new string('-', years.Length), "", group.Hint)))
                    throw new InvalidDataException($"{pattern} still exists in an indexed year.");
                continue;
            }
            var matches = types[type].Where(item => pattern.EndsWith('*') ? item.Key.StartsWith(member, StringComparison.Ordinal) : item.Key == member)
                .Where(item => item.Value.Status.Contains('o') || item.Value.Status.EndsWith('-')).ToList();
            if (matches.Count == 0) throw new InvalidDataException($"{pattern} matches no obsolete or removed member.");
            foreach (var match in matches) types[type][match.Key] = match.Value with { Hint = group.Hint };
        }
    }

    var text = new StringBuilder("schema\t1\n");
    for (var index = 0; index < years.Length; index++) text.Append($"package\t{years[index]}\t{versions[index]}\n");
    foreach (var (type, lines) in types)
        foreach (var (member, line) in lines)
            text.Append(string.Join('\t', member.Length == 0 ? "T:" + type : member, line.Status, line.Hint, line.Extra).TrimEnd('\t')).Append('\n');
    return text.ToString();
}

static string Status(IEnumerable<ApiEntry?> entries) => string.Concat(entries.Select(entry => entry is null ? '-' : entry.Obsolete ? 'o' : '+'));

string Shapes(ApiEntry?[] entries)
{
    var changes = new List<string>();
    string? current = null;
    for (var index = 0; index < entries.Length; index++)
    {
        if (entries[index] is not { } entry || entry.Shape == current) continue;
        current = entry.Shape;
        changes.Add(years[index] + "=" + current);
    }
    return changes.Count > 1 ? string.Join("|", changes) : "";
}

static string Simple(string type) => type[(type.LastIndexOf('.') + 1)..].Split('`')[0];

// Splits "P:Namespace.Type.Name" into the type and the "P:Name" key used inside it.
static (string Type, string Member) Split(string key, IReadOnlyDictionary<string, SortedDictionary<string, Line>> types, bool allowNewType)
{
    if (key.StartsWith("T:", StringComparison.Ordinal))
        return allowNewType || types.ContainsKey(key[2..]) ? (key[2..], "") : throw new InvalidDataException($"{key} is not in the index.");
    var end = key.IndexOf('(') is >= 0 and var parameters ? parameters : key.Length;
    var dot = key.LastIndexOf('.', end - 1);
    var type = key[2..dot];
    return types.ContainsKey(type) ? (type, key[..2] + key[(dot + 1)..]) : throw new InvalidDataException($"{type} is not in the index.");
}

static byte[] Pack(string text)
{
    using var buffer = new MemoryStream();
    using (var zip = new GZipStream(buffer, CompressionLevel.SmallestSize)) zip.Write(Encoding.UTF8.GetBytes(text));
    return buffer.ToArray();
}

static string Unpack(byte[] packed)
{
    using var reader = new StreamReader(new GZipStream(new MemoryStream(packed), CompressionMode.Decompress), Encoding.UTF8);
    return reader.ReadToEnd();
}

internal sealed record Line(string Status, string Extra, string Hint = "");

internal sealed record HintGroup(string[] Members, string Hint);

/// <summary>Curated replacements. A trailing <c>*</c> matches every obsolete or removed overload with that prefix.</summary>
internal sealed record HintFile(HintGroup[] Hints, HintGroup[] RemovedBeforeFirstYear);
