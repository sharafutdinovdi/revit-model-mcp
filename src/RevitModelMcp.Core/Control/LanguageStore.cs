using System.Runtime.Serialization;
using System.Xml;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Control;

/// <summary>The interface language the user chose. Kept apart from the other settings, so it also works in read-only mode.</summary>
public sealed class LanguageStore(string path)
{
    private const string Automatic = "auto";
    private readonly string _path = Path.GetFullPath(path);

    public static string DefaultPath => Path.Combine(Path.GetDirectoryName(ToolStore.DefaultDirectory)!, "language.json");

    /// <summary>The chosen language, or null when the interface follows Revit.</summary>
    /// <param name="diagnostic">Why the setting was not used; otherwise null.</param>
    public string? Load(out string? diagnostic)
    {
        diagnostic = null;
        try
        {
            var value = ToolJson.Deserialize<LanguageSetting?>(File.ReadAllText(_path))?.Language;
            if (string.IsNullOrEmpty(value) || value == Automatic) return null;
            if (Loc.Known(value) is { } language) return language;
            diagnostic = $"language.json names the unknown language '{value}'; the default language is used.";
            return null;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException or SerializationException or FormatException)
        {
            diagnostic = $"Could not read language.json; the default language is used. {exception.Message}";
            return null;
        }
    }

    /// <summary>Saves the choice.</summary>
    /// <param name="language">A language code, or null to follow Revit.</param>
    public void Save(string? language)
    {
        if (language is not null && Loc.Known(language) is null) throw new ArgumentException($"Unknown language '{language}'.", nameof(language));
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        ToolStore.AtomicWrite(_path, ToolJson.Serialize(new LanguageSetting { Language = language ?? Automatic }));
    }

    [DataContract]
    private sealed record LanguageSetting
    {
        [DataMember(Name = "language")] public string? Language { get; init; }
    }
}
