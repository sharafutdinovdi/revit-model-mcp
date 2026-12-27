using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.Core.Control;

internal enum RibbonPlaceKind { Favorites, Menu, SmallButtons }

/// <summary>A group the user named. <see cref="Tools"/> holds tool names in button order, including tools switched off the ribbon.</summary>
internal sealed record RibbonGroupLayout(string Label, RibbonPlaceKind Kind, IReadOnlyList<string> Tools, bool TakesNewTools = false);

/// <summary>Where the user's own saved tools sit on the ribbon. Whether a tool is on the ribbon stays in its presentation.</summary>
internal sealed record RibbonLayout(IReadOnlyList<string> Favorites, IReadOnlyList<RibbonGroupLayout> Groups);

internal enum RibbonLayoutStatus { None, Loaded, Damaged, Newer }

/// <param name="Stamp">Identifies the stored content, so a save can detect a change made elsewhere.</param>
internal sealed record SavedRibbonLayout(RibbonLayout? Layout, RibbonLayoutStatus Status, string Stamp)
{
    internal static string DamagedText => Loc.Source("The ribbon layout file is damaged, so the ribbon uses the default order. The file was kept. Save a new layout in Arrange ribbon to replace it.");
    internal static string NewerText => Loc.Source("The ribbon layout was saved by a newer version of Model MCP, so the ribbon uses the default order. Update Model MCP to change the layout.");

    internal string? Notice => Status switch
    {
        RibbonLayoutStatus.Damaged => DamagedText,
        RibbonLayoutStatus.Newer => NewerText,
        _ => null
    };
}

/// <summary>Another window or another Revit process saved a different layout after this one was read.</summary>
internal sealed class RibbonLayoutChangedException(string stamp)
    : InvalidOperationException(Loc.Source("The ribbon layout changed in another window. Review it and try again."))
{
    /// <summary>The stamp of the layout that is stored now.</summary>
    internal string Stamp { get; } = stamp;
}

internal sealed class RibbonLayoutStore(ToolStore store)
{
    internal const string FileName = ".ribbon-layout.json";
    internal const string DamagedFileName = ".ribbon-layout.damaged.json";
    internal const int MaxBytes = 64 * 1024;
    internal const int MaxLabelLength = 40;
    // A newer version may allow a larger file. It is read up to this size only to find its version.
    private const int MaxVersionedBytes = 1024 * 1024;
    private const int CurrentVersion = 1;
    private const string NoFile = "none";
    private const string Unreadable = "unreadable";
    private string FilePath => Path.Combine(store.DirectoryPath, FileName);

    [DataContract]
    private sealed record LayoutFile
    {
        [DataMember(Order = 0)] public int Version { get; init; }
        [DataMember(Order = 1)] public string[]? Favorites { get; init; }
        [DataMember(Order = 2)] public GroupFile[]? Groups { get; init; }
    }

    [DataContract]
    private sealed record GroupFile
    {
        [DataMember(Order = 0)] public string? Label { get; init; }
        [DataMember(Order = 1)] public string? Kind { get; init; }
        [DataMember(Order = 2)] public bool TakesNewTools { get; init; }
        [DataMember(Order = 3)] public string[]? Tools { get; init; }
    }

    /// <summary>Never throws on file content. A file that cannot be used leaves the default order.</summary>
    internal SavedRibbonLayout Load()
    {
        using var storeLock = store.AcquireStoreLock();
        var stamp = Unreadable;
        try
        {
            ToolStore.RefuseLink(FilePath);
            var file = new FileInfo(FilePath);
            if (!file.Exists) return new SavedRibbonLayout(null, RibbonLayoutStatus.None, NoFile);
            if (file.Length > MaxVersionedBytes)
                return new SavedRibbonLayout(null, RibbonLayoutStatus.Damaged, $"{file.Length}:{file.LastWriteTimeUtc.Ticks}");
            var bytes = File.ReadAllBytes(FilePath);
            using (var hash = SHA256.Create()) stamp = Convert.ToBase64String(hash.ComputeHash(bytes));
            if (ReadVersion(bytes) > CurrentVersion) return new SavedRibbonLayout(null, RibbonLayoutStatus.Newer, stamp);
            if (bytes.Length > MaxBytes) return new SavedRibbonLayout(null, RibbonLayoutStatus.Damaged, stamp);
            return new SavedRibbonLayout(Parse(bytes), RibbonLayoutStatus.Loaded, stamp);
        }
        catch (Exception exception) when (ToolStore.IsInvalidTool(exception))
        {
            return new SavedRibbonLayout(null, RibbonLayoutStatus.Damaged, stamp);
        }
    }

    /// <summary>Saves the layout and the changed on/off switches under one store lock.</summary>
    /// <param name="layout">The layout to store.</param>
    /// <param name="expectedStamp">The stamp the edited layout was read with.</param>
    /// <param name="hidden">New switch values by tool name. A tool that no longer exists is skipped.</param>
    /// <param name="gate">Runs under the lock before the first write.</param>
    /// <exception cref="RibbonLayoutChangedException">The stored layout is not the one that was edited. Nothing was written.</exception>
    internal void Save(RibbonLayout layout, string expectedStamp, IReadOnlyDictionary<string, bool>? hidden = null, Action? gate = null)
    {
        Validate(layout);
        using var storeLock = store.AcquireStoreLock();
        gate?.Invoke();
        var stored = Load();
        if (stored.Status == RibbonLayoutStatus.Newer) throw new InvalidOperationException(SavedRibbonLayout.NewerText);
        if (stored.Stamp == Unreadable) throw new InvalidOperationException(Loc.Source("The ribbon layout file cannot be read. Check its permissions."));
        if (stored.Stamp != expectedStamp) throw new RibbonLayoutChangedException(stored.Stamp);
        var payload = Encoding.UTF8.GetBytes(ToolJson.Serialize(new LayoutFile
        {
            Version = CurrentVersion,
            Favorites = layout.Favorites.ToArray(),
            Groups = layout.Groups.Select(group => new GroupFile
            {
                Label = group.Label,
                Kind = group.Kind == RibbonPlaceKind.Menu ? "menu" : "small-buttons",
                TakesNewTools = group.TakesNewTools,
                Tools = group.Tools.ToArray()
            }).ToArray()
        }));
        if (payload.Length > MaxBytes) throw new ArgumentException(Loc.Source("The ribbon layout is too large."));

        // The layout goes last: until it is written, the same save can be repeated.
        if (hidden is not null) SaveSwitches(hidden);
        if (stored.Status == RibbonLayoutStatus.Damaged)
        {
            var kept = Path.Combine(store.DirectoryPath, DamagedFileName);
            ToolStore.RefuseLink(kept);
            if (File.Exists(kept)) File.Delete(kept);
            File.Move(FilePath, kept);
        }
        ToolStore.AtomicWrite(FilePath, payload);
    }

    private void SaveSwitches(IReadOnlyDictionary<string, bool> hidden)
    {
        var presentations = new ToolPresentationStore(store.PresentationDirectory);
        foreach (var change in hidden)
        {
            ToolPresentation current;
            try { current = store.GetWithPresentation(change.Key).Presentation; }
            catch (InvalidOperationException) { continue; }
            if (current.Hidden != change.Value) presentations.Save(change.Key, current with { Hidden = change.Value });
        }
    }

    private static int ReadVersion(byte[] bytes)
    {
        using var reader = JsonReaderWriterFactory.CreateJsonReader(bytes, new XmlDictionaryReaderQuotas { MaxDepth = 64, MaxStringContentLength = MaxVersionedBytes, MaxArrayLength = MaxVersionedBytes });
        var version = XElement.Load(reader).Element(nameof(LayoutFile.Version));
        if ((string?)version?.Attribute("type") != "number" ||
            !int.TryParse(version!.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) || number < 1)
            throw new FormatException("The ribbon layout has no version.");
        return number;
    }

    private static RibbonLayout Parse(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        if (new DataContractJsonSerializer(typeof(LayoutFile)).ReadObject(stream) is not LayoutFile { Favorites: not null, Groups: not null } file)
            throw new FormatException("The ribbon layout is incomplete.");
        if (file.Groups.Length > RibbonPlan.MaxGroups) throw new FormatException("The ribbon layout has too many groups.");
        return new RibbonLayout(file.Favorites, file.Groups.Select(group => new RibbonGroupLayout(
            ValidateLabel(group?.Label),
            group!.Kind switch
            {
                "menu" => RibbonPlaceKind.Menu,
                "small-buttons" => RibbonPlaceKind.SmallButtons,
                _ => throw new FormatException("The ribbon layout has an unknown group kind.")
            },
            group.Tools ?? throw new FormatException("The ribbon layout is incomplete."), group.TakesNewTools)).ToArray());
    }

    private static void Validate(RibbonLayout layout)
    {
        if (layout.Groups.Count > RibbonPlan.MaxGroups) throw new ArgumentException(RibbonPlan.GroupLimitText);
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RibbonPlan.FavoritesLabel };
        var tools = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in layout.Groups)
        {
            if (group.Kind == RibbonPlaceKind.Favorites) throw new ArgumentException("A group must be a menu or small buttons.");
            if (!labels.Add(ValidateLabel(group.Label))) throw new ArgumentException(Loc.Source("Two groups are named {0}. Give each group its own name.", group.Label));
        }
        foreach (var name in layout.Favorites.Concat(layout.Groups.SelectMany(group => group.Tools)))
        {
            ToolStore.ValidateName(name);
            if (!tools.Add(name)) throw new ArgumentException(Loc.Source("{0} is in two places. A tool can sit in one place only.", name));
        }
    }

    internal static string ValidateLabel(string? label)
    {
        PackCanonicalJson.ValidateDisplayText(label);
        if (string.IsNullOrWhiteSpace(label) || label!.Length > MaxLabelLength)
            throw new ArgumentException(Loc.Source("Group name must contain 1 to {0} characters.", MaxLabelLength));
        if (label.Any(char.IsControl)) throw new ArgumentException(Loc.Source("Group name cannot contain control characters."));
        return label;
    }
}
