using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using WpfVisibility = System.Windows.Visibility;

namespace RevitModelMcp.Connect;

/// <summary>Copies a text and, when the clipboard is busy, shows it selected so that it can be copied by hand.</summary>
internal sealed class CopyFallback : StackPanel
{
    private readonly string _text;
    private readonly TextBox _box;
    private bool _copying;

    internal CopyFallback(string text)
    {
        _text = text;
        _box = ReadOnlyBox(text, ConnectText.TextToCopy);
        Visibility = WpfVisibility.Collapsed;
        var message = new TextBlock { Text = ConnectText.CopyFailed, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
        message.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        Children.Add(message);
        Children.Add(_box);
    }

    /// <summary>Copies the text. The focus moves to the fallback only when it is still on the pressed button.</summary>
    internal async Task<bool> CopyAsync(Button button)
    {
        if (_copying) return false;
        _copying = true;
        var copied = await SetClipboardAsync(_text);
        _copying = false;
        Visibility = copied ? WpfVisibility.Collapsed : WpfVisibility.Visible;
        if (copied || !button.IsKeyboardFocused) return copied;
        _box.Focus();
        _box.SelectAll();
        return false;
    }

    /// <summary>A read-only box for text the user may want to select.</summary>
    internal static TextBox ReadOnlyBox(string text, string name)
    {
        var box = new TextBox { Text = text, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        box.SetResourceReference(System.Windows.Controls.Control.FontFamilyProperty, "MonoFont");
        AutomationProperties.SetName(box, name);
        return box;
    }

    /// <summary>Copies on its own STA thread because WPF blocks the calling thread for seconds while the clipboard is busy.</summary>
    private static Task<bool> SetClipboardAsync(string text)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Clipboard.SetText(text);
                completion.SetResult(true);
            }
            catch (Exception exception)
            {
                // An exception that leaves this thread would end the Revit process.
                PluginLog.Warn($"Connect AI app: copy failed. {exception.GetType().Name}.");
                completion.SetResult(false);
            }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}
