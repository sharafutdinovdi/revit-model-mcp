using System.Globalization;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Policy;
using RevitModelMcp.Core.Updates;

namespace RevitModelMcp.Core.Control;

internal enum CodeConsentMode { Off, PolicyConfirm, Ask }
internal enum JobOrigin { Pipe, File, Http, Ribbon }

internal sealed record CodeConsentBinding(string Command, string Source, string Arguments, string Transaction,
    bool DryRun, int? MaxSeconds, string Target, string? Name = null, string? Revision = null,
    string? Definition = null, string? Inputs = null, bool Profile = false)
{
    internal string Fingerprint() => CodeSource.CodeHash(string.Concat(
        Field(Command), Field(Source), Field(Arguments), Field(Transaction), Field(DryRun ? "1" : "0"),
        Field(MaxSeconds?.ToString(CultureInfo.InvariantCulture)), Field(Target), Field(Name), Field(Revision),
        Field(Definition), Field(Inputs), Profile ? Field("profile") : ""));

    private static string Field(string? value) => value is null ? "-:" :
        value.Length.ToString(CultureInfo.InvariantCulture) + ":" + value;
}

internal sealed class CodeConsent(Func<DateTimeOffset>? clock = null)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    internal const int MaxPending = 5;
    internal const string WaitingMessage = "Approve this request in Revit on the workstation. Poll revit_jobs with this jobId; do not resubmit.";
    internal static string SwitchOff => Loc.Source("Running C# is off. Open Model MCP in Revit and turn on Code for this session.");
    internal static string ClickRequired => Loc.Source("Approval in Revit is required for this exact request.");
    private readonly object _sync = new();
    private readonly Dictionary<string, Approval> _approvals = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    internal static CodeConsentMode Mode(UpdateChannel channel, MachinePolicy policy, bool sessionEnabled)
    {
        if (policy.Unreadable || policy.CodeExecutionOff) return CodeConsentMode.Off;
        if (policy.ExecuteCode is not null || channel != UpdateChannel.Store) return CodeConsentMode.PolicyConfirm;
        return sessionEnabled ? CodeConsentMode.Ask : CodeConsentMode.Off;
    }

    internal static string? AskRefusal(string command, JobOrigin origin, bool batchWorker)
    {
        if (batchWorker || origin == JobOrigin.Http) return Loc.Source("This request requires approval in Revit and is unavailable over HTTP or in a batch worker.");
        return command == "process-models" ? Loc.Source("Process-models with code requires the administrator's ExecuteCode=confirm policy.") : null;
    }

    internal bool Approve(string jobId, string binding, DateTimeOffset deadline)
    {
        lock (_sync)
        {
            if (deadline <= _clock()) return false;
            return _approvals.TryAdd(jobId, new(binding, deadline));
        }
    }

    internal bool Consume(string jobId, string binding, CodeConsentMode mode, bool locked, bool cancelled, bool targetOpen)
    {
        lock (_sync)
        {
            if (!_approvals.Remove(jobId, out var approval)) return false;
            return mode == CodeConsentMode.Ask && !locked && !cancelled && targetOpen &&
                approval.Deadline > _clock() && string.Equals(approval.Binding, binding, StringComparison.Ordinal);
        }
    }

    internal bool Has(string jobId) { lock (_sync) return _approvals.ContainsKey(jobId); }
    internal void Forget(string jobId) { lock (_sync) _approvals.Remove(jobId); }
    internal void Clear() { lock (_sync) _approvals.Clear(); }
    private sealed record Approval(string Binding, DateTimeOffset Deadline);
}
