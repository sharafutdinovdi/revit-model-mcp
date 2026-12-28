using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Control;

/// <summary>An editable copy of the ribbon. Nothing is stored until the layout and the switch changes are saved.</summary>
internal sealed class RibbonDraft
{
    internal sealed class Place(string label, RibbonPlaceKind kind, IEnumerable<string> tools, bool takesNewTools = false)
    {
        internal string Label { get; set; } = label;
        internal string DisplayLabel => RibbonPlan.DisplayLabel(Label);
        internal RibbonPlaceKind Kind { get; set; } = kind;
        internal bool TakesNewTools { get; set; } = takesNewTools;
        internal List<string> Tools { get; } = tools.ToList();
        internal int Capacity => RibbonPlan.CapacityOf(Kind);
    }

    private readonly HashSet<string> _hidden;
    private readonly HashSet<string> _hiddenBefore;
    private readonly List<Place> _places;

    /// <summary>Favorites first, then the groups in ribbon order.</summary>
    internal IReadOnlyList<Place> Places => _places;

    /// <summary>Starts from what the ribbon shows now. Automatic More groups become groups the user can edit.</summary>
    /// <param name="plan">The current plan.</param>
    /// <param name="layout">The layout the plan was made from.</param>
    /// <param name="hidden">Existing tools that are switched off or cannot run. They keep their places.</param>
    internal RibbonDraft(RibbonPlan plan, RibbonLayout? layout, IEnumerable<string> hidden)
    {
        _hidden = new HashSet<string>(hidden, StringComparer.Ordinal);
        _hiddenBefore = new HashSet<string>(_hidden, StringComparer.Ordinal);
        _places = [new Place(plan.Favorites.Label, RibbonPlaceKind.Favorites, WithHidden(plan, plan.Favorites, layout?.Favorites))];
        for (var index = 0; index < plan.Groups.Count; index++)
        {
            var group = plan.Groups[index];
            _places.Add(new Place(group.Label, group.Kind, WithHidden(plan, group, group.Automatic ? null : layout?.Groups[index].Tools), group.TakesNewTools));
        }
        // New tools keep going to More after it becomes a group of its own.
        if (!_places.Any(place => place.TakesNewTools) && plan.Groups.ToList().FindLastIndex(group => group.Automatic) is >= 0 and var last)
            _places[last + 1].TakesNewTools = true;
    }

    private IEnumerable<string> WithHidden(RibbonPlan plan, RibbonPlace place, IReadOnlyList<string>? stored)
    {
        if (stored is null) return place.Tools;
        var shown = new HashSet<string>(place.Tools, StringComparer.Ordinal);
        return stored.Where(name => name is not null && (shown.Contains(name) || _hidden.Contains(name) && plan.AssignedPlaceOf(name) == place))
            .Concat(place.Tools).Distinct(StringComparer.Ordinal).ToArray();
    }

    internal bool IsHidden(string name) => _hidden.Contains(name);

    /// <summary>The tools a place shows on the ribbon.</summary>
    internal IReadOnlyList<string> Shown(int place) => _places[place].Tools.Where(name => !_hidden.Contains(name)).ToArray();

    internal int Count(int place) => _places[place].Tools.Count(name => !_hidden.Contains(name));

    internal int Room(int place) => _places[place].Capacity - Count(place);

    /// <summary>Index of the place that holds the tool, or -1.</summary>
    internal int PlaceOf(string name) => _places.FindIndex(place => place.Tools.Contains(name));

    /// <summary>Returns why a group cannot use this name, in the interface language, or null.</summary>
    internal string? LabelRefusal(string label, int? place = null)
    {
        label = label.Trim();
        try { RibbonLayoutStore.ValidateLabel(label); }
        catch (ArgumentException exception) { return Loc.Message(exception.Message); }
        if (place is int own && IsLabelOf(_places[own], label)) return null;
        for (var index = 0; index < _places.Count; index++)
            if (index != place && (string.Equals(_places[index].Label, label, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(_places[index].DisplayLabel, label, StringComparison.OrdinalIgnoreCase)))
                return Loc.F("{0} already exists. Choose another name.", _places[index].DisplayLabel);
        return RibbonPlan.IsAutomaticLabel(label) ? Loc.F("Model MCP uses the name {0} for its own groups. Choose another name.", label) : null;
    }

    private static bool IsLabelOf(Place place, string label) => label == place.Label || label == place.DisplayLabel;

    internal int AddGroup(string label, RibbonPlaceKind kind)
    {
        if (_places.Count > RibbonPlan.MaxGroups) throw new InvalidOperationException(RibbonPlan.GroupLimitText);
        if (LabelRefusal(label) is string refusal) throw new ArgumentException(refusal);
        _places.Add(new Place(label.Trim(), kind, []));
        return _places.Count - 1;
    }

    internal void Rename(int group, string label)
    {
        RequireGroup(group);
        if (LabelRefusal(label, group) is string refusal) throw new ArgumentException(refusal);
        // An automatic label keeps its stored English form when the user leaves the shown one unchanged.
        if (!IsLabelOf(_places[group], label.Trim())) _places[group].Label = label.Trim();
    }

    internal void SetKind(int group, RibbonPlaceKind kind)
    {
        RequireGroup(group);
        _places[group].Kind = kind;
    }

    /// <summary>Only one group takes new tools.</summary>
    internal void SetTakesNewTools(int group, bool takes)
    {
        RequireGroup(group);
        foreach (var place in _places) place.TakesNewTools = false;
        _places[group].TakesNewTools = takes;
    }

    /// <summary>Deletes a group. Its tools move to <paramref name="target"/>, or leave the ribbon when it is null.</summary>
    internal void DeleteGroup(int group, int? target)
    {
        RequireGroup(group);
        if (target == group) throw new ArgumentException(Loc.T("Choose another group."));
        var shown = Shown(group);
        if (target is int place) MoveTo(shown, place);
        else foreach (var name in shown) _hidden.Add(name);
        _places.RemoveAt(group);
    }

    internal bool MoveGroup(int group, int direction)
    {
        RequireGroup(group);
        var destination = group + direction;
        if (destination < 1 || destination >= _places.Count) return false;
        (_places[group], _places[destination]) = (_places[destination], _places[group]);
        return true;
    }

    /// <summary>Puts tools at the end of a place and switches them on.</summary>
    internal void Add(IReadOnlyCollection<string> names, int place)
    {
        RequireRoom(names.Count(name => _hidden.Contains(name) || PlaceOf(name) != place), place);
        foreach (var name in names) _hidden.Remove(name);
        Put(names, place);
    }

    /// <summary>Puts tools at the end of a place. A tool that is switched off stays off.</summary>
    internal void MoveTo(IReadOnlyCollection<string> names, int place)
    {
        RequireRoom(names.Count(name => !_hidden.Contains(name) && PlaceOf(name) != place), place);
        Put(names, place);
    }

    /// <summary>Takes tools off the ribbon. They stay in the My tools list.</summary>
    internal void Remove(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            if (PlaceOf(name) is >= 0 and var place) _places[place].Tools.Remove(name);
            _hidden.Add(name);
        }
    }

    /// <summary>Moves a tool one button up or down in its place. Tools that are switched off are passed over.</summary>
    internal bool Move(string name, int direction)
    {
        if (PlaceOf(name) is not (>= 0 and var place)) return false;
        var tools = _places[place].Tools;
        var from = tools.IndexOf(name);
        var to = from + direction;
        while (to >= 0 && to < tools.Count && _hidden.Contains(tools[to])) to += direction;
        if (to < 0 || to >= tools.Count) return false;
        tools.RemoveAt(from);
        tools.Insert(to, name);
        return true;
    }

    internal RibbonLayout ToLayout() => new(_places[0].Tools.ToArray(),
        _places.Skip(1).Select(place => new RibbonGroupLayout(place.Label, place.Kind, place.Tools.ToArray(), place.TakesNewTools)).ToArray());

    /// <summary>New values for the on/off switches that this draft changed.</summary>
    internal IReadOnlyDictionary<string, bool> HiddenChanges() =>
        _hidden.Union(_hiddenBefore).Where(name => _hidden.Contains(name) != _hiddenBefore.Contains(name))
            .ToDictionary(name => name, name => _hidden.Contains(name), StringComparer.Ordinal);

    private void Put(IReadOnlyCollection<string> names, int place)
    {
        foreach (var name in names)
        {
            var current = PlaceOf(name);
            if (current == place) continue;
            if (current >= 0) _places[current].Tools.Remove(name);
            _places[place].Tools.Add(name);
        }
    }

    private void RequireRoom(int added, int place)
    {
        var room = Room(place);
        if (added <= room) return;
        var target = _places[place];
        throw new InvalidOperationException(room <= 0
            ? Loc.F("{0} is full ({1} / {1}).", target.DisplayLabel, target.Capacity)
            : Loc.N("{1} has room for {0} more tool.", "{1} has room for {0} more tools.", room, target.DisplayLabel));
    }

    private void RequireGroup(int group)
    {
        if (group < 1 || group >= _places.Count) throw new ArgumentOutOfRangeException(nameof(group));
    }
}
