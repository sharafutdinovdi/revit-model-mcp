namespace RevitModelMcp.Core.Tools;

internal readonly record struct PackRibbonMember(string PackId, string OriginalName);

internal sealed class PackRibbonPlan
{
    internal const int PackCapacity = 99;
    internal const int CommandCapacity = 240;
    private readonly Dictionary<PackRibbonMember, int> _slots = new();

    internal enum Placement { Large, Compact, Overflow }

    internal const int CompactCapacity = 6;

    internal static Placement Position(int count, bool compact = false) =>
        compact ? count > CompactCapacity ? Placement.Overflow : Placement.Compact
        : count > 3 ? Placement.Overflow : Placement.Large;

    internal static bool FitsPermanently(int installed, bool addsPack) => installed + (addsPack ? 1 : 0) <= PackCapacity;

    internal static bool IsManaged(PackReviewMember member) => member.Disposition == "managed" && !member.LocallyModified;

    internal static bool IsVisible(PackReviewMember member, bool hidden) => IsManaged(member) && !hidden;

    internal int? Reserve(PackRibbonMember member)
    {
        if (_slots.TryGetValue(member, out var slot)) return slot;
        if (_slots.Count >= CommandCapacity) return null;
        slot = _slots.Count;
        _slots.Add(member, slot);
        return slot;
    }

    internal static bool CanRun(PackRibbonBinding binding, PackRibbonMember member, string name, string revision, string transaction) =>
        binding.Member == member && binding.Name == name && binding.Revision == revision && binding.Transaction == transaction;
}

internal sealed record PackRibbonBinding(PackRibbonMember Member, string Name, string Revision, string Transaction);
