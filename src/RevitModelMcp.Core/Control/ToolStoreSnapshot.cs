using System.Runtime.ExceptionServices;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.Core.Control;

internal sealed record SavedTool(ToolDefinition Definition, ToolPresentation Presentation);

/// <summary>One read of the tool store under a single lock, shared by every view that one user action refreshes.</summary>
internal sealed class ToolStoreSnapshot
{
    private readonly Dictionary<string, SavedTool> _saved = new(StringComparer.Ordinal);
    private readonly PackCatalogEntry[] _packs = [];
    private readonly ExceptionDispatchInfo? _packError;

    internal IReadOnlyList<ToolDefinition> Tools { get; } = [];
    internal IReadOnlyList<(InvalidTool Tool, ToolPresentation Presentation)> Invalid { get; } = [];

    internal SavedRibbonLayout Layout { get; }

    /// <summary>Throws the original error when the pack catalogue could not be read.</summary>
    internal PackCatalogEntry[] Packs
    {
        get
        {
            _packError?.Throw();
            return _packs;
        }
    }

    internal SavedTool this[string name] => _saved[name];

    internal bool TryGet(string name, out SavedTool? tool) => _saved.TryGetValue(name, out tool);

    /// <summary>Reads packs, saved tools, presentations and the ribbon layout. A damaged pack catalogue does not hide the saved tools.</summary>
    internal static ToolStoreSnapshot Read(ToolStore store)
    {
        using var storeLock = store.AcquireStoreLock();
        return new ToolStoreSnapshot(store);
    }

    /// <summary>Returns null at once when another process holds the store, so the Revit thread never waits for it.</summary>
    internal static ToolStoreSnapshot? TryRead(ToolStore store)
    {
        using var storeLock = store.TryAcquireStoreLock();
        return storeLock is null ? null : new ToolStoreSnapshot(store);
    }

    private ToolStoreSnapshot(ToolStore store)
    {
        try { _packs = new PackStore(store).Catalogue(_saved); }
        catch (Exception exception) { _packError = ExceptionDispatchInfo.Capture(exception); }
        // Pack members were already read and verified under this lock.
        Tools = store.List(out var invalid, _saved);
        var presentations = new ToolPresentationStore(store.PresentationDirectory);
        foreach (var tool in Tools)
            if (!_saved.ContainsKey(tool.Name))
                _saved.Add(tool.Name, new SavedTool(tool, presentations.Get(tool.Name, Title(tool.Parameters))));
        Invalid = invalid.Select(tool => (tool, InvalidPresentation(presentations, tool.Name))).ToArray();
        Layout = new RibbonLayoutStore(store).Load();
    }

    private static string? Title(string parameters)
    {
        try { return ToolArguments.Title(parameters); }
        catch (ArgumentException) { return null; }
    }

    private static ToolPresentation InvalidPresentation(ToolPresentationStore presentations, string name)
    {
        try { return presentations.Get(name, null); }
        catch (ArgumentException) { return new ToolPresentation { Label = name }; }
    }
}
