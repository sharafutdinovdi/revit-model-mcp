using System.Runtime.InteropServices;

namespace RevitModelMcp.Core.Connect;

/// <summary>Retries a clipboard write that fails while another process briefly holds the clipboard open.</summary>
public static class ClipboardRetry
{
    public const int DefaultAttempts = 4;
    public static readonly TimeSpan DefaultDelay = TimeSpan.FromMilliseconds(40);

    public static bool TrySet(Action<string> set, string text, int attempts = DefaultAttempts, TimeSpan? delay = null, Action<TimeSpan>? sleep = null)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempts, 1);
        var wait = delay ?? DefaultDelay;
        var pause = sleep ?? Thread.Sleep;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                set(text);
                return true;
            }
            catch (ExternalException)
            {
                if (attempt < attempts) pause(wait);
            }
        }
        return false;
    }
}
