using System.Globalization;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Control;

/// <summary>One resolved place on the ribbon and the visible tools it shows, in button order.</summary>
internal sealed class RibbonPlace(RibbonPlaceKind kind, string label, bool automatic = false, bool takesNewTools = false)
{
    private readonly List<string> _tools = [];

    internal RibbonPlaceKind Kind { get; } = kind;
    internal string Label { get; } = label;

    /// <summary>The label a person sees. <see cref="Label"/> is the stored one.</summary>
    internal string DisplayLabel => RibbonPlan.DisplayLabel(Label);

    /// <summary>True for a More group that the plan adds for tools without a place.</summary>
    internal bool Automatic { get; } = automatic;
    internal bool TakesNewTools { get; } = takesNewTools;
    internal IReadOnlyList<string> Tools => _tools;
    internal int Capacity => RibbonPlan.CapacityOf(Kind);
    internal bool HasRoom => _tools.Count < Capacity;

    internal void Add(string name) => _tools.Add(name);
}

/// <summary>Resolves a layout and the visible tools into ribbon places. Any layout content gives a valid plan.</summary>
internal sealed class RibbonPlan
{
    internal const int FavoritesCapacity = 8;
    internal const int GroupCapacity = 15;
    internal const int MaxGroups = 12;
    internal const int Capacity = FavoritesCapacity + MaxGroups * GroupCapacity;
    internal const string FavoritesLabel = "Favorites";
    internal const string AutomaticLabel = "More";
    internal static string FullText => Loc.Source("The ribbon has no free place. Take a tool off the ribbon or use Arrange ribbon to make room.");
    internal static string GroupLimitText => Loc.Source("The ribbon can have 12 groups. Delete a group first.");
    private readonly Dictionary<string, RibbonPlace> _shown = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RibbonPlace> _assigned = new(StringComparer.Ordinal);
    private readonly bool _hasLayout;

    internal RibbonPlace Favorites { get; } = new(RibbonPlaceKind.Favorites, FavoritesLabel);
    internal IReadOnlyList<RibbonPlace> Groups { get; }

    /// <summary>Visible tools that found no place. They stay in the My tools list.</summary>
    internal IReadOnlyList<string> ListOnly { get; }
    internal int Count => _shown.Count;
    internal string CounterText => Counter(Count);
    internal static string Counter(int count) => Loc.N("{0} of your tools on the ribbon (up to {1})", "{0} of your tools on the ribbon (up to {1})", count, Capacity);
    internal IEnumerable<RibbonPlace> Places => new[] { Favorites }.Concat(Groups);

    internal string? OverflowNotice => ListOnly.Count == 0 ? null : Loc.N(
        "{0} tool is switched on but has no place on the ribbon. The ribbon has no free place. Take a tool off the ribbon or use Arrange ribbon to make room.",
        "{0} tools are switched on but have no place on the ribbon. The ribbon has no free place. Take a tool off the ribbon or use Arrange ribbon to make room.",
        ListOnly.Count);

    /// <summary>The labels the plan gives by itself. They are stored in English and shown in the interface language.</summary>
    private static IEnumerable<(string Label, string Shown)> AutomaticLabels()
    {
        yield return (FavoritesLabel, Loc.T("Favorites"));
        yield return (AutomaticLabel, Loc.T("More", "ribbon group"));
        // Each group can take one number, so the plan never needs a higher one.
        for (var number = 2; number <= MaxGroups + 1; number++)
            yield return (NumberedLabel(number), string.Format(CultureInfo.CurrentCulture, Loc.T("More {0}", "ribbon group"), number));
    }

    private static string NumberedLabel(int number) => number == 1 ? AutomaticLabel : $"{AutomaticLabel} {number}";

    /// <summary>The label a person sees for a stored label. A name the user gave is returned unchanged.</summary>
    internal static string DisplayLabel(string label) =>
        AutomaticLabels().Where(automatic => automatic.Label == label).Select(automatic => automatic.Shown).FirstOrDefault() ?? label;

    /// <summary>True for a name the ribbon uses for its own groups, in English or as a person sees it.</summary>
    internal static bool IsAutomaticLabel(string label) => AutomaticLabels().Any(automatic =>
        string.Equals(automatic.Label, label, StringComparison.OrdinalIgnoreCase) || string.Equals(automatic.Shown, label, StringComparison.OrdinalIgnoreCase));

    internal static int CapacityOf(RibbonPlaceKind kind) => kind == RibbonPlaceKind.Favorites ? FavoritesCapacity : GroupCapacity;

    internal static string ImportOverflowNotice(int count) => Loc.SourceN(
        "{0} imported tool is in the list only because the ribbon has no free place.",
        "{0} imported tools are in the list only because the ribbon has no free place.", count);

    /// <summary>Tools that are switched on, by their stored order and then by name.</summary>
    internal static IReadOnlyList<string> Visible(IEnumerable<string> names, Func<string, ToolPresentation> presentation) =>
        names.Distinct(StringComparer.Ordinal).Select(name => (Name: name, Presentation: presentation(name)))
            .Where(tool => !tool.Presentation.Hidden)
            .OrderBy(tool => tool.Presentation.Order).ThenBy(tool => tool.Name, StringComparer.Ordinal)
            .Select(tool => tool.Name).ToArray();

    /// <param name="layout">The saved layout, or null for the default arrangement.</param>
    /// <param name="visible">Tools that are switched on, in their default order.</param>
    internal static RibbonPlan Create(RibbonLayout? layout, IEnumerable<string> visible) => new(layout, visible.Distinct(StringComparer.Ordinal).ToArray());

    private RibbonPlan(RibbonLayout? layout, IReadOnlyList<string> visible)
    {
        _hasLayout = layout is not null;
        var known = new HashSet<string>(visible, StringComparer.Ordinal);
        var groups = new List<RibbonPlace>();
        Fill(Favorites, layout?.Favorites ?? visible, known, isAssignment: _hasLayout);
        var marked = false;
        foreach (var group in layout?.Groups.Take(MaxGroups) ?? [])
        {
            var place = new RibbonPlace(group.Kind, group.Label, takesNewTools: group.TakesNewTools && !marked);
            marked |= group.TakesNewTools;
            groups.Add(place);
            Fill(place, group.Tools, known, isAssignment: true);
        }

        var target = groups.FirstOrDefault(group => group.TakesNewTools);
        var labels = new HashSet<string>(groups.Select(group => group.Label), StringComparer.OrdinalIgnoreCase);
        var number = 0;
        var listOnly = new List<string>();
        foreach (var name in visible)
        {
            if (_shown.ContainsKey(name)) continue;
            if (target is not { HasRoom: true })
            {
                if (groups.Count == MaxGroups) { listOnly.Add(name); continue; }
                string label;
                do label = NumberedLabel(++number); while (labels.Contains(label) || labels.Contains(DisplayLabel(label)));
                labels.Add(label);
                target = new RibbonPlace(RibbonPlaceKind.Menu, label, automatic: true);
                groups.Add(target);
            }
            Show(name, target);
        }
        Groups = groups;
        ListOnly = listOnly;
    }

    /// <summary>The first place that names a tool wins. A tool that does not fit is placed later like a new one.</summary>
    private void Fill(RibbonPlace place, IEnumerable<string> names, HashSet<string> known, bool isAssignment)
    {
        foreach (var name in names)
        {
            if (name is null || _shown.ContainsKey(name)) continue;
            if (isAssignment && !_assigned.ContainsKey(name)) _assigned.Add(name, place);
            if (place.HasRoom && known.Contains(name)) Show(name, place);
        }
    }

    private void Show(string name, RibbonPlace place)
    {
        place.Add(name);
        _shown.Add(name, place);
    }

    /// <summary>The place that shows the tool now, or null.</summary>
    internal RibbonPlace? PlaceOf(string name) => _shown.TryGetValue(name, out var place) ? place : null;

    /// <summary>The place the saved layout gives the tool, also while the tool is switched off.</summary>
    internal RibbonPlace? AssignedPlaceOf(string name) => _assigned.TryGetValue(name, out var place) ? place : null;

    /// <summary>True when the tool is on the ribbon or would get a place when it is switched on.</summary>
    internal bool HasRoomFor(string name) =>
        _shown.ContainsKey(name) || AssignedPlaceOf(name) is { HasRoom: true } || !_hasLayout && Favorites.HasRoom ||
        Groups.Count < MaxGroups || Groups.Any(group => (group.TakesNewTools || group.Automatic) && group.HasRoom);
}

/// <summary>A set of ribbon buttons that exists in Revit. Its kind cannot change until Revit restarts.</summary>
internal readonly record struct RibbonBlock(int Index, RibbonPlaceKind Kind);

/// <summary>Maps groups to button sets that Revit can only add, never remove, move or convert.</summary>
internal static class RibbonBlockPlan
{
    /// <summary>
    /// Gives every group with visible tools one block, and an empty group none. A returned block that is not in <paramref name="built"/> must be created.
    /// Blocks of one kind appear on the ribbon in the order they were built, so groups reuse them in that order.
    /// </summary>
    /// <returns>NeedsRestart is true when a group has to borrow a block of the other kind.</returns>
    internal static (RibbonBlock?[] Blocks, bool NeedsRestart) Assign(IReadOnlyList<RibbonBlock> built, IReadOnlyList<RibbonPlace> groups)
    {
        if (groups.Count > RibbonPlan.MaxGroups) throw new ArgumentException(RibbonPlan.GroupLimitText);
        var unused = built.ToList();
        var blocks = new RibbonBlock?[groups.Count];
        for (var index = 0; index < groups.Count; index++)
        {
            if (groups[index].Tools.Count == 0) continue;
            var match = unused.FindIndex(block => block.Kind == groups[index].Kind);
            if (match < 0) continue;
            blocks[index] = unused[match];
            unused.RemoveAt(match);
        }
        var free = new SortedSet<int>(Enumerable.Range(0, RibbonPlan.MaxGroups).Except(built.Select(block => block.Index)));
        var needsRestart = false;
        for (var index = 0; index < groups.Count; index++)
        {
            if (blocks[index] is not null || groups[index].Tools.Count == 0) continue;
            if (free.Count == 0)
            {
                blocks[index] = unused[0];
                unused.RemoveAt(0);
                needsRestart = true;
                continue;
            }
            var block = free.Contains(index) ? index : free.Min;
            free.Remove(block);
            blocks[index] = new RibbonBlock(block, groups[index].Kind);
        }
        return (blocks, needsRestart);
    }
}
