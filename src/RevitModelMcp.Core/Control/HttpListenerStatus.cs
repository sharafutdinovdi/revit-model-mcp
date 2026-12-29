using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Control;

public sealed class HttpListenerStatus
{
    public const string Disabled = "disabled", Listening = "listening", Failed = "failed";

    private HttpListenerStatus(string state, string? reason)
    {
        State = state;
        Reason = reason;
    }

    public string State { get; }
    public string? Reason { get; }
    public bool IsFailed => State == Failed;

    public static HttpListenerStatus DisabledBySettings() => new(Disabled, "HTTP is disabled in settings.");

    public static HttpListenerStatus DisabledByPolicy() => new(Disabled, "HTTP is disabled by organization policy.");

    /// <summary>The disabled status that names the cause: machine policy when it forces HttpEnabled off, else the settings.</summary>
    public static HttpListenerStatus ForDisabled(bool? policyHttpEnabled) =>
        policyHttpEnabled == false ? DisabledByPolicy() : DisabledBySettings();

    public static HttpListenerStatus Started() => new(Listening, null);

    /// <summary>Names the wrong setting. Only the add-in's own validation text is shown; other errors can contain file content or paths.</summary>
    public static HttpListenerStatus ConfigError(Exception exception) => new(Failed,
        $"HTTP settings could not be loaded or are invalid ({(exception is InvalidDataException ? exception.Message.TrimEnd('.') : exception.GetType().Name)}). Check settings.json and the REVIT_MCP_HTTP_* variables.");

    public static HttpListenerStatus FromStartFailure(int nativeErrorCode, string prefix) => new(Failed,
        nativeErrorCode switch
        {
            5 => $"Access denied for {prefix}. The URL reservation is missing: check netsh http show urlacl and add one with netsh http add urlacl.",
            32 or 183 => $"The port is already in use for {prefix}. Another Revit instance or program holds it; check netsh http show servicestate.",
            _ => $"The listener could not start for {prefix} (error {nativeErrorCode}). Check netsh http show urlacl and netsh http show servicestate."
        });

    public static HttpListenerStatus FromSelfProbe(int? statusCode, string? exceptionTypeName,
        string token, string? nonce, string? proof) => statusCode switch
        {
            401 when HealthProof.TryCompute(token, nonce, out var expectedProof) &&
                     string.Equals(proof, expectedProof, StringComparison.Ordinal) => Started(),
            401 => new(Failed, "The self-probe response did not prove the listener access key."),
            503 => new(Failed, "HTTP.sys answered 503 to a self-probe although the listener started. Another service may own this URL or the URL reservation is wrong: check netsh http show urlacl and netsh http show servicestate."),
            null => new(Failed, $"The self-probe did not complete ({exceptionTypeName})."),
            _ => new(Failed, $"The self-probe returned HTTP {statusCode}.")
        };
}

public sealed record ChannelRibbonStatus(string Pipe, string Http, string File)
{
    public bool IsAvailable => Pipe == HttpListenerStatus.Listening || Http == HttpListenerStatus.Listening ||
                               File == HttpListenerStatus.Listening;

    public string Description =>
        Loc.F("Local connection: {0}. HTTP connection: {1}. File connection: {2}.", StateText(Pipe), StateText(Http), StateText(File));

    public static ChannelRibbonStatus Derive(bool pipeListening, HttpListenerStatus http, bool fileEnabled) =>
        new(pipeListening ? HttpListenerStatus.Listening : HttpListenerStatus.Failed, http.State,
            fileEnabled ? HttpListenerStatus.Listening : HttpListenerStatus.Failed);

    private static string StateText(string state) => state switch
    {
        HttpListenerStatus.Listening => Loc.T("listening", "channel state"),
        HttpListenerStatus.Failed => Loc.T("failed", "channel state"),
        HttpListenerStatus.Disabled => Loc.T("disabled", "channel state"),
        _ => state
    };
}
