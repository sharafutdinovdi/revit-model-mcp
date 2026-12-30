using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Xml;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Control;

internal sealed class ToolsetSettingsStore(string path)
{
    private static readonly string[] ToolsetNames =
    [
        "core", "read", "actions", "documents", "views-sheets", "family", "links", "cad-mep", "export", "batch", "code"
    ];

    internal sealed record Preset(string Label, IReadOnlyCollection<string>? Sets, string Description);

    /// <summary>The roles in the interface language. Each read creates new objects.</summary>
    internal static IReadOnlyList<Preset> Presets =>
    [
        new(Loc.T("All", "role"), null, Loc.T("Every tool is on.")),
        new(Loc.T("BIM coordinator"), ["core", "read", "documents", "links", "export", "batch"], Loc.T("Check models and links, export files, work with many models.")),
        new(Loc.T("Modeller"), ["core", "read", "actions", "documents", "views-sheets", "cad-mep"], Loc.T("Edit elements, views, sheets, CAD and MEP.")),
        new(Loc.T("Sheets and documentation"), ["core", "read", "documents", "views-sheets", "export"], Loc.T("Make views and sheets, then export them.")),
        new(Loc.T("Families"), ["core", "read", "documents", "family"], Loc.T("Load, place, edit and check families.")),
        new(Loc.T("Model exchange"), ["core", "documents", "links", "cad-mep", "export"], Loc.T("Bring in links and CAD files, send out models.")),
        new(Loc.T("Portfolio reporting"), ["core", "read", "documents", "export", "batch"], Loc.T("Check many models and make reports.")),
        new(Loc.T("Code first"), ["core", "documents", "code"], Loc.T("Let the AI write and run C# code."))
    ];
    private readonly string _path = Path.GetFullPath(path);

    public static IReadOnlyList<string> KnownNames { get; } = Array.AsReadOnly(ToolsetNames);
    public static string DefaultPath => Path.Combine(Path.GetDirectoryName(ToolStore.DefaultDirectory)!, "toolsets.json");

    public string[] Load(out string? diagnostic)
    {
        diagnostic = null;
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var content = new MemoryStream();
            stream.CopyTo(content);
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Utf8Bom.Strip(content.ToArray()), new XmlDictionaryReaderQuotas());
            var root = System.Xml.Linq.XElement.Load(reader);
            if ((string?)root.Attribute("type") != "array")
                throw new FormatException(Loc.Source("Expected a JSON array of toolset names."));

            var enabled = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in root.Elements())
            {
                if ((string?)item.Attribute("type") != "string" || !IsKnown(item.Value))
                    throw new FormatException(Loc.Source("Expected known toolset names."));
                enabled.Add(item.Value);
            }
            return ToolsetNames.Where(enabled.Contains).ToArray();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return (string[])ToolsetNames.Clone();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException or SerializationException or FormatException
            or InvalidOperationException) // An empty file has no root element.
        {
            diagnostic = Loc.Source("Could not read toolsets.json; all toolsets are enabled. {0}", exception.Message);
            return (string[])ToolsetNames.Clone();
        }
    }

    public void Save(IEnumerable<string> enabledToolsets)
    {
        if (enabledToolsets is null) throw new ArgumentNullException(nameof(enabledToolsets));

        var enabled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in enabledToolsets)
        {
            if (!IsKnown(name)) throw new ArgumentException($"Unknown toolset '{name}'.", nameof(enabledToolsets));
            enabled.Add(name);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        ToolStore.AtomicWrite(_path, ToolJson.Serialize(ToolsetNames.Where(enabled.Contains).ToArray()));
    }

    private static bool IsKnown(string name) => Array.IndexOf(ToolsetNames, name) >= 0;
}
