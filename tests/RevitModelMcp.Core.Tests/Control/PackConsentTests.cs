using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Policy;
using RevitModelMcp.Core.Updates;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class PackConsentTests
{
    [Test]
    [Arguments(true, "off", true, "Off")]
    [Arguments(true, "confirm", false, "PolicyConfirm")]
    [Arguments(true, "confirm", true, "PolicyConfirm")]
    [Arguments(true, null, false, "Off")]
    [Arguments(true, null, true, "Ask")]
    [Arguments(false, null, false, "PolicyConfirm")]
    [Arguments(false, null, true, "PolicyConfirm")]
    [Arguments(false, "off", true, "Off")]
    public async Task PolicyWinsOverDistributionAndSession(bool store, string? policy, bool enabled, string expected)
    {
        var channel = store ? UpdateChannel.Store : UpdateChannel.Release;
        var machine = policy is null ? MachinePolicy.Empty : MachinePolicy.Parse(new Dictionary<string, object> { ["ExecuteCode"] = policy });
        await Assert.That(CodeConsent.Mode(channel, machine, enabled).ToString()).IsEqualTo(expected);
        await Assert.That(CodeConsent.Mode(channel, MachinePolicy.FailClosed("untrusted source"), true)).IsEqualTo(CodeConsentMode.Off);
    }

    [Test]
    [Arguments("list-tools")]
    [Arguments("get-tool")]
    [Arguments("save-tool")]
    [Arguments("delete-tool")]
    public async Task StoreCatalogueFollowsSessionSwitchAndMachinePolicy(string command)
    {
        var off = MachinePolicy.Parse(new Dictionary<string, object> { ["ExecuteCode"] = "off" });
        var denied = MachinePolicy.Parse(new Dictionary<string, object> { ["ToolDeny"] = new[] { command } });
        await Assert.That(CodeConsent.Mode(UpdateChannel.Store, MachinePolicy.Empty, false)).IsEqualTo(CodeConsentMode.Off);
        await Assert.That(CodeConsent.Mode(UpdateChannel.Store, MachinePolicy.Empty, true)).IsEqualTo(CodeConsentMode.Ask);
        await Assert.That(MachinePolicy.Empty.Refusal(command)).IsNull();
        await Assert.That(CodeConsent.Mode(UpdateChannel.Store, off, true)).IsEqualTo(CodeConsentMode.Off);
        await Assert.That(off.Refusal(command)).IsNotNull();
        await Assert.That(denied.Refusal(command)).IsNotNull();
    }

    [Test]
    [Arguments("execute-code", "Pipe", false, false)]
    [Arguments("execute-code", "File", false, false)]
    [Arguments("run-tool", "File", false, false)]
    [Arguments("save-tool", "Pipe", false, false)]
    [Arguments("run-tool", "Ribbon", false, false)]
    [Arguments("run-tool", "Http", false, true)]
    [Arguments("save-tool", "File", true, true)]
    [Arguments("process-models", "Pipe", false, true)]
    public async Task AskOriginIsInternalAndRejectsUnattendedExecution(string command, string origin, bool worker, bool refused)
    {
        var request = ControlJobParser.Parse("""{"command":"ping","origin":"Ribbon","jobOrigin":"Ribbon"}""");
        await Assert.That(request.Kind).IsEqualTo(ControlJobKind.Ping);
        await Assert.That(CodeConsent.AskRefusal(command, (JobOrigin)Enum.Parse(typeof(JobOrigin), origin), worker) is not null).IsEqualTo(refused);
    }

    [Test]
    public async Task ManagedRunReleasesTheSlotAndResumesTheSameJob()
    {
        var scheduler = new JobScheduler();
        const string managed = "managed";
        const string read = "read";
        scheduler.Submit(managed, "owner", "Owner", PackBridgeRoutes.QueueFileRun, "{}");
        scheduler.Submit(read, "reader", "Reader", "ping", "{}");
        await Assert.That(scheduler.TakeNext()?.JobId).IsEqualTo(managed);
        scheduler.SuspendPackRun(managed);
        await Assert.That(scheduler.Status(managed)?.State).IsEqualTo(JobState.Running);
        await Assert.That(scheduler.TakeNext()?.JobId).IsEqualTo(read);
        await Assert.That(scheduler.Cancel(managed, "reader", true).Cancelled).IsFalse();
        await Assert.That(scheduler.Cancel(managed, "owner").Cancelled).IsTrue();
        scheduler.Complete(read, "{}", true);
        await Assert.That(scheduler.ResumePackRun(managed)).IsTrue();
        scheduler.MarkWaiting();
        await Assert.That(scheduler.TakeNext()?.JobId).IsEqualTo(managed);
        await Assert.That(scheduler.IsCancellationRequested(managed)).IsTrue();
        scheduler.Complete(managed, "{}", false);
        await Assert.That(scheduler.Status(managed)?.State).IsEqualTo(JobState.Cancelled);
    }

    [Test]
    [Arguments("lock")]
    [Arguments("cancel")]
    [Arguments("target")]
    [Arguments("mode")]
    [Arguments("binding")]
    [Arguments("expiry")]
    public async Task AChangedExecutionGateInvalidatesTheSingleUseGrant(string changed)
    {
        var now = DateTimeOffset.UtcNow;
        var consent = new CodeConsent(() => now);
        var deadline = now + CodeConsent.Lifetime;
        await Assert.That(consent.Approve("job", "binding", deadline)).IsTrue();
        if (changed == "expiry") now = deadline;
        await Assert.That(consent.Consume("job", changed == "binding" ? "different" : "binding",
            changed == "mode" ? CodeConsentMode.PolicyConfirm : CodeConsentMode.Ask,
            changed == "lock", changed == "cancel", changed != "target")).IsFalse();
        await Assert.That(consent.Consume("job", "binding", CodeConsentMode.Ask, false, false, true)).IsFalse();
    }

    [Test]
    public async Task ReadDryRunAndLegacyConfirmationCannotCreateNativePermission()
    {
        var binding = new CodeConsentBinding("run-tool", "return null;", "{}", "auto", true, null, "doc:test", "tool", "revision", "definition").Fingerprint();
        var legacy = new ToolSession();
        legacy.Confirm("tool", "revision");
        await Assert.That(legacy.RequiresConfirmation("tool", "revision", "read", true)).IsFalse();
        var token = new DocumentConfirmationTokens().Issue("run-tool", "doc:test", binding, "");
        var consent = new CodeConsent();
        await Assert.That(consent.Consume(token, binding, CodeConsentMode.Ask, false, false, true)).IsFalse();
        await Assert.That(consent.Consume("job", binding, CodeConsentMode.Ask, false, false, true)).IsFalse();
        await Assert.That(consent.Approve("job", binding, DateTimeOffset.UtcNow + CodeConsent.Lifetime)).IsTrue();
        await Assert.That(consent.Consume("other-job", binding, CodeConsentMode.Ask, false, false, true)).IsFalse();
        await Assert.That(consent.Consume("job", binding, CodeConsentMode.Ask, false, false, true)).IsTrue();
        await Assert.That(consent.Consume("job", binding, CodeConsentMode.Ask, false, false, true)).IsFalse();
    }

    [Test]
    public async Task SwitchOffInvalidatesEveryGrant()
    {
        var consent = new CodeConsent();
        var deadline = DateTimeOffset.UtcNow + CodeConsent.Lifetime;
        consent.Approve("preview", "one", deadline);
        consent.Approve("commit", "two", deadline);
        consent.Clear();
        await Assert.That(consent.Consume("preview", "one", CodeConsentMode.Ask, false, false, true)).IsFalse();
        await Assert.That(consent.Consume("commit", "two", CodeConsentMode.Ask, false, false, true)).IsFalse();
    }

    [Test]
    public async Task BindingCoversTheExactExecutionAndInputDigests()
    {
        var binding = new CodeConsentBinding("run-tool", "return null;", "{}", "auto", true, 2, "doc:test", "tool", "revision", "definition", "hash");
        var changed = new[]
        {
            binding with { Command = "execute-code" }, binding with { Source = "return 1;" }, binding with { Arguments = "{\"x\":1}" },
            binding with { Transaction = "group" }, binding with { DryRun = false }, binding with { MaxSeconds = 4 },
            binding with { Target = "doc:other" }, binding with { Name = "another" }, binding with { Revision = "updated" },
            binding with { Definition = "changed" }, binding with { Inputs = "other hash" }, binding with { Profile = true }
        };
        await Assert.That(changed.All(candidate => candidate.Fingerprint() != binding.Fingerprint())).IsTrue();
        // Approvals without profiling keep the fingerprint they had before profile was bound.
        await Assert.That(binding.Fingerprint()).IsEqualTo(CodeSource.CodeHash(
            "8:run-tool12:return null;2:{}4:auto1:11:28:doc:test4:tool8:revision10:definition4:hash"));
    }

    [Test]
    public async Task WaitingApprovalNeverTakesTheReadSlotAndHasABoundedQueue()
    {
        var scheduler = new JobScheduler();
        var jobs = Enumerable.Range(0, CodeConsent.MaxPending).Select(_ => NewId()).ToArray();
        foreach (var id in jobs)
            await Assert.That(Wait(scheduler, id).Job!.State).IsEqualTo(JobState.WaitingApproval);
        await Assert.That(Wait(scheduler, NewId()).Error).IsEqualTo("approval_queue_full");
        await Assert.That(scheduler.TakeNext()).IsNull();
        await Assert.That(scheduler.ActiveJobs().Count).IsEqualTo(5);
        var read = NewId();
        scheduler.Submit(read, "reader", "Reader", "ping", "{}");
        await Assert.That(scheduler.TakeNext()!.JobId).IsEqualTo(read);
        scheduler.Complete(read, "{}", true);
        await Assert.That(scheduler.Cancel(jobs[0], "another", true).Cancelled).IsFalse();
        await Assert.That(scheduler.Cancel(jobs[0], "client").State).IsEqualTo(JobState.Cancelled);
        await Assert.That(scheduler.Approve(jobs[0])).IsFalse();
        await Assert.That(scheduler.EndApproval(jobs[1], "denied_in_revit")).IsTrue();
        await Assert.That(scheduler.Approve(jobs[2])).IsTrue();
        await Assert.That(scheduler.TakeNext()!.JobId).IsEqualTo(jobs[2]);
        scheduler.Complete(jobs[2], "{}", true);
        var abandoned = scheduler.AbandonUnfinished("unknown", "queued");
        await Assert.That(abandoned.All(job => job.State == JobState.Abandoned && job.Result!.Contains("Nothing ran"))).IsTrue();
    }

    [Test]
    public async Task JournalRecoveryPreservesPendingVersusStartedAndCannotReapprove()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), NewId()));
        try
        {
            var pending = NewId();
            var started = NewId();
            var scheduler = new JobScheduler(resultDirectory: directory.FullName);
            Wait(scheduler, pending);
            Wait(scheduler, started);
            scheduler.Approve(started);
            scheduler.TakeNext();
            var recovered = new JobScheduler(resultDirectory: directory.FullName);
            await Assert.That(recovered.Status(pending)!.Result).Contains("Nothing ran");
            await Assert.That(recovered.Status(started)!.Result).Contains("outcome unknown");
            await Assert.That(recovered.Approve(pending)).IsFalse();
            await Assert.That(recovered.TakeNext()).IsNull();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    [Arguments("\u0000")]
    [Arguments("\u000B")]
    [Arguments("\u0085")]
    [Arguments("\u2028")]
    [Arguments("\u2029")]
    [Arguments("\u202E")]
    [Arguments("\u200B")]
    [Arguments("\U000E0001")]
    public async Task SourceFilterRejectsCharactersThatCanConcealCode(string injected)
    {
        var source = "// reviewed" + injected + "return 1;";
        var refused = false;
        try { CodeSource.ValidateDisplayText(source); }
        catch (InvalidDataException) { refused = true; }
        await Assert.That(refused).IsTrue();
        var parsed = ControlJobParser.Parse(ToolJson.Serialize(new ControlJobContract { Command = "execute-code", Code = source }));
        await Assert.That(parsed.Kind).IsEqualTo(ControlJobKind.Invalid);
    }

    [Test]
    public async Task SourceFilterPermitsOrdinaryUnicodeAndWhitespace()
    {
        CodeSource.ValidateDisplayText("\t// Révision 🔑\r\nreturn null;\n");
        await Assert.That(ControlJobParser.Parse("""{"command":"execute-code","code":"return null;"}""").Kind).IsEqualTo(ControlJobKind.Action);
    }

    private static string NewId() => Guid.NewGuid().ToString("N");
    private static JobSubmission Wait(JobScheduler scheduler, string jobId) =>
        scheduler.Submit(jobId, "client", "Client", "execute-code", "{}", false, "doc:test", JobOrigin.File, true);
}
