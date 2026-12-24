using System.IO.Compression;
using System.Text;
using RevitModelMcp.Core.Models;

namespace RevitModelMcp.Core.Control;

public enum ApiYearStatus
{
    Missing,
    Supported,
    Obsolete
}

/// <summary>Presence of one Revit API type or member in each indexed year.</summary>
public sealed class ApiAvailability
{
    private readonly ApiYearStatus[] _statuses;

    internal ApiAvailability(string key, ApiYearStatus[] statuses, string? replacementHint, IReadOnlyList<ApiSignatureChange> signatureChanges)
    {
        Key = key;
        _statuses = statuses;
        ReplacementHint = replacementHint;
        SignatureChanges = signatureChanges;
    }

    public string Key { get; }
    public string? ReplacementHint { get; }

    /// <summary>Return type and accessors per first year. Empty when they are the same in every year.</summary>
    public IReadOnlyList<ApiSignatureChange> SignatureChanges { get; }

    public bool SupportedInAllYears => _statuses.All(status => status == ApiYearStatus.Supported);

    /// <summary>First and last indexed years that have the member. Null when it was removed before the first one.</summary>
    public int? MinYear => YearAt(Array.FindIndex(_statuses, IsPresent));

    public int? MaxYear => YearAt(Array.FindLastIndex(_statuses, IsPresent));

    /// <summary>The year the member first appeared, or null when it is already in the first indexed year.</summary>
    public int? Introduced => MinYear is int year && year > ApiVersionIndex.FirstYear ? year : null;

    /// <summary>The year the member became obsolete for good. The first indexed year also stands for earlier ones.</summary>
    public int? ObsoleteSince
    {
        get
        {
            var last = Array.FindLastIndex(_statuses, IsPresent);
            var first = last;
            while (first >= 0 && _statuses[first] == ApiYearStatus.Obsolete) first--;
            return first == last ? null : YearAt(first + 1);
        }
    }

    /// <summary>The first year without the member after its last appearance. The first indexed year also stands for earlier ones.</summary>
    public int? RemovedIn
    {
        get
        {
            var last = Array.FindLastIndex(_statuses, IsPresent);
            return last == _statuses.Length - 1 ? null : YearAt(last + 1);
        }
    }

    public ApiYearStatus In(int year) => ApiVersionIndex.Covers(year) ? _statuses[year - ApiVersionIndex.FirstYear]
        : throw new ArgumentOutOfRangeException(nameof(year), year,
            $"The Revit API version index covers {ApiVersionIndex.FirstYear} to {ApiVersionIndex.LastYear}.");

    /// <summary>Return type and accessors in the year, or null when they never changed.</summary>
    public string? SignatureIn(int year) => SignatureChanges.LastOrDefault(change => change.Year <= year)?.Signature;

    private static bool IsPresent(ApiYearStatus status) => status != ApiYearStatus.Missing;

    private static int? YearAt(int index) => index < 0 ? null : ApiVersionIndex.FirstYear + index;
}

/// <summary>
/// Offline index of the public Revit API in 2022-2027. It holds names and signatures only, and build/ApiVersionIndex generates it.
/// It says whether a member exists, never whether code compiles or runs.
/// </summary>
public static class ApiVersionIndex
{
    public const int FirstYear = 2022;
    public const int LastYear = 2027;

    private const string ResourceName = "RevitModelMcp.Core.Control.revit_api_versions.txt.gz";
    private const string TypeLine = "\nT:";
    private const string Damaged = "The Revit API version index is damaged.";

    private static readonly Lazy<Dictionary<string, string>> Types = new(() =>
    {
        using var resource = typeof(ApiVersionIndex).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("The Revit API version index resource is missing.");
        return Load(resource);
    });

    public static IReadOnlyList<int> Years { get; } = Enumerable.Range(FirstYear, LastYear - FirstYear + 1).ToArray();

    public static bool Covers(int year) => year is >= FirstYear and <= LastYear;

    /// <summary>Finds one type or member. Returns null when no indexed year has it, so a misspelled name is never supported.</summary>
    /// <param name="memberKey">
    /// The C# documentation ID, as Roslyn's GetDocumentationCommentId and the XML documentation files write it: a kind prefix
    /// (T, M, P, F or E), the full type name with dots for nested types, the member name and the full parameter types.
    /// Examples: <c>T:Autodesk.Revit.DB.ElementId</c>, <c>P:Autodesk.Revit.DB.ElementId.Value</c>,
    /// <c>M:Autodesk.Revit.DB.ElementId.#ctor(System.Int64)</c>, <c>M:Autodesk.Revit.DB.ExtensibleStorage.Entity.Get``1(System.String)</c>.
    /// A member inherited by the named type is found too. Use the property key for an accessor such as get_Parameter.
    /// </param>
    /// <exception cref="InvalidDataException">The index is missing or damaged.</exception>
    public static ApiAvailability? Find(string memberKey)
    {
        if (memberKey is null || memberKey.Length < 3 || memberKey[1] != ':') return null;
        if (memberKey[0] == 'T')
            return Types.Value.TryGetValue(memberKey.Substring(2), out var block) ? Describe(memberKey, FirstLine(block), null) : null;
        var end = memberKey.IndexOf('(');
        var dot = memberKey.LastIndexOf('.', (end < 0 ? memberKey.Length : end) - 1);
        if (dot < 3 || !Types.Value.TryGetValue(memberKey.Substring(2, dot - 2), out var type)) return null;
        var member = memberKey.Substring(0, 2) + memberKey.Substring(dot + 1);
        return FindLine(type, member) is { } found ? Describe(memberKey, FirstLine(type), found) : null;
    }

    /// <summary>
    /// Matches names the compiler could not resolve. It remembers answers, misses included, and reads each type once, so one script
    /// with thousands of bad names stays cheap. Create one per script; it is not thread-safe.
    /// </summary>
    internal sealed class NameLookup
    {
        private readonly Dictionary<(string? TypeName, string Name), ApiAvailability?> _answers = [];
        private readonly Dictionary<string, ILookup<string, string>> _members = new(StringComparer.Ordinal);
        private ILookup<string, string>? _types;

        /// <summary>All overloads count as one, so a year supports the name when any overload exists.</summary>
        /// <param name="typeName">Full name of the receiver type, or null to match type names.</param>
        /// <param name="name">Simple member or type name.</param>
        internal ApiAvailability? Find(string? typeName, string name)
        {
            if (!_answers.TryGetValue((typeName, name), out var answer))
                _answers[(typeName, name)] = answer = Search(typeName, name);
            return answer;
        }

        private ApiAvailability? Search(string? typeName, string name)
        {
            var found = new List<ApiAvailability>();
            if (typeName is null)
            {
                _types ??= Types.Value.Keys.ToLookup(key => key.Substring(key.LastIndexOf('.') + 1), StringComparer.Ordinal);
                found.AddRange(_types[name].Select(key => ApiVersionIndex.Find("T:" + key)!));
            }
            else
            {
                for (var current = new Queue<string>([typeName]); current.Count > 0;)
                {
                    var declaring = current.Dequeue();
                    if (!Types.Value.TryGetValue(declaring, out var block)) continue;
                    if (!_members.TryGetValue(declaring, out var members))
                        _members[declaring] = members = block.Split('\n').Skip(1).ToLookup(SimpleName, StringComparer.Ordinal);
                    foreach (var line in members[name])
                        if (ApiVersionIndex.Find(line.Substring(0, 2) + typeName + "." + line.Split('\t')[0].Substring(2)) is { } match)
                            found.Add(match);
                    foreach (var item in Bases(FirstLine(block))) current.Enqueue(item);
                }
            }
            if (found.Count < 2) return found.FirstOrDefault();
            var statuses = Years.Select(year => found.Any(item => item.In(year) == ApiYearStatus.Supported) ? ApiYearStatus.Supported
                : found.Any(item => item.In(year) == ApiYearStatus.Obsolete) ? ApiYearStatus.Obsolete : ApiYearStatus.Missing).ToArray();
            return new ApiAvailability(typeName is null ? name : typeName + "." + name, statuses,
                found.Select(item => item.ReplacementHint).FirstOrDefault(hint => hint is not null),
                found.Select(item => item.SignatureChanges).FirstOrDefault(changes => changes.Count > 0) ?? []);
        }
    }

    /// <summary>Member name in a line such as <c>M:Get``1(System.String)</c>, without arity and parameters.</summary>
    private static string SimpleName(string line)
    {
        var end = line.IndexOfAny(['(', '`', '\t', '~']);
        return end < 0 ? line.Substring(2) : line.Substring(2, end - 2);
    }

    /// <summary>Finds the member line on the type or on what it inherits, with the status of the declaring type filled in.</summary>
    private static string[]? FindLine(string block, string member)
    {
        for (var start = block.IndexOf("\n" + member, StringComparison.Ordinal); start >= 0;
             start = block.IndexOf("\n" + member, start + 1, StringComparison.Ordinal))
        {
            var next = start + 1 + member.Length;
            if (next < block.Length && block[next] is not ('\n' or '\t')) continue;
            var end = block.IndexOf('\n', start + 1);
            var line = Columns(end < 0 ? block.Substring(start + 1) : block.Substring(start + 1, end - start - 1));
            if (line[1].Length == 0) line[1] = FirstLine(block)[1].Replace('o', '+');
            return line;
        }
        // Constructors are never inherited.
        if (member.StartsWith("M:#", StringComparison.Ordinal)) return null;
        return Bases(FirstLine(block)).Select(item => Types.Value.TryGetValue(item, out var inherited) ? FindLine(inherited, member) : null)
            .FirstOrDefault(line => line is not null);
    }

    private static ApiAvailability Describe(string key, string[] type, string[]? member)
    {
        var statuses = new ApiYearStatus[Years.Count];
        for (var index = 0; index < statuses.Length; index++)
        {
            var own = member?[1][index] ?? '+';
            statuses[index] = type[1][index] == '-' || own == '-' ? ApiYearStatus.Missing
                : type[1][index] == 'o' || own == 'o' ? ApiYearStatus.Obsolete : ApiYearStatus.Supported;
        }
        var hint = member is { } line && line[2].Length > 0 ? line[2] : type[2];
        return new ApiAvailability(key, statuses, hint.Length > 0 ? hint : null, member is null || member[3].Length == 0 ? []
            : member[3].Split('|').Select(change => new ApiSignatureChange
            {
                Year = int.Parse(change.Substring(0, 4), System.Globalization.CultureInfo.InvariantCulture),
                Signature = change.Substring(5)
            }).ToList());
    }

    private static string[] FirstLine(string block)
    {
        var end = block.IndexOf('\n');
        return Columns(end < 0 ? block : block.Substring(0, end));
    }

    /// <summary>Key, status per year, hint and extra data. The file leaves out trailing empty columns.</summary>
    private static string[] Columns(string line)
    {
        var columns = line.Split('\t');
        return [columns[0], columns.ElementAtOrDefault(1) ?? "", columns.ElementAtOrDefault(2) ?? "", columns.ElementAtOrDefault(3) ?? ""];
    }

    private static string[] Bases(string[] type) => type[3].Length == 0 ? [] : type[3].Split(';');

    /// <summary>Type name to its lines. The first line describes the type and the others its members.</summary>
    internal static Dictionary<string, string> Load(Stream compressed)
    {
        using var packed = new MemoryStream();
        compressed.CopyTo(packed);
        packed.Position = 0;
        using var unpacked = new MemoryStream();
        try
        {
            using var gzip = new GZipStream(packed, CompressionMode.Decompress, true);
            gzip.CopyTo(unpacked);
        }
        catch (IOException exception)
        {
            throw new InvalidDataException(Damaged, exception);
        }
        // Some runtimes end a cut stream without an error. The last four bytes hold the unpacked size.
        if (packed.Length < 4 || BitConverter.ToInt32(packed.GetBuffer(), (int)packed.Length - 4) != unpacked.Length)
            throw new InvalidDataException(Damaged);
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var block in Encoding.UTF8.GetString(unpacked.GetBuffer(), 0, (int)unpacked.Length).TrimEnd('\n')
                     .Split([TypeLine], StringSplitOptions.None).Skip(1))
        {
            var type = FirstLine(block);
            if (type[1].Length != Years.Count || types.ContainsKey(type[0])) throw new InvalidDataException(Damaged);
            types.Add(type[0], block);
        }
        return types.Count > 0 ? types : throw new InvalidDataException(Damaged);
    }
}
