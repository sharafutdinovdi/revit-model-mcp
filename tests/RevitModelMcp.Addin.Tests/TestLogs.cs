using System.Reflection;
using RevitModelMcp.Activity;

namespace RevitModelMcp.Addin.Tests;

public static class TestLogs
{
    // The add-in takes its log folder once, so it is set before any test writes to the log of the user.
    [Before(HookType.Assembly)]
    public static void KeepUserLogs()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rmm-addin-tests", "logs");
        Directory.CreateDirectory(directory);
        var field = typeof(PluginLog).GetField("_directory", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingFieldException(nameof(PluginLog), "_directory");
        field.SetValue(null, directory);
        ActivityLog.SuppressFileWrites();
    }
}
