using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RevitModelMcp.Catalogue;

/// <summary>One line of the My tools list. <see cref="Build"/> runs only when the line scrolls into view.</summary>
internal sealed record CatalogueEntry(string Key, Func<FrameworkElement> Build, bool IsRow = false);

/// <summary>A virtualized list whose lines are built on demand, so opening it does not depend on the number of tools.</summary>
public sealed class CatalogueList : ItemsControl
{
    private List<CatalogueEntry> _entries = [];

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this, AutomationControlType.List);

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item) =>
        ((ContentPresenter)element).Content = ((CatalogueEntry)item).Build();

    protected override void ClearContainerForItemOverride(DependencyObject element, object item) =>
        ((ContentPresenter)element).Content = null;

    /// <summary>Shows new lines and keeps the keyboard focus on the same control, or moves it to the line <paramref name="focus"/>.</summary>
    internal void Update(List<CatalogueEntry> entries, string? focus = null)
    {
        var focused = IsKeyboardFocusWithin && Keyboard.FocusedElement is DependencyObject element ? AutomationProperties.GetAutomationId(element) : null;
        var sameLines = entries.Count == _entries.Count && ItemsSource is not null;
        for (var index = 0; sameLines && index < entries.Count; index++) sameLines = entries[index].Key == _entries[index].Key;
        if (sameLines)
        {
            // The generator keeps the first entry of each line, so later builds go through the shared list.
            for (var index = 0; index < entries.Count; index++) _entries[index] = entries[index];
            for (var index = 0; index < entries.Count; index++) Rebuild(index);
        }
        else
        {
            _entries = entries;
            ItemsSource = Enumerable.Range(0, entries.Count).Select(index => new CatalogueEntry(entries[index].Key, () => _entries[index].Build())).ToArray();
        }
        if (focus is not null) Focus(focus);
        else if (!string.IsNullOrEmpty(focused))
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => (Find(this, focused!) as IInputElement)?.Focus());
    }

    /// <summary>Draws one line again when it is in view.</summary>
    internal void Rebuild(string key)
    {
        var index = _entries.FindIndex(entry => entry.Key == key);
        if (index < 0 || ItemContainerGenerator.ContainerFromIndex(index) is not ContentPresenter container) return;
        var focused = container.IsKeyboardFocusWithin && Keyboard.FocusedElement is DependencyObject element ? AutomationProperties.GetAutomationId(element) : null;
        Rebuild(index);
        if (!string.IsNullOrEmpty(focused))
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => (Find(container, focused!) as IInputElement)?.Focus());
    }

    private void Rebuild(int index)
    {
        if (ItemContainerGenerator.ContainerFromIndex(index) is ContentPresenter container) container.Content = _entries[index].Build();
    }

    /// <summary>Moves the focus to the next tool row and passes over section headings.</summary>
    internal void FocusNext(string key, int direction)
    {
        for (var index = _entries.FindIndex(entry => entry.Key == key) + direction; index >= 0 && index < _entries.Count; index += direction)
            if (_entries[index].IsRow)
            {
                Focus(_entries[index].Key);
                return;
            }
    }

    private void Focus(string key)
    {
        var index = _entries.FindIndex(entry => entry.Key == key);
        if (index < 0) return;
        UpdateLayout();
        if (FindPanel(this) is { } panel) panel.BringIndexIntoViewPublic(index);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (ItemContainerGenerator.ContainerFromIndex(index) is { } container) (Find(container, key) as IInputElement)?.Focus();
        });
    }

    private static VirtualizingPanel? FindPanel(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if ((child as VirtualizingPanel ?? FindPanel(child)) is { } panel) return panel;
        }
        return null;
    }

    private static DependencyObject? Find(DependencyObject parent, string automationId)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (AutomationProperties.GetAutomationId(child) == automationId) return child;
            if (Find(child, automationId) is { } found) return found;
        }
        return null;
    }

    internal sealed class Peer(FrameworkElement owner, AutomationControlType type) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => type;
        protected override string GetClassNameCore() => Owner.GetType().Name;
        protected override bool IsControlElementCore() => true;
        protected override bool IsContentElementCore() => true;
    }
}

/// <summary>A tool row that takes the keyboard focus as one stop before its own buttons.</summary>
public sealed class CatalogueRow : ContentControl
{
    protected override AutomationPeer OnCreateAutomationPeer() => new CatalogueList.Peer(this, AutomationControlType.ListItem);
}
