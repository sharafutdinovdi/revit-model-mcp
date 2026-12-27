using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Xml;

namespace RevitModelMcp.Core.Control;

internal sealed class ToolsetSettingsStore(string path)
{
    private static readonly string[] ToolsetNames =
    [
        "core", "read", "actions", "documents", "views-sheets", "family", "links", "cad-mep", "export", "batch", "code"
    ];

    internal sealed record Preset(string Label, IReadOnlyCollection<string>? Sets, string Description);

    internal static IReadOnlyList<Preset> Presets { get; } =
    [
        new("All", null, "Every tool is on."),
        new("BIM coordinator", ["core", "read", "documents", "links", "export", "batch"], "Check models and links, export files, work with many models."),
        new("Modeller", ["core", "read", "actions", "documents", "views-sheets", "cad-mep"], "Edit elements, views, sheets, CAD and MEP."),
        new("Sheets and documentation", ["core", "read", "documents", "views-sheets", "export"], "Make views and sheets, then export them."),
        new("Families", ["core", "read", "documents", "family"], "Load, place, edit and check families."),
        new("Model exchange", ["core", "documents", "links", "cad-mep", "export"], "Bring in links and CAD files, send out models."),
        new("Portfolio reporting", ["core", "read", "documents", "export", "batch"], "Check many models and make reports."),
        new("Code first", ["core", "documents", "code"], "Let the AI write and run C# code.")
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
            using var reader = JsonReaderWriterFactory.CreateJsonReader(stream, new XmlDictionaryReaderQuotas());
            var root = System.Xml.Linq.XElement.Load(reader);
            if ((string?)root.Attribute("type") != "array")
                throw new FormatException("Expected a JSON array of toolset names.");

            var enabled = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in root.Elements())
            {
                if ((string?)item.Attribute("type") != "string" || !IsKnown(item.Value))
                    throw new FormatException("Expected known toolset names.");
                enabled.Add(item.Value);
            }
            return ToolsetNames.Where(enabled.Contains).ToArray();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return (string[])ToolsetNames.Clone();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException or SerializationException or FormatException)
        {
            diagnostic = $"Could not read toolsets.json; all toolsets are enabled. {exception.Message}";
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
