using System.Diagnostics;
using System.Text.Json;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class JobSchedulerTests
{
    [Test]
    [Arguments(false, "accepted")]
    [Arguments(true, "waiting_approval")]
    public async Task PackSubmissionPersistsCallerWithPendingState(bool waitingApproval, string state)
    {
        var directory = NewTempDirectory();
        try
        {
            var jobId = NewId();
            var scheduler = new JobScheduler(resultDirectory: directory);
            scheduler.Submit(jobId, "owner", "Owner", PackBridgeRoutes.Apply, "{}", false, null, JobOrigin.File, waitingApproval, "correlation");
            var path = Path.Combine(directory, $"{jobId}.json");
            using var pending = JsonDocument.Parse(File.ReadAllText(path));
            await Assert.That(pending.RootElement.GetProperty("data").GetString()).IsEqualTo(state);
            await Assert.That(pending.RootElement.GetProperty("client").GetProperty("id").GetString()).IsEqualTo("owner");
            await Assert.That(pending.RootElement.GetProperty("correlationId").GetString()).IsEqualTo("correlation");
            await Assert.That(pending.RootElement.GetProperty("responder").GetProperty("processId").GetInt32()).IsEqualTo(Environment.ProcessId);
            if (!waitingApproval) return;

            var restarted = new JobScheduler(resultDirectory: directory);
            using var recovered = JsonDocument.Parse(restarted.Status(jobId)!.Result!);
            await Assert.That(recovered.RootElement.GetProperty("error").GetString()).IsEqualTo("abandoned");
            await Assert.That(recovered.RootElement.GetProperty("client").GetProperty("id").GetString()).IsEqualTo("owner");

            scheduler.AbandonUnfinished("running", "queued");
            using var stopped = JsonDocument.Parse(File.ReadAllText(path));
            await Assert.That(stopped.RootElement.GetProperty("error").GetString()).IsEqualTo("abandoned");
            await Assert.That(stopped.RootElement.GetProperty("client").GetProperty("id").GetString()).IsEqualTo("owner");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task RecentJobsIncludesJournalWithUnknownOutcomeWithoutReexecuting()
    {
        var directory = NewTempDirectory();
        try
        {
            var jobId = NewId();
            var scheduler = new JobScheduler(resultDirectory: directory);
            scheduler.Submit(jobId, "client", "Client", "delete", "{}", targetDocument: "Model A");
            File.Delete(Path.Combine(directory, $"{jobId}.json"));
            var restarted = new JobScheduler(resultDirectory: directory);
            var recent = restarted.RecentJobs();
            await Assert.That(recent.Single().JobId).IsEqualTo(jobId);
            await Assert.That(recent.Single().State).IsEqualTo(JobState.Abandoned);
            await Assert.That(recent.Single().TargetDocument).IsEqualTo("Model A");
            await Assert.That(recent.Single().CompletedUtc).IsNull();
            await Assert.That(restarted.Submit(jobId, "client", "Client", "delete", "{}", retry: true).Job!.Result).Contains("outcome unknown");
            await Assert.That(restarted.TakeNext()).IsNull();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task RecentJobsRestoresCompletedActionsWithDocumentAndFinishedTime()
    {
        var directory = NewTempDirectory();
        try
        {
            var now = new DateTimeOffset(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);
            var scheduler = new JobScheduler(() => now, resultDirectory: directory);
            var firstId = NewId();
            var secondId = NewId();
            scheduler.Submit(firstId, "client", "Client", "delete", "{}", targetDocument: "Model A");
            scheduler.TakeNext();
            scheduler.Complete(firstId, """{"success":true}""", true);
            File.SetLastWriteTimeUtc(Path.Combine(directory, $"{firstId}.json"), now.UtcDateTime);
            now += TimeSpan.FromMinutes(1);
            scheduler.Submit(secondId, "client", "Client", "move", "{}", targetDocument: "Model B");
            scheduler.TakeNext();
            scheduler.Complete(secondId, """{"success":false}""", false);
            File.SetLastWriteTimeUtc(Path.Combine(directory, $"{secondId}.json"), now.UtcDateTime);
            var restarted = new JobScheduler(() => now, resultDirectory: directory);
            var recent = restarted.RecentJobs();
            await Assert.That(recent.Count).IsEqualTo(2);
            await Assert.That(recent[0].JobId).IsEqualTo(secondId);
            await Assert.That(recent[0].Command).IsEqualTo("move");
            await Assert.That(recent[0].TargetDocument).IsEqualTo("Model B");
            await Assert.That(recent[0].State).IsEqualTo(JobState.Failed);
            await Assert.That(recent[0].CompletedUtc).IsEqualTo(now);
            await Assert.That(recent[1].JobId).IsEqualTo(firstId);
            await Assert.That(recent[1].State).IsEqualTo(JobState.Done);
            await Assert.That(restarted.TakeNext()).IsNull();
            now += TimeSpan.FromHours(25);
            await Assert.That(restarted.RecentJobs().Count).IsEqualTo(0);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task RecentJobsIsBoundedAndIncludesActiveJobsNewestFirst()
    {
        var now = DateTimeOffset.UtcNow;
        var scheduler = new JobScheduler(() => now);
        for (var index = 0; index < 105; index++)
        {
            var jobId = NewId();
            scheduler.Submit(jobId, "client", "Client", "delete", "{}");
            scheduler.TakeNext();
            scheduler.Complete(jobId, """{"success":true}""", true);
            now += TimeSpan.FromSeconds(1);
        }
        var pendingId = NewId();
        scheduler.Submit(pendingId, "client", "Client", "delete", "{}");
        var recent = scheduler.RecentJobs();
        await Assert.That(recent.Count).IsEqualTo(100);
        await Assert.That(recent[0].JobId).IsEqualTo(pendingId);
        await Assert.That(recent[0].State).IsEqualTo(JobState.Queued);
        await Assert.That(recent[0].CompletedUtc).IsNull();
        await Assert.That(recent.Skip(1).All(job => job.State == JobState.Done)).IsTrue();
    }

    [Test]
    public async Task DuplicateActionReturnsOriginalStateAndReceiptWithoutQueueing()
    {
        var scheduler = new JobScheduler();
        var jobId = NewId();
        scheduler.Submit(jobId, "first", "First", "delete", "{}");
        await Assert.That(scheduler.Submit(jobId, "first", "First", "delete", "{}").Job!.Position).IsEqualTo(1);
        scheduler.TakeNext();
        await Assert.That(scheduler.Submit(jobId, "first", "First", "delete", "{}").Job!.State).IsEqualTo(JobState.Running);
        const string receipt = """{"success":true,"data":{"changedElementIds":[42]},"responder":{"processId":12}}""";
        scheduler.Complete(jobId, receipt, true);
        var duplicate = scheduler.Submit(jobId, "first", "First", "delete", "{}");
        await Assert.That(duplicate.Job!.Result).IsEqualTo(receipt);
        await Assert.That(scheduler.TakeNext()).IsNull();
        await Assert.That(scheduler.Submit(jobId, "first", "First", "delete", "{\"ids\":[2]}").Error).IsEqualTo("payload_mismatch");
        await Assert.That(scheduler.Submit(jobId, "first", "First", "move", "{}").Error).IsEqualTo("payload_mismatch");
    }

    [Test]
    public async Task JournalRecoversReceiptAndRejectsChangedPayloadAfterRestart()
    {
        var directory = NewTempDirectory();
        try
        {
            var jobId = NewId();
            var scheduler = new JobScheduler(resultDirectory: directory);
            scheduler.Submit(jobId, "first", "First", "delete", "{}");
            scheduler.TakeNext();
            const string receipt = """{"success":true,"data":{"changedElementIds":[42]},"responder":{"processId":12}}""";
            scheduler.Complete(jobId, receipt, true);
            var restored = new JobScheduler(resultDirectory: directory);
            await Assert.That(restored.Status(jobId)!.Result).IsEqualTo(receipt);
            await Assert.That(restored.Submit(jobId, "first", "First", "delete", "{}").Job!.Result).IsEqualTo(receipt);
            await Assert.That(restored.Submit(jobId, "first", "First", "delete", "{\"ids\":[2]}").Error).IsEqualTo("payload_mismatch");
            await Assert.That(restored.TakeNext()).IsNull();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    [Arguments("execute-code", false)]
    [Arguments("execute-code", true)]
    [Arguments("run-tool", false)]
    [Arguments("run-tool", true)]
    public async Task JournalRestoresCompletedContentTruncation(string command, bool truncateLog)
    {
        var directory = NewTempDirectory();
        try
        {
            var jobId = NewId();
            var scheduler = new JobScheduler(resultDirectory: directory);
            scheduler.Submit(jobId, "client", "Client", command, "{}");
            scheduler.TakeNext();
            var data = new ActionResultData();
            if (truncateLog)
            {
                var log = new ScriptLog();
                for (var index = 0; index < 2001; index++) log.Add($"line {index}");
                log.ApplyTo(data);
            }
            else
            {
                var limited = CodeResultLimiter.Limit(Enumerable.Range(0, 6000), value => value);
                data.ReturnValue = limited.Value;
                data.ResultCompleteness = limited;
            }
            var response = CommandResponse<ActionResultData>.Ok(command, data, 5);
            var receipt = CommandResponseJsonSerializer.Serialize(response);
            await Assert.That(response.Partial).IsTrue();
            scheduler.Complete(jobId, receipt, true);
            var restored = new JobScheduler(resultDirectory: directory);
            await Assert.That(restored.Status(jobId)!.State).IsEqualTo(JobState.Done);
            await Assert.That(restored.Status(jobId)!.Result).IsEqualTo(receipt);
            await Assert.That(restored.Submit(jobId, "client", "Client", command, "{}", retry: true).Job!.Result).IsEqualTo(receipt);
            await Assert.That(restored.TakeNext()).IsNull();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    [Arguments("""{"success":true,"partial":true,"data":{"value":1}""")]
    [Arguments("""{"success":true,"partial":true} trailing }""")]
    [Arguments("""{"success":false,"partial":true,"data":"accepted","message":"Command accepted and running."}""")]
    public async Task JournalDoesNotRestoreIncompleteOrProgressResultAsCompleted(string receipt)
    {
        var directory = NewTempDirectory();
        try
        {
            var jobId = NewId();
            var scheduler = new JobScheduler(resultDirectory: directory);
            scheduler.Submit(jobId, "client", "Client", "execute-code", "{}");
            File.WriteAllText(Path.Combine(directory, $"{jobId}.json"), receipt);
            var restored = new JobScheduler(resultDirectory: directory);
            await Assert.That(restored.Status(jobId)!.State).IsEqualTo(JobState.Abandoned);
            await Assert.That(restored.Status(jobId)!.Result).Contains("outcome unknown");
            await Assert.That(restored.TakeNext()).IsNull();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task UnfinishedJournalNeverRequeuesAfterRestart()
    {
        var directory = NewTempDirectory();
        try
        {
            var jobId = NewId();
            var scheduler = new JobScheduler(resultDirectory: directory);
            scheduler.Submit(jobId, "first", "First", "delete", "{}");
            scheduler.TakeNext();
            var restored = new JobScheduler(resultDirectory: directory);
            var duplicate = restored.Submit(jobId, "first", "First", "delete", "{}");
            await Assert.That(duplicate.Job!.State).IsEqualTo(JobState.Abandoned);
            await Assert.That(duplicate.Job.Result).Contains("outcome unknown");
            await Assert.That(restored.TakeNext()).IsNull();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task ExpiredJournalRefusesResubmissionAfterRestart()
    {
        var directory = NewTempDirectory();
        try
        {
            var jobId = NewId();
            var scheduler = new JobScheduler(resultDirectory: directory);
            scheduler.Submit(jobId, "first", "First", "delete", "{}");
            scheduler.TakeNext();
            scheduler.Complete(jobId, "{\"success\":true}", true);
            var restored = new JobScheduler(clock: () => DateTimeOffset.UtcNow.AddHours(25), resultDirectory: directory);
            await Assert.That(restored.Status(jobId)).IsNull();
            await Assert.That(restored.Submit(jobId, "first", "First", "delete", "{}").Error).IsEqualTo("expired");
            await Assert.That(restored.TakeNext()).IsNull();
            await Assert.That(File.Exists(Path.Combine(directory, $"{jobId}.journal"))).IsFalse();
            await Assert.That(File.Exists(Path.Combine(directory, $"{jobId}.json"))).IsFalse();
            var restarted = new JobScheduler(resultDirectory: directory);
            await Assert.That(restarted.Submit(jobId, "first", "First", "delete", "{}", retry: true).Error).IsEqualTo("outcome_unknown");
            await Assert.That(restarted.TakeNext()).IsNull();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task RetryReturnsKnownReceiptButNeverQueuesUnknownAction()
    {
        var scheduler = new JobScheduler();
        var jobId = NewId();
        await Assert.That(scheduler.Submit(jobId, "client", "Client", "delete", """{"attempt":"initial"}""").Error).IsNull();
        scheduler.TakeNext();
        scheduler.Complete(jobId, """{"success":true}""", true);
        var retry = scheduler.Submit(jobId, "client", "Client", "delete", """{"attempt":"retry"}""", retry: true);
        await Assert.That(retry.Job!.State).IsEqualTo(JobState.Done);
        await Assert.That(scheduler.Submit(NewId(), "client", "Client", "delete", "{}", retry: true).Error).IsEqualTo("outcome_unknown");
        await Assert.That(scheduler.TakeNext()).IsNull();
        await Assert.That(ControlJobParser.Parse("""{"command":"delete","attempt":"retry"}""").Retry).IsTrue();
        await Assert.That(ControlJobParser.Parse("""{"command":"delete"}""").Retry).IsFalse();
    }

    [Test]
    public async Task CleanupRemovesUnloadedAndOrphanedJournals()
    {
        var directory = NewTempDirectory();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var completedId = NewId();
            var orphanedId = NewId();
            var recentId = NewId();
            foreach (var jobId in new[] { completedId, orphanedId, recentId })
            {
                File.WriteAllText(Path.Combine(directory, $"{jobId}.journal"), "delete\nfingerprint");
                File.SetLastWriteTimeUtc(Path.Combine(directory, $"{jobId}.journal"), now.UtcDateTime.AddHours(-25));
                File.WriteAllText(Path.Combine(directory, $"{jobId}.cancel"), "");
            }
            File.WriteAllText(Path.Combine(directory, $"{completedId}.json"), """{"success":true}""");
            File.SetLastWriteTimeUtc(Path.Combine(directory, $"{completedId}.json"), now.UtcDateTime.AddHours(-25));
            File.WriteAllText(Path.Combine(directory, $"{recentId}.json"), """{"success":true}""");
            var scheduler = new JobScheduler(() => now, resultDirectory: directory);
            scheduler.ActiveJobs();
            foreach (var jobId in new[] { completedId, orphanedId })
                foreach (var extension in new[] { "json", "cancel", "journal" })
                    await Assert.That(File.Exists(Path.Combine(directory, $"{jobId}.{extension}"))).IsFalse();
            await Assert.That(File.Exists(Path.Combine(directory, $"{recentId}.journal"))).IsTrue();
            await Assert.That(scheduler.Submit(completedId, "client", "Client", "delete", "{}", retry: true).Error).IsEqualTo("outcome_unknown");
            await Assert.That(scheduler.TakeNext()).IsNull();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task BudgetRemovalDeletesJournalAndCancellationFile()
    {
        var directory = NewTempDirectory();
        try
        {
            var jobId = NewId();
            var scheduler = new JobScheduler(resultDirectory: directory);
            scheduler.Submit(jobId, "client", "Client", "delete", "{}");
            scheduler.TakeNext();
            scheduler.Complete(jobId, """{"success":true}""", true);
            File.WriteAllText(Path.Combine(directory, $"{jobId}.cancel"), "");
            var secondId = NewId();
            scheduler.Submit(secondId, "client", "Client", "delete", "{}");
            scheduler.TakeNext();
            scheduler.Complete(secondId, """{"success":true}""", true);
            scheduler.SetBudget(1, long.MaxValue);
            foreach (var extension in new[] { "json", "cancel", "journal" })
                await Assert.That(File.Exists(Path.Combine(directory, $"{jobId}.{extension}"))).IsFalse();
            await Assert.That(scheduler.Submit(jobId, "client", "Client", "delete", "{}", retry: true).Error).IsEqualTo("outcome_unknown");
            await Assert.That(scheduler.TakeNext()).IsNull();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task ProgressChangesStoredResultWithoutChangingRunningState()
    {
        var scheduler = new JobScheduler();
        scheduler.Submit("progress", "client", "Client", "batch", "{}");
        scheduler.TakeNext();
        const string first = """{"data":{"steps":[],"progress":{"steps":{"completed":1,"total":3}}}}""";
        const string second = """{"data":{"steps":[],"progress":{"steps":{"completed":2,"total":3}}}}""";
        scheduler.PublishProgress("progress", first);
        var initial = scheduler.Status("progress");
        scheduler.PublishProgress("progress", second);
        var updated = scheduler.Status("progress");

        await Assert.That(initial!.Result).IsEqualTo(first);
        await Assert.That(updated!.Result).IsEqualTo(second);
        await Assert.That(PipeProtocol.ReadProgress(updated.Result)).IsNotEqualTo(PipeProtocol.ReadProgress(initial.Result));
        await Assert.That(updated.State).IsEqualTo(initial.State);
        await Assert.That(updated.State).IsEqualTo(JobState.Running);
    }

    [Test]
    public async Task AcceptedActionIdentityIsPersistedBeforeLongRunningWork()
    {
        var persisted = new List<string>();
        var scheduler = new JobScheduler(resultDirectory: "unused",
            writeResult: (_, content) => persisted.Add(content));
        var jobId = NewId();
        scheduler.Submit(jobId, "client", "Client", "execute-code", "{}");
        scheduler.TakeNext();
        persisted.Clear();
        var accepted = CommandResponse<string>.PartialResult("execute-code", "accepted",
            "Command accepted and running.", 0);
        accepted.Responder = new ResponderInfo
        {
            ProcessId = 42,
            InstanceId = "instance-42",
            RevitVersion = "2026",
            DocumentId = "doc:background",
            DocumentName = "Target",
            ActiveDocument = new InstanceDocument { DocumentId = "doc:active", Title = "UI" }
        };
        var response = CommandResponseJsonSerializer.Serialize(accepted);
        scheduler.PublishProgress(jobId, response, persist: true);

        await Assert.That(persisted).IsEquivalentTo([response]);
        await Assert.That(scheduler.Status(jobId)!.Result).IsEqualTo(response);
        await Assert.That(scheduler.Status(jobId)!.State).IsEqualTo(JobState.Running);
        scheduler.PublishProgress(jobId, "later progress");
        await Assert.That(persisted.Count).IsEqualTo(1);
        await Assert.That(scheduler.Status(jobId)!.Result).IsEqualTo("later progress");
    }

    [Test]
    public async Task ProgressStaysInMemoryUntilCompletion()
    {
        var now = DateTimeOffset.UtcNow;
        var persisted = new List<string>();
        var scheduler = new JobScheduler(clock: () => now, resultDirectory: "unused",
            writeResult: (_, content) => persisted.Add(content));
        var actionId = NewId();
        scheduler.Submit(actionId, "client", "Client", "batch", "{}");
        scheduler.TakeNext();
        persisted.Clear();
        for (var completed = 1; completed <= 50; completed++)
        {
            now += TimeSpan.FromMilliseconds(2);
            var progress = $$$$$"""{"data":{"progress":{"steps":{"completed":{{{{{completed}}}}},"total":50}}}}""";
            scheduler.PublishProgress(actionId, progress);
            await Assert.That(scheduler.Status(actionId)!.Result).IsEqualTo(progress);
            await Assert.That(scheduler.Status(actionId)!.State).IsEqualTo(JobState.Running);
        }
        await Assert.That(persisted.Count).IsLessThanOrEqualTo(1);
        // Long-running progress also stays in memory; completion persists the final response.
        now += TimeSpan.FromSeconds(1);
        scheduler.PublishProgress(actionId, "last progress");
        await Assert.That(persisted.Count).IsEqualTo(0);
        const string final = """{"success":true,"data":{"committed":true,"steps":[{"success":true}]}}""";
        scheduler.Complete(actionId, final, true);
        await Assert.That(persisted).IsEquivalentTo([final]);
        await Assert.That(scheduler.Status(actionId)!.Result).IsEqualTo(final);
        await Assert.That(scheduler.Status(actionId)!.State).IsEqualTo(JobState.Done);
        scheduler.PublishProgress(actionId, "late progress");
        await Assert.That(scheduler.Status(actionId)!.Result).IsEqualTo(final);
        await Assert.That(persisted.Count).IsEqualTo(1);
    }

    [Test]
    public async Task FiftyBatchProgressPublishesMeasureSerializationAndPersistence()
    {
        var directory = NewTempDirectory();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var writes = 0;
            long persistenceTicks = 0;
            var bytes = 0;
            var scheduler = new JobScheduler(clock: () => now, resultDirectory: directory,
                writeResult: (path, content) =>
                {
                    var started = Stopwatch.GetTimestamp();
                    CommandResponseJsonFile.WriteContent(path, content);
                    persistenceTicks += Stopwatch.GetTimestamp() - started;
                    writes++;
                });
            var actionId = NewId();
            scheduler.Submit(actionId, "client", "Client", "batch", "{}");
            scheduler.TakeNext();
            var result = new ActionResultData
            {
                Steps = [],
                Committed = false
            };
            result.PublishBatchProgress(50, "set-parameter", _ => { });
            writes = 0;
            persistenceTicks = 0;
            long deliveryTicks = 0;
            var elapsed = Stopwatch.StartNew();
            for (var completed = 1; completed <= 50; completed++)
            {
                result.Steps.Add(new BatchStepResult
                {
                    Index = completed - 1,
                    Command = "set-parameter",
                    Success = true,
                    Data = new ActionResultData
                    {
                        Values = [new ParameterChange
                        {
                            Id = 42,
                            OldValue = "",
                            NewValue = "benchmark"
                        }]
                    }
                });
                now += TimeSpan.FromMilliseconds(2);
                result.PublishBatchProgress(50, "set-parameter", content =>
                {
                    bytes += content.Length;
                    var started = Stopwatch.GetTimestamp();
                    scheduler.PublishProgress(actionId, content);
                    deliveryTicks += Stopwatch.GetTimestamp() - started;
                });
            }
            elapsed.Stop();
            Console.WriteLine($"Batch progress: 50 publishes in {elapsed.Elapsed.TotalMilliseconds:F3} ms; " +
                $"serialization/allocation={elapsed.Elapsed.TotalMilliseconds - deliveryTicks * 1000.0 / Stopwatch.Frequency:F3} ms; " +
                $"persistence={persistenceTicks * 1000.0 / Stopwatch.Frequency:F3} ms; writes={writes}; characters={bytes}.");
            // The clock advances 100 ms independently of the machine's disk speed.
            await Assert.That(writes).IsLessThanOrEqualTo(1);
            await Assert.That(PipeProtocol.ReadProgress(scheduler.Status(actionId)!.Result))
                .Contains("50");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static JobSubmission Submit(JobScheduler scheduler, string client, int number) =>
        scheduler.Submit($"{client}-{number}", client, client, "ping", "{}");

    [Test]
    public async Task RoundRobinPreservesClientFifo()
    {
        var scheduler = new JobScheduler();
        foreach (var client in new[] { "a", "b", "c" })
            for (var number = 1; number <= 2; number++) Submit(scheduler, client, number);
        var taken = new List<string>();
        while (scheduler.TakeNext() is { } job)
        {
            taken.Add(job.JobId);
            scheduler.Complete(job.JobId, "{}", true);
        }
        await Assert.That(string.Join(",", taken)).IsEqualTo("a-1,b-1,c-1,a-2,b-2,c-2");
    }

    [Test]
    public async Task SeventeenthQueuedJobIsRejected()
    {
        var scheduler = new JobScheduler();
        for (var number = 1; number <= 16; number++) Submit(scheduler, "a", number);
        var rejected = Submit(scheduler, "a", 17);
        await Assert.That(rejected.Error).IsEqualTo("queue_full");
        await Assert.That(rejected.RetryAfterMs).IsGreaterThan(0);
        await Assert.That(scheduler.ActiveJobs().Count).IsEqualTo(16);
    }

    [Test]
    public async Task PendingJobReportsWaitingForRevit()
    {
        var scheduler = new JobScheduler();
        Submit(scheduler, "a", 1);
        scheduler.MarkWaiting();
        await Assert.That(scheduler.Status("a-1")?.State).IsEqualTo(JobState.WaitingRevit);
        await Assert.That(scheduler.TakeNext()?.State).IsEqualTo(JobState.Running);
    }

    [Test]
    public async Task QueuedJobCanBeCancelledByItsClient()
    {
        var scheduler = new JobScheduler();
        Submit(scheduler, "a", 1);
        Submit(scheduler, "a", 2);
        await Assert.That(scheduler.Cancel("a-1", "b").Cancelled).IsFalse();
        await Assert.That(scheduler.Cancel("a-1", "a").Cancelled).IsTrue();
        await Assert.That(scheduler.Status("a-1")?.State).IsEqualTo(JobState.Cancelled);
        await Assert.That(scheduler.TakeNext()?.JobId).IsEqualTo("a-2");
    }

    [Test]
    public async Task RunningActionCannotBeInterrupted()
    {
        var scheduler = new JobScheduler();
        scheduler.Submit("action", "a", "Alice", "delete", "{}");
        scheduler.TakeNext();
        var cancellation = scheduler.Cancel("action", "a", isAction: true);
        await Assert.That(cancellation.Cancelled).IsFalse();
        await Assert.That(cancellation.State).IsEqualTo(JobState.Running);
        await Assert.That(cancellation.Message).Contains("cannot be interrupted");
    }

    [Test]
    [Arguments("execute-code")]
    [Arguments("run-tool")]
    [Arguments("tag-elements")]
    public async Task RunningCooperativeActionsReceiveCancellation(string command)
    {
        var scheduler = new JobScheduler();
        scheduler.Submit("action", "client", "Client", command, "{}");
        scheduler.TakeNext();
        await Assert.That(scheduler.Cancel("action", "other").Cancelled).IsFalse();
        var cancellation = scheduler.Cancel("action", "client", isAction: true);
        await Assert.That(cancellation.Cancelled).IsTrue();
        await Assert.That(cancellation.State).IsEqualTo(JobState.Running);
        await Assert.That(cancellation.Message).Contains("next cancellation point");
        await Assert.That(cancellation.Message).Contains("Scripts and tagging roll back at that point or on return");
        await Assert.That(cancellation.Message).Contains("completed models stay committed");
        await Assert.That(scheduler.IsCancellationRequested("action")).IsTrue();
        scheduler.Complete("action", "{}", false);
        await Assert.That(scheduler.Status("action")?.State).IsEqualTo(JobState.Cancelled);
    }

    [Test]
    public async Task RunningReadSessionCancelsBetweenSlices()
    {
        var scheduler = new JobScheduler();
        scheduler.Submit("read", "a", "Alice", "view-elements", "{}");
        scheduler.TakeNext();
        scheduler.MarkCancellable("read");
        await Assert.That(scheduler.Cancel("read", "a").Cancelled).IsTrue();
        await Assert.That(scheduler.IsCancellationRequested("read")).IsTrue();
        scheduler.Complete("read", "{}", false);
        await Assert.That(scheduler.Status("read")?.State).IsEqualTo(JobState.Cancelled);
    }

    [Test]
    public async Task CompletedResultExpiresAfterTenMinutes()
    {
        var now = DateTimeOffset.UtcNow;
        var scheduler = new JobScheduler(() => now);
        Submit(scheduler, "a", 1);
        var job = scheduler.TakeNext()!;
        scheduler.Complete(job.JobId, "result", true);
        now += TimeSpan.FromMinutes(10) + TimeSpan.FromTicks(1);
        await Assert.That(scheduler.Status(job.JobId)).IsNull();
    }

    [Test]
    public async Task ActionResultIsRetainedForTwentyFourHours()
    {
        var now = DateTimeOffset.UtcNow;
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var jobId = Guid.NewGuid().ToString("N");
        var scheduler = new JobScheduler(() => now, resultDirectory: directory);
        try
        {
            scheduler.Submit(jobId, "a", "Alice", "export", "{}");
            scheduler.TakeNext();
            scheduler.Complete(jobId, "{\"command\":\"export\",\"success\":true,\"data\":{}}", true);
            now += TimeSpan.FromHours(23);
            await Assert.That(scheduler.Status(jobId)?.State).IsEqualTo(JobState.Done);
            await Assert.That(File.ReadAllText(Path.Combine(directory, $"{jobId}.json"))).Contains("\"command\":\"export\"");
            now += TimeSpan.FromHours(1) + TimeSpan.FromTicks(1);
            await Assert.That(scheduler.Status(jobId)).IsNull();
            await Assert.That(File.Exists(Path.Combine(directory, $"{jobId}.json"))).IsFalse();
            await Assert.That(File.Exists(Path.Combine(directory, $"{jobId}.journal"))).IsFalse();
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Test]
    public async Task ProcessModelsCancelsAfterClientRestartAndRetainsCompletedModels()
    {
        var scheduler = new JobScheduler();
        scheduler.Submit("process", "old-client", "Alice", "process-models", "{}");
        scheduler.TakeNext();
        scheduler.MarkCancellable("process");
        scheduler.PublishProgress("process", "one model completed");
        await Assert.That(scheduler.Status("process")?.Result).IsEqualTo("one model completed");
        await Assert.That(scheduler.Cancel("process", "new-client").Cancelled).IsFalse();
        await Assert.That(scheduler.IsCancellationRequested("process")).IsFalse();
        await Assert.That(scheduler.Cancel("process", "new-client", true).Cancelled).IsTrue();
        await Assert.That(scheduler.IsCancellationRequested("process")).IsTrue();
        scheduler.Complete("process", "cancelled with one completed model", true);
        await Assert.That(scheduler.Status("process")?.State).IsEqualTo(JobState.Cancelled);
        await Assert.That(scheduler.Status("process")?.Result).IsEqualTo("cancelled with one completed model");
    }

    [Test]
    public async Task QueuedActionCanBeCancelledAfterClientRestart()
    {
        var scheduler = new JobScheduler();
        scheduler.Submit("export", "old-client", "Alice", "export", "{}");
        await Assert.That(scheduler.Cancel("export", "new-client").Cancelled).IsFalse();
        await Assert.That(scheduler.Status("export")?.State).IsEqualTo(JobState.Queued);
        await Assert.That(scheduler.Cancel("export", "new-client", true).Cancelled).IsTrue();
        await Assert.That(scheduler.TakeNext()).IsNull();
    }

    [Test]
    [Arguments("ping", true)]
    [Arguments("export-view", true)]
    [Arguments("save-document", true)]
    [Arguments(PackBridgeRoutes.Apply, false)]
    [Arguments(PackBridgeRoutes.Describe, false)]
    public async Task ExactIdIsEnoughToReadAnyJobExceptAPackJob(string command, bool visible)
    {
        var scheduler = new JobScheduler();
        scheduler.Submit("job", "owner", "Alice", command, "{}");
        scheduler.TakeNext();
        scheduler.Complete("job", "result", true);
        await Assert.That(scheduler.StatusFor("job", "owner")?.Result).IsEqualTo("result");
        await Assert.That(scheduler.StatusFor("job", "reconnected")?.Result).IsEqualTo(visible ? "result" : null);
        await Assert.That(scheduler.StatusFor("job", null) is not null).IsEqualTo(visible);
        await Assert.That(scheduler.StatusFor("unknown", "owner")).IsNull();
        await Assert.That(scheduler.WasExpired("job")).IsFalse();
    }

    [Test]
    public async Task LateReadResultIsKeptTenMinutesFromCompletionForAnotherClient()
    {
        var now = DateTimeOffset.UtcNow;
        var scheduler = new JobScheduler(() => now);
        scheduler.Submit("read", "old-client", "Alice", "export-view", "{}");
        scheduler.TakeNext();
        now += TimeSpan.FromMinutes(20);
        scheduler.Complete("read", "image", true);
        now += TimeSpan.FromMinutes(9);
        await Assert.That(scheduler.StatusFor("read", "new-client")?.Result).IsEqualTo("image");
        now += TimeSpan.FromMinutes(2);
        await Assert.That(scheduler.StatusFor("read", "new-client")).IsNull();
        await Assert.That(scheduler.WasExpired("read")).IsTrue();
    }

    [Test]
    public async Task QueuedReadCanBeCancelledByItsIdFromAnotherClient()
    {
        var scheduler = new JobScheduler();
        scheduler.Submit("read", "old-client", "Alice", "export-view", "{}");
        await Assert.That(scheduler.Cancel("read", "new-client", byId: true).Cancelled).IsTrue();
        await Assert.That(scheduler.TakeNext()).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DisconnectCancelsAQueuedReadOnlyBeforeItsReceipt(bool waitingRevit)
    {
        var scheduler = new JobScheduler();
        scheduler.Submit("read", "owner", "Alice", "export-view", "{}");
        if (waitingRevit) scheduler.MarkWaiting();
        // A plain status is part of a normal wait and hands out no receipt.
        scheduler.StatusFor("read", "owner");
        await Assert.That(scheduler.CancelsOnDisconnect("read", "owner")).IsTrue();
        scheduler.StatusFor("read", "owner", keep: true);
        await Assert.That(scheduler.CancelsOnDisconnect("read", "owner")).IsFalse();

        await Assert.That(scheduler.TakeNext()?.JobId).IsEqualTo("read");
        scheduler.Complete("read", "image", true);
        await Assert.That(scheduler.StatusFor("read", "new-client")?.Result).IsEqualTo("image");
    }

    [Test]
    public async Task JobKeptByAReceiptCanStillBeCancelledByItsId()
    {
        var scheduler = new JobScheduler();
        scheduler.Submit("read", "owner", "Alice", "export-view", "{}");
        scheduler.StatusFor("read", "owner", keep: true);
        await Assert.That(scheduler.Cancel("read", "new-client", byId: true).Cancelled).IsTrue();
        await Assert.That(scheduler.TakeNext()).IsNull();
    }

    [Test]
    public async Task StatusFromAnotherClientLeavesTheJobToItsOwner()
    {
        var scheduler = new JobScheduler();
        scheduler.Submit("read", "owner", "Alice", "export-view", "{}");
        scheduler.StatusFor("read", "other");
        await Assert.That(scheduler.CancelsOnDisconnect("read", "other")).IsFalse();
        await Assert.That(scheduler.CancelsOnDisconnect("read", "owner")).IsTrue();
        // The other client now holds a receipt too, and the owner keeps control of the job.
        await Assert.That(scheduler.StatusFor("read", "other", keep: true)?.ClientId).IsEqualTo("owner");
        await Assert.That(scheduler.CancelsOnDisconnect("read", "owner")).IsFalse();
        await Assert.That(scheduler.Cancel("read", "owner").Cancelled).IsTrue();
    }

    [Test]
    [Arguments("save-document")]
    [Arguments(PackBridgeRoutes.Apply)]
    [Arguments(PackBridgeRoutes.Describe)]
    public async Task DisconnectNeverCancelsActionsPackJobsOrRunningReads(string command)
    {
        var scheduler = new JobScheduler();
        scheduler.Submit("read", "owner", "Alice", "export-view", "{}");
        scheduler.TakeNext();
        scheduler.Submit("job", "owner", "Alice", command, "{}");
        await Assert.That(scheduler.CancelsOnDisconnect("read", "owner")).IsFalse();
        await Assert.That(scheduler.CancelsOnDisconnect("job", "owner")).IsFalse();
        await Assert.That(scheduler.CancelsOnDisconnect("unknown", "owner")).IsFalse();
    }

    [Test]
    [Arguments("save-document")]
    [Arguments("batch-supervisor-start")]
    [Arguments("batch-snapshot")]
    [Arguments(PackBridgeRoutes.Apply)]
    [Arguments(PackBridgeRoutes.Describe)]
    public async Task ExactIdDoesNotCancelOtherKindsOfJobsOfAnotherClient(string command)
    {
        var scheduler = new JobScheduler();
        scheduler.Submit("job", "owner", "Alice", command, "{}");
        await Assert.That(scheduler.Cancel("job", "other", byId: true).State).IsNull();
        await Assert.That(scheduler.Cancel("unknown", "other", byId: true).State).IsNull();
        await Assert.That(scheduler.TakeNext()?.JobId).IsEqualTo("job");
        scheduler.MarkCancellable("job");
        await Assert.That(scheduler.Cancel("job", "other", byId: true).Cancelled).IsFalse();
        await Assert.That(scheduler.IsCancellationRequested("job")).IsFalse();
    }

    [Test]
    public async Task ExactIdDoesNotInterruptARunningReadOfAnotherClient()
    {
        var scheduler = new JobScheduler();
        scheduler.Submit("read", "owner", "Alice", "view-elements", "{}");
        scheduler.TakeNext();
        scheduler.MarkCancellable("read");
        var refused = scheduler.Cancel("read", "other", byId: true);
        await Assert.That(refused.Cancelled).IsFalse();
        await Assert.That(refused.State).IsEqualTo(JobState.Running);
        await Assert.That(refused.Message).Contains("was not interrupted");
        await Assert.That(scheduler.IsCancellationRequested("read")).IsFalse();
        // The owner can still stop it between batches.
        await Assert.That(scheduler.Cancel("read", "owner", byId: true).Cancelled).IsTrue();
    }

    [Test]
    [Arguments("export")]
    [Arguments("export-view")]
    public async Task CancellingARunningExportSaysItWillFinish(string command)
    {
        var scheduler = new JobScheduler();
        scheduler.Submit("export", "client", "Alice", command, "{}");
        scheduler.TakeNext();
        var cancellation = scheduler.Cancel("export", "client", isAction: command == "export");
        await Assert.That(cancellation.Cancelled).IsFalse();
        await Assert.That(cancellation.State).IsEqualTo(JobState.Running);
        await Assert.That(cancellation.Message).Contains("cannot be interrupted from outside Revit");
        await Assert.That(cancellation.Message).Contains("revit_jobs");
        await Assert.That(scheduler.IsCancellationRequested("export")).IsFalse();
    }

    [Test]
    public async Task ConcurrentSubmissionsKeepCountConsistent()
    {
        var scheduler = new JobScheduler();
        await Task.WhenAll(Enumerable.Range(0, 100).Select(number => Task.Run(() =>
            scheduler.Submit(number.ToString(), number.ToString(), "worker", "ping", "{}"))));
        await Assert.That(scheduler.ActiveJobs().Count).IsEqualTo(100);
    }

    [Test]
    public async Task ResponseIncludesClientAndQueueMetadata()
    {
        JobResponseMetadata.Current = new JobResponseMetadata(
            new ClientIdentity
            {
                Name = "codex",
                Id = "client-1"
            }, "job-1", 42);
        try
        {
            var json = CommandResponseJsonSerializer.Serialize(CommandResponse<string>.Ok("ping", "pong", 1));
            await Assert.That(json).Contains("\"client\":{");
            await Assert.That(json).Contains("\"name\":\"codex\"");
            await Assert.That(json).Contains("\"id\":\"client-1\"");
            await Assert.That(json).Contains("\"jobId\":\"job-1\"");
            await Assert.That(json).Contains("\"queuedMs\":42");
        }
        finally
        {
            JobResponseMetadata.Current = null;
        }
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static string NewTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    [Test]
    public async Task DashedGuidActionJobIsRejectedAndSchedulerKeepsRunning()
    {
        var directory = NewTempDirectory();
        try
        {
            var scheduler = new JobScheduler(resultDirectory: directory);
            var rejected = scheduler.Submit(Guid.NewGuid().ToString(), "a", "Alice", "delete", "{}");
            await Assert.That(rejected.Error).IsEqualTo("invalid_job_id");
            await Assert.That(scheduler.HasPending).IsFalse();
            await Assert.That(scheduler.ActiveJobs().Count).IsEqualTo(0);
            var actionId = NewId();
            await Assert.That(scheduler.Submit("ping-1", "a", "Alice", "ping", "{}").Error).IsNull();
            await Assert.That(scheduler.Submit(actionId, "a", "Alice", "delete", "{}").Error).IsNull();
            await Assert.That(scheduler.TakeNext()?.JobId).IsEqualTo("ping-1");
            scheduler.Complete("ping-1", "{}", true);
            await Assert.That(scheduler.TakeNext()?.JobId).IsEqualTo(actionId);
            scheduler.Complete(actionId, "{}", true);
            await Assert.That(scheduler.Status(actionId)?.State).IsEqualTo(JobState.Done);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task ResultWriteFailureDoesNotWedgeScheduler()
    {
        var directory = NewTempDirectory();
        try
        {
            var fail = false;
            var scheduler = new JobScheduler(resultDirectory: directory, writeResult: (_, _) =>
            {
                if (fail) throw new IOException("disk full");
            });
            var actionId = NewId();
            await Assert.That(scheduler.Submit(actionId, "a", "Alice", "delete", "{}").Error).IsNull();
            scheduler.Submit("ping-1", "a", "Alice", "ping", "{}");
            await Assert.That(scheduler.TakeNext()?.JobId).IsEqualTo(actionId);
            fail = true;
            scheduler.Complete(actionId, "{\"done\":true}", true);
            var status = scheduler.Status(actionId);
            await Assert.That(status?.State).IsEqualTo(JobState.Done);
            await Assert.That(status?.Result).IsEqualTo("{\"done\":true}");
            await Assert.That(scheduler.TakeNext()).IsNotNull();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task AcceptedWriteFailureRejectsSubmissionWithoutEnqueueing()
    {
        var directory = NewTempDirectory();
        try
        {
            var fail = true;
            var scheduler = new JobScheduler(resultDirectory: directory, writeResult: (_, _) =>
            {
                if (fail) throw new IOException("disk full");
            });
            var actionId = NewId();
            var rejected = scheduler.Submit(actionId, "a", "Alice", "delete", "{}");
            await Assert.That(rejected.Error).IsEqualTo("persist_failed");
            await Assert.That(scheduler.HasPending).IsFalse();
            await Assert.That(scheduler.ActiveJobs().Count).IsEqualTo(0);
            fail = false;
            var accepted = scheduler.Submit(actionId, "a", "Alice", "delete", "{}");
            await Assert.That(accepted.Error).IsNull();
            await Assert.That(accepted.Job?.Position).IsEqualTo(1);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task ProgressWriteFailureKeepsInMemoryResult()
    {
        var directory = NewTempDirectory();
        try
        {
            var fail = false;
            var scheduler = new JobScheduler(resultDirectory: directory, writeResult: (_, _) =>
            {
                if (fail) throw new IOException("disk full");
            });
            var actionId = NewId();
            scheduler.Submit(actionId, "a", "Alice", "delete", "{}");
            scheduler.TakeNext();
            fail = true;
            scheduler.PublishProgress(actionId, "{\"progress\":1}");
            await Assert.That(scheduler.Status(actionId)?.Result).IsEqualTo("{\"progress\":1}");
            scheduler.Complete(actionId, "{}", true);
            await Assert.That(scheduler.Status(actionId)?.State).IsEqualTo(JobState.Done);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task EvictExpiredDeleteFailureDoesNotThrow()
    {
        var directory = NewTempDirectory();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var logged = new List<string>();
            var scheduler = new JobScheduler(clock: () => now, resultDirectory: directory,
                log: logged.Add, writeResult: (_, _) => { });
            var actionId = NewId();
            scheduler.Submit(actionId, "a", "Alice", "delete", "{}");
            scheduler.TakeNext();
            scheduler.Complete(actionId, "{}", true);
            Directory.CreateDirectory(Path.Combine(directory, $"{actionId}.json"));
            now += TimeSpan.FromHours(25);
            await Assert.That(scheduler.Status(actionId)).IsNull();
            await Assert.That(scheduler.ActiveJobs().Count).IsEqualTo(0);
            await Assert.That(logged.Any(line => line.Contains(directory))).IsFalse();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
    [Test]
    public async Task CountBudgetEvictsOldestCompletedResult()
    {
        var now = DateTimeOffset.UtcNow;
        var logged = new List<string>();
        var scheduler = new JobScheduler(() => now, log: logged.Add, maxStoredResponses: 1);
        Submit(scheduler, "a", 1);
        scheduler.TakeNext();
        scheduler.Complete("a-1", "first", true);
        now += TimeSpan.FromSeconds(1);
        Submit(scheduler, "a", 2);
        scheduler.TakeNext();
        scheduler.Complete("a-2", "second", true);
        await Assert.That(scheduler.Status("a-1")).IsNull();
        await Assert.That(scheduler.WasExpired("a-1")).IsTrue();
        await Assert.That(scheduler.Status("a-2")?.Result).IsEqualTo("second");
        await Assert.That(string.Join(",", logged)).IsEqualTo("Stored response budget evicted 1 results.");
    }

    [Test]
    public async Task ByteBudgetCountsUtf8AndKeepsNewestOversizedResult()
    {
        var scheduler = new JobScheduler(maxStoredBytes: 3);
        Submit(scheduler, "a", 1);
        scheduler.TakeNext();
        scheduler.Complete("a-1", "é", true);
        Submit(scheduler, "a", 2);
        scheduler.TakeNext();
        scheduler.Complete("a-2", "é", true);
        await Assert.That(scheduler.Status("a-1")).IsNull();
        await Assert.That(scheduler.WasExpired("a-1")).IsTrue();
        Submit(scheduler, "a", 3);
        scheduler.TakeNext();
        scheduler.Complete("a-3", "oversized", true);
        await Assert.That(scheduler.Status("a-3")?.Result).IsEqualTo("oversized");
        await Assert.That(scheduler.Status("a-2")).IsNull();
    }

    [Test]
    public async Task BudgetNeverEvictsQueuedWaitingOrRunningJobs()
    {
        var scheduler = new JobScheduler(maxStoredResponses: 1, maxStoredBytes: 1);
        Submit(scheduler, "a", 1);
        scheduler.TakeNext();
        scheduler.Complete("a-1", "oversized", true);
        Submit(scheduler, "a", 2);
        Submit(scheduler, "a", 3);
        scheduler.MarkWaiting();
        scheduler.TakeNext();
        Submit(scheduler, "b", 1);
        await Assert.That(scheduler.Status("a-2")?.State).IsEqualTo(JobState.Running);
        await Assert.That(scheduler.Status("a-3")?.State).IsEqualTo(JobState.WaitingRevit);
        await Assert.That(scheduler.Status("b-1")?.State).IsEqualTo(JobState.Queued);
        await Assert.That(scheduler.ActiveJobs().Count).IsEqualTo(3);
    }

    [Test]
    public async Task TimeExpiryRecordsTombstoneAndUnknownIdsDoNot()
    {
        var now = DateTimeOffset.UtcNow;
        var scheduler = new JobScheduler(() => now);
        Submit(scheduler, "a", 1);
        scheduler.TakeNext();
        scheduler.Complete("a-1", "result", true);
        now += TimeSpan.FromMinutes(11);
        await Assert.That(scheduler.Status("a-1")).IsNull();
        await Assert.That(scheduler.WasExpired("a-1")).IsTrue();
        await Assert.That(scheduler.WasExpired("unknown")).IsFalse();
        Submit(scheduler, "a", 1);
        await Assert.That(scheduler.WasExpired("a-1")).IsFalse();
    }

    [Test]
    public async Task SetBudgetImmediatelyEnforcesNewLimits()
    {
        var scheduler = new JobScheduler();
        for (var number = 1; number <= 2; number++)
        {
            Submit(scheduler, "a", number);
            scheduler.TakeNext();
            scheduler.Complete($"a-{number}", "result", true);
        }
        scheduler.SetBudget(1, 100);
        await Assert.That(scheduler.WasExpired("a-1")).IsTrue();
        await Assert.That(scheduler.Status("a-2")).IsNotNull();
    }

    [Test]
    public async Task ShutdownAbandonsRunningAndCancelsQueuedJobsIdempotently()
    {
        var scheduler = new JobScheduler();
        Submit(scheduler, "a", 1);
        scheduler.TakeNext();
        Submit(scheduler, "a", 2);
        Submit(scheduler, "a", 3);
        var changed = scheduler.AbandonUnfinished("running result", "queued result");
        await Assert.That(changed.Count).IsEqualTo(3);
        await Assert.That(changed.Single(job => job.JobId == "a-1").State).IsEqualTo(JobState.Abandoned);
        await Assert.That(changed.Single(job => job.JobId == "a-1").Result).IsEqualTo("running result");
        foreach (var job in changed.Where(job => job.JobId != "a-1"))
        {
            await Assert.That(job.State).IsEqualTo(JobState.Cancelled);
            await Assert.That(job.Result).IsEqualTo("queued result");
        }
        await Assert.That(scheduler.AbandonUnfinished("again", "again").Count).IsEqualTo(0);
        await Assert.That(scheduler.ActiveJobs().Count).IsEqualTo(0);
        await Assert.That(scheduler.HasPending).IsFalse();
        await Assert.That(scheduler.Cancel("a-1", "a").Cancelled).IsFalse();
        await Assert.That(scheduler.Cancel("a-1", "a").Message).IsEqualTo("Job has already finished.");
        scheduler.Complete("a-1", "late result", true);
        await Assert.That(scheduler.Status("a-1")?.State).IsEqualTo(JobState.Abandoned);
        await Assert.That(scheduler.Status("a-1")?.Result).IsEqualTo("late result");
        await Assert.That(scheduler.TakeNext()).IsNull();
    }
    [Test]
    public async Task ShutdownCancelsJobsWaitingForRevit()
    {
        var scheduler = new JobScheduler();
        Submit(scheduler, "a", 1);
        scheduler.MarkWaiting();
        var changed = scheduler.AbandonUnfinished("running", "queued");
        await Assert.That(changed.Single().State).IsEqualTo(JobState.Cancelled);
        await Assert.That(changed.Single().Result).IsEqualTo("queued");
        await Assert.That(scheduler.HasPending).IsFalse();
        await Assert.That(scheduler.TakeNext()).IsNull();
    }
}
