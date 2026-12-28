using System.Diagnostics;
using System.IO;
using RevitModelMcp.Core.Diagnostics;
using RevitModelMcp.Core.Models;

namespace RevitModelMcp;

/// <summary>The add-in log. Paths are redacted here, so a caller passes its text as it is.</summary>
internal static class PluginLog
{
    /// <summary>Set to 1 in the Revit environment to write debug lines and stack traces.</summary>
    private const string DebugVariable = "REVIT_MCP_DEBUG_LOG";

    private const int MaximumSkippedLines = 20;
    private const int ShutdownWaitMilliseconds = 200;
    private static readonly LogFileWriter Writer = new(ResolveLogDirectory,
        () => Policy.PolicyProvider.Current.LogRetentionDays, @"Local\RevitModelMcp.Log");
    private static readonly bool DebugEnabled = Environment.GetEnvironmentVariable(DebugVariable) == "1";
    private static string _prefix = LogLine.Prefix(null, Process.GetCurrentProcess().Id);
    private static volatile string? _directory;

    public static bool RedactsPaths => Environment.GetEnvironmentVariable("REVIT_MCP_REDACT_PATHS") == "1";

    public static void Start(string revitVersion, string addinVersion)
    {
        _prefix = LogLine.Prefix(revitVersion, Process.GetCurrentProcess().Id);
        _ = Task.Run(Writer.DeleteExpiredFiles);
        Info($"Model MCP {addinVersion.Split('+')[0]} is starting in Revit {revitVersion}.");
        if (DebugEnabled) Info($"Debug lines are on ({DebugVariable}=1).");
    }

    public static void Info(string message) => Write("INF", message, null);

    public static void Warn(string message) => Write("WRN", message, null);

    public static void Warn(string message, Exception exception) => Write("WRN", message, exception);

    public static void Error(string message, Exception exception) => Write("ERR", message, exception);

    public static void Debug(string message, Exception? exception = null)
    {
        if (DebugEnabled) Write("DBG", message, exception);
    }

    /// <summary>Writes the one result line of a request.</summary>
    public static void RequestFinished(RequestRun run, RequestResult result)
    {
        var (isProblem, text) = RequestLog.Finished(run, result);
        Write(isProblem ? "WRN" : "INF", text, null);
    }

    /// <summary>Writes an error of one request. A refusal by Revit or by a check is not a defect: its reason is in the result line.</summary>
    public static void RequestError(string? requestId, string command, Exception exception)
    {
        if (exception is ArgumentException or InvalidOperationException or OperationCanceledException or IOException
            or UnauthorizedAccessException or Autodesk.Revit.Exceptions.ApplicationException)
            Debug(RequestLog.About(requestId, $"{command} failed."), exception);
        else
            Error(RequestLog.UnexpectedError(requestId, command), exception);
    }

    public static void Skipped(string what, Exception exception)
    {
        var diagnostics = SkippedReadDiagnostics.Current;
        diagnostics?.Add(what, exception);
        var count = diagnostics?.Count ?? 0;
        if (count <= MaximumSkippedLines) Debug($"Skipped {what}.", exception);
        else if (count == MaximumSkippedLines + 1) Debug("More items were skipped. The answer has the count.");
    }

    public static void Shutdown()
    {
        Info("Model MCP stopped.");
        // The folder can be on a network share that does not answer, so Revit waits only a short time.
        Task.Run(() => Writer.TryFlush(ShutdownWaitMilliseconds)).Wait(ShutdownWaitMilliseconds);
    }

    private static void Write(string level, string message, Exception? exception)
    {
        try
        {
            var time = DateTimeOffset.Now;
            var redact = RedactsPaths;
            var line = LogLine.Format(time, level, _prefix,
                exception is null ? message : $"{message} {LogLine.Reason(exception)}", redact);
            if (exception is not null && DebugEnabled && level != "DBG")
                line += Environment.NewLine + LogLine.FormatDetails(time, _prefix, exception, redact);
            Writer.Write(line);
        }
        catch
        {
            // Diagnostic failures must not escape into Revit or interrupt the main response.
        }
    }

    private static string ResolveLogDirectory()
    {
        if (_directory is { } known) return known;
        string directory;
        try
        {
            directory = Policy.PolicyProvider.Current.LogDir ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "RevitModelMcp",
                "Logs");
            Directory.CreateDirectory(directory);
        }
        catch
        {
            // The fallback preserves diagnostics when Documents is temporarily unavailable.
            directory = Path.Combine(Path.GetTempPath(), "RevitModelMcp", "Logs");
            Directory.CreateDirectory(directory);
        }
        _directory = directory;
        return directory;
    }
}
