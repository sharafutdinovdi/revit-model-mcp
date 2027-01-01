using System.Diagnostics;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using RevitModelMcp.Core.Localization;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;

namespace RevitModelMcp.Core.Control;

public enum JobState
{
    Queued,
    WaitingRevit,
    Running,
    Done,
    Failed,
    Cancelled,
    Abandoned,
    WaitingApproval
}

public sealed record ScheduledJob(
    string JobId,
    string ClientId,
    string ClientName,
    string Command,
    string Payload,
    DateTimeOffset SubmittedUtc,
    JobState State,
    string? Result,
    int Position,
    string? TargetDocument = null,
    DateTimeOffset? CompletedUtc = null);

public sealed record JobSubmission(ScheduledJob? Job, string? Error, int RetryAfterMs)
{
    /// <summary>True when the job was accepted earlier and this submission repeats it.</summary>
    internal bool IsRepeat { get; init; }
}

public sealed record JobCancellation(bool Cancelled, JobState? State, string Message);

public sealed class JobScheduler
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _jobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<Entry>> _clients = new(StringComparer.Ordinal);
    private readonly Queue<string> _rotation = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _retention;
    private readonly string? _resultDirectory;
    private readonly Action<string> _log;
    private readonly Action<string, string> _writeResult;
    private readonly BoundedLruCache<string, bool> _expired = new(4096);
    private int _maxStoredResponses;
    private long _maxStoredBytes;
    private Entry? _running;
    private int _waitingApproval;

    public JobScheduler(Func<DateTimeOffset>? clock = null, TimeSpan? retention = null, string? resultDirectory = null,
        Action<string>? log = null, Action<string, string>? writeResult = null,
        int maxStoredResponses = HttpLimits.DefaultMaxStoredResponses, long maxStoredBytes = HttpLimits.DefaultMaxStoredBytes)
    {
        _log = log ?? (_ => { });
        _writeResult = writeResult ?? CommandResponseJsonFile.WriteContent;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _retention = retention ?? TimeSpan.FromMinutes(10);
        _resultDirectory = resultDirectory;
        _maxStoredResponses = maxStoredResponses;
        _maxStoredBytes = maxStoredBytes;
    }

    public static string? SubmissionMessage(string? error) => error switch
    {
        "invalid_job_id" => Loc.Source("jobId must be a 32-character hexadecimal GUID without dashes."),
        "payload_mismatch" => Loc.Source("This jobId belongs to a different request."),
        "expired" => Loc.Source("This jobId expired. Inspect the previous outcome before submitting a new request."),
        "outcome_unknown" => Loc.Source("Action outcome unknown (journal expired or missing), check the model before resubmitting."),
        "persist_failed" => Loc.Source("The job could not be recorded; retry later."),
        "approval_queue_full" => Loc.Source("Too many requests are waiting for approval in Revit. Resolve a pending request before submitting another."),
        _ => null
    };

    public bool HasPending
    {
        get { lock (_sync) return _rotation.Count > 0; }
    }

    internal bool HasWaitingApproval
    {
        get { lock (_sync) return _waitingApproval > 0; }
    }
    public JobSubmission Submit(string jobId, string clientId, string clientName, string command, string payload, bool retry = false, string? targetDocument = null) =>
        Submit(jobId, clientId, clientName, command, payload, retry, targetDocument, JobOrigin.Pipe, false);

    internal JobSubmission Submit(string jobId, string clientId, string clientName, string command, string payload,
        bool retry, string? targetDocument, JobOrigin origin, bool waitingApproval, string? correlationId = null)
    {
        if (string.IsNullOrWhiteSpace(jobId)) throw new ArgumentException("Job id is required.", nameof(jobId));
        if (string.IsNullOrWhiteSpace(clientId)) throw new ArgumentException("Client id is required.", nameof(clientId));
        if (string.IsNullOrWhiteSpace(command)) throw new ArgumentException("Command is required.", nameof(command));
        if (payload is null) throw new ArgumentNullException(nameof(payload));
        var persisted = IsDurable(command) && _resultDirectory is not null;
        if (persisted && !Guid.TryParseExact(jobId, "N", out _)) return new(null, "invalid_job_id", 0);
        lock (_sync)
        {
            EvictExpired();
            Restore(jobId);
            if (_jobs.TryGetValue(jobId, out var previous))
            {
                if (!IsDurable(command)) return new(null, "duplicate_job_id", 0);
                return previous.Command == command && previous.Fingerprint == Fingerprint(payload)
                       && (previous.Origin is null || previous.Origin == origin && previous.ClientId == clientId)
                    ? new(Snapshot(previous), null, 0) { IsRepeat = true }
                    : new(null, "payload_mismatch", 0);
            }
            if (IsDurable(command) && retry) return new(null, "outcome_unknown", 0);
            if (IsDurable(command) && WasExpired(jobId)) return new(null, "expired", 0);
            if (waitingApproval && _waitingApproval >= CodeConsent.MaxPending) return new(null, "approval_queue_full", 0);
            _clients.TryGetValue(clientId, out var queue);
            if (!waitingApproval && queue is not null && queue.Count >= 16) return new(null, "queue_full", 1000);
            var entry = new Entry(jobId, clientId, string.IsNullOrWhiteSpace(clientName) ? "unknown" : clientName,
                command, payload, _clock())
            {
                TargetDocument = targetDocument,
                Origin = origin,
                State = waitingApproval ? JobState.WaitingApproval : JobState.Queued,
                AwaitedApproval = waitingApproval
            };
            if (IsDurable(command))
            {
                var accepted = CommandResponse<string>.PartialResult(command, waitingApproval ? "waiting_approval" : "accepted",
                    waitingApproval ? CodeConsent.WaitingMessage : "Command accepted and running.", 0);
                accepted.JobId = jobId;
                if (ControlExecutionPolicy.IsPackCommand(command))
                {
                    accepted.Client = new ClientIdentity { Id = entry.ClientId, Name = entry.ClientName };
                    accepted.CorrelationId = correlationId;
                    using var process = Process.GetCurrentProcess();
                    accepted.Responder.ProcessId = process.Id;
                }
                try
                {
                    if (persisted) WriteJournal(entry, waitingApproval);
                    StoreResult(entry, CommandResponseJsonSerializer.Serialize(accepted));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log($"Request {jobId}: it could not be saved to disk ({ex.GetType().Name}). It does not run.");
                    return new(null, "persist_failed", 1000);
                }
            }
            if (waitingApproval) _waitingApproval++;
            else Enqueue(entry);
            _jobs.Add(jobId, entry);
            return new(Snapshot(entry), null, 0);
        }
    }

    private static bool IsDurable(string command) => ActionJobParser.IsAction(command) ||
        command is PackBridgeRoutes.Review or PackBridgeRoutes.Apply or PackBridgeRoutes.Export or PackBridgeRoutes.PrepareFileRun or PackBridgeRoutes.QueueFileRun;

    private static bool IsPlainRead(string command) => !IsDurable(command) &&
        !ControlExecutionPolicy.IsPackCommand(command) && !command.StartsWith("batch-", StringComparison.Ordinal);

    private void Enqueue(Entry entry)
    {
        if (!_clients.TryGetValue(entry.ClientId, out var queue))
        {
            queue = new Queue<Entry>();
            _clients.Add(entry.ClientId, queue);
        }
        if (queue.Count == 0) _rotation.Enqueue(entry.ClientId);
        queue.Enqueue(entry);
    }

    private void WriteJournal(Entry entry, bool waitingApproval)
    {
        if (_resultDirectory is null || !IsDurable(entry.Command)) return;
        var metadata = entry.Command + "\n" + entry.Fingerprint + "\n" +
            Convert.ToBase64String(Encoding.UTF8.GetBytes(entry.TargetDocument ?? ""));
        _writeResult(Path.Combine(_resultDirectory, $"{entry.JobId}.journal"),
            waitingApproval ? metadata + "\nwaiting_approval" : metadata);
    }

    internal JobOrigin? Origin(string jobId)
    {
        lock (_sync) return _jobs.TryGetValue(jobId, out var entry) ? entry.Origin : null;
    }

    internal bool AwaitedApproval(string jobId)
    {
        lock (_sync) return _jobs.TryGetValue(jobId, out var entry) && entry.AwaitedApproval;
    }

    internal bool Approve(string jobId)
    {
        lock (_sync)
        {
            if (!_jobs.TryGetValue(jobId, out var entry) || entry.State != JobState.WaitingApproval) return false;
            entry.State = JobState.Queued;
            _waitingApproval--;
            Enqueue(entry);
            return true;
        }
    }

    internal bool EndApproval(string jobId, string result)
    {
        lock (_sync)
        {
            if (!_jobs.TryGetValue(jobId, out var entry) || entry.State != JobState.WaitingApproval) return false;
            _waitingApproval--;
            entry.State = JobState.Failed;
            entry.CompletedUtc = _clock();
            TryStoreResult(entry, result);
            return true;
        }
    }

    public ScheduledJob? TakeNext(Func<string, string, bool>? canExecute = null)
    {
        lock (_sync)
        {
            EvictExpired();
            if (_running is not null || _rotation.Count == 0) return null;
            var head = _clients[_rotation.Peek()].Peek();
            if (canExecute is not null && !canExecute(head.JobId, head.Command)) return null;
            if (head.AwaitedApproval) WriteJournal(head, false);
            var clientId = _rotation.Dequeue();
            var queue = _clients[clientId];
            var entry = queue.Dequeue();
            if (queue.Count > 0) _rotation.Enqueue(clientId);
            else _clients.Remove(clientId);
            entry.State = JobState.Running;
            _running = entry;
            return Snapshot(entry);
        }
    }

    public void MarkWaiting()
    {
        lock (_sync)
        {
            if (_running is not null) return;
            foreach (var queue in _clients.Values)
                foreach (var entry in queue)
                    if (entry.State == JobState.Queued) entry.State = JobState.WaitingRevit;
        }
    }

    public void MarkCancellable(string jobId)
    {
        lock (_sync)
        {
            if (_running?.JobId == jobId) _running.CanCancel = true;
        }
    }

    internal void SuspendPackRun(string jobId)
    {
        lock (_sync)
        {
            if (_running?.JobId != jobId || _running.Command != PackBridgeRoutes.QueueFileRun)
                throw new InvalidOperationException("The managed run does not own the Revit slot.");
            _running = null;
        }
    }

    internal bool ResumePackRun(string jobId)
    {
        lock (_sync)
        {
            if (!_jobs.TryGetValue(jobId, out var entry) || entry.State != JobState.Running) return false;
            Enqueue(entry);
            return true;
        }
    }

    public void Complete(string jobId, string result, bool success)
    {
        lock (_sync)
        {
            if (_running?.JobId != jobId) throw new InvalidOperationException("The job is not running.");
            if (_running.State != JobState.Abandoned)
                _running.State = _running.CancelRequested && (!success || _running.Command is not (PackBridgeRoutes.Apply or PackBridgeRoutes.QueueFileRun))
                    ? JobState.Cancelled : success ? JobState.Done : JobState.Failed;
            try
            {
                StoreResult(_running, result);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log($"Request {jobId}: the result could not be saved to disk ({ex.GetType().Name}). It is lost if Revit closes.");
            }
            finally
            {
                _running.CompletedUtc ??= _clock();
                _running = null;
            }
        }
    }

    /// <summary>
    /// Cancels a job of this client. With <paramref name="byId"/> the exact ID is also enough to cancel
    /// a read of another client while it waits in the queue, but never once it runs.
    /// </summary>
    public JobCancellation Cancel(string jobId, string clientId, bool isAction = false, bool byId = false)
    {
        lock (_sync)
        {
            EvictExpired();
            if (!_jobs.TryGetValue(jobId, out var entry)) return new(false, null, "Job not found for this client.");
            if (entry.ClientId != clientId && !(isAction && IsDurable(entry.Command) &&
                    !ControlExecutionPolicy.IsPackCommand(entry.Command) && !entry.AwaitedApproval))
            {
                if (!byId || !IsPlainRead(entry.Command)) return new(false, null, "Job not found for this client.");
                if (entry.State == JobState.Running)
                    return new(false, entry.State, "This job of another client is already running and was not interrupted. It will finish, and its result stays available through revit_jobs.");
            }
            if (entry.State == JobState.WaitingApproval)
            {
                _waitingApproval--;
                entry.State = JobState.Cancelled;
                entry.CompletedUtc = _clock();
                return new(true, entry.State, "Job cancelled before approval in Revit.");
            }
            if (entry.State is JobState.Queued or JobState.WaitingRevit)
            {
                clientId = entry.ClientId;
                var queue = _clients[clientId];
                var remaining = queue.Where(item => item != entry).ToArray();
                _clients.Remove(clientId);
                if (remaining.Length > 0) _clients.Add(clientId, new Queue<Entry>(remaining));
                if (remaining.Length == 0)
                {
                    var rotation = _rotation.Where(item => item != clientId).ToArray();
                    _rotation.Clear();
                    foreach (var item in rotation) _rotation.Enqueue(item);
                }
                entry.State = JobState.Cancelled;
                entry.CompletedUtc = _clock();
                return new(true, entry.State, "Queued job cancelled.");
            }
            if (entry.State == JobState.Running &&
                (entry.Command is "execute-code" or "run-tool" or "tag-elements" or PackBridgeRoutes.QueueFileRun ||
                 entry.CanCancel && (!isAction || entry.Command == "process-models")))
            {
                entry.CancelRequested = true;
                return new(true, entry.State, "Cancellation requested; cooperating operations stop at their next cancellation point. Scripts and tagging roll back at that point or on return. Process-models stops before the next model; completed models stay committed.");
            }
            return new(false, entry.State, entry.State == JobState.Running
                ? "A running command cannot be interrupted from outside Revit. It will finish, and its result stays available through revit_jobs."
                : "Job has already finished.");
        }
    }

    public bool IsCancellationRequested(string jobId)
    {
        lock (_sync) return _jobs.TryGetValue(jobId, out var entry) && entry.CancelRequested;
    }

    public void SetCancelledResult(string jobId, string result)
    {
        lock (_sync)
        {
            if (_jobs.TryGetValue(jobId, out var entry) && entry.State == JobState.Cancelled)
                TryStoreResult(entry, result);
        }
    }

    public ScheduledJob? Status(string jobId)
    {
        lock (_sync)
        {
            EvictExpired();
            Restore(jobId);
            return _jobs.TryGetValue(jobId, out var entry) ? Snapshot(entry) : null;
        }
    }

    /// <summary>
    /// The job as one caller may read it. The exact ID is enough, but a pack job is visible only to its own client.
    /// With <paramref name="keep"/> the caller may hand out the ID as a receipt, so a later disconnect no longer cancels the job.
    /// </summary>
    public ScheduledJob? StatusFor(string jobId, string? clientId, bool keep = false)
    {
        lock (_sync)
        {
            if (Status(jobId) is not { } job || job.ClientId != clientId && ControlExecutionPolicy.IsPackCommand(job.Command)) return null;
            if (keep) _jobs[jobId].Kept = true;
            return job;
        }
    }

    /// <summary>True for a queued read of this client whose ID was never handed out as a receipt.</summary>
    public bool CancelsOnDisconnect(string jobId, string clientId)
    {
        lock (_sync)
            return _jobs.TryGetValue(jobId, out var entry) && entry.ClientId == clientId && !entry.Kept &&
                   entry.State is (JobState.Queued or JobState.WaitingRevit) &&
                   !IsDurable(entry.Command) && !ControlExecutionPolicy.IsPackCommand(entry.Command);
    }

    public IReadOnlyList<ScheduledJob> ActiveJobs()
    {
        lock (_sync)
        {
            EvictExpired();
            return _jobs.Values.Where(entry => entry.State is JobState.Queued or JobState.WaitingRevit or JobState.Running or JobState.WaitingApproval)
                .OrderBy(entry => entry.SubmittedUtc).Select(Snapshot).ToArray();
        }
    }

    public IReadOnlyList<ScheduledJob> RecentJobs()
    {
        lock (_sync)
        {
            EvictExpired();
            if (_resultDirectory is not null && Directory.Exists(_resultDirectory))
            {
                foreach (var journalPath in Directory.EnumerateFiles(_resultDirectory, "*.journal")
                             .OrderByDescending(path =>
                             {
                                 var resultPath = Path.ChangeExtension(path, ".json");
                                 return File.GetLastWriteTimeUtc(File.Exists(resultPath) ? resultPath : path);
                             }).Take(100))
                    Restore(Path.GetFileNameWithoutExtension(journalPath));
            }
            return _jobs.Values.Where(entry => IsDurable(entry.Command) ||
                    entry.State is JobState.Queued or JobState.WaitingRevit or JobState.Running or JobState.WaitingApproval)
                .OrderByDescending(entry => entry.CompletedUtc ?? entry.SubmittedUtc).Take(100).Select(Snapshot).ToArray();
        }
    }

    private ScheduledJob Snapshot(Entry entry)
    {
        var position = 0;
        if (entry.State is JobState.Queued or JobState.WaitingRevit)
        {
            var queues = _rotation.Select(clientId => _clients[clientId].ToArray()).ToArray();
            for (var index = 0; index < 16; index++)
                foreach (var queue in queues)
                {
                    if (index >= queue.Length) continue;
                    position++;
                    if (ReferenceEquals(queue[index], entry)) goto Found;
                }
        }
    Found:
        return new(entry.JobId, entry.ClientId, entry.ClientName, entry.Command, entry.Payload,
            entry.SubmittedUtc, entry.State, entry.Result, position, entry.TargetDocument,
            entry.State == JobState.Abandoned ? null : entry.CompletedUtc);
    }

    public void SetBudget(int maxStoredResponses, long maxStoredBytes)
    {
        lock (_sync)
        {
            _maxStoredResponses = maxStoredResponses;
            _maxStoredBytes = maxStoredBytes;
            EvictExpired();
        }
    }

    public bool WasExpired(string jobId)
    {
        lock (_sync) return !_jobs.ContainsKey(jobId) && _expired.TryGet(jobId, out _);
    }

    public IReadOnlyList<ScheduledJob> AbandonUnfinished(string runningResult, string queuedResult)
    {
        lock (_sync)
        {
            var changed = new List<ScheduledJob>();
            foreach (var entry in _jobs.Values)
            {
                if (entry.State is not (JobState.Queued or JobState.WaitingRevit or JobState.Running or JobState.WaitingApproval)) continue;
                var waiting = entry.State == JobState.WaitingApproval || entry.AwaitedApproval && entry.State != JobState.Running;
                var running = entry.State == JobState.Running;
                entry.State = running || waiting ? JobState.Abandoned : JobState.Cancelled;
                TryStoreResult(entry, waiting
                    ? ApprovalAbandoned(entry.Command, entry.JobId, new ClientIdentity { Id = entry.ClientId, Name = entry.ClientName })
                    : running ? runningResult : queuedResult);
                entry.CompletedUtc = _clock();
                changed.Add(Snapshot(entry));
            }
            _clients.Clear();
            _rotation.Clear();
            _waitingApproval = 0;
            return changed;
        }
    }

    private void EvictExpired()
    {
        var cutoff = _clock() - _retention;
        foreach (var entry in _jobs.Values.Where(entry => entry.CompletedUtc < (IsDurable(entry.Command) ? _clock() - TimeSpan.FromHours(24) : cutoff)).ToArray())
            Remove(entry);
        if (_resultDirectory is not null && Directory.Exists(_resultDirectory))
        {
            foreach (var journalPath in Directory.EnumerateFiles(_resultDirectory, "*.journal"))
            {
                var jobId = Path.GetFileNameWithoutExtension(journalPath);
                if (_jobs.ContainsKey(jobId) || !Guid.TryParseExact(jobId, "N", out _)) continue;
                var resultPath = Path.Combine(_resultDirectory, $"{jobId}.json");
                var lastWriteUtc = File.GetLastWriteTimeUtc(File.Exists(resultPath) ? resultPath : journalPath);
                if (lastWriteUtc >= _clock().UtcDateTime.AddHours(-24)) continue;
                _expired.Set(jobId, true);
                RemoveFiles(jobId);
            }
        }
        var completed = _jobs.Values.Where(entry => entry.CompletedUtc is not null)
            .Select(entry => new StoredResponse(entry.JobId, entry.CompletedUtc!.Value,
                entry.Result is null ? 0 : Encoding.UTF8.GetByteCount(entry.Result))).ToArray();
        if (completed.Length == 0) return;
        var evictions = ResponseBudget.SelectEvictions(completed, _maxStoredResponses, _maxStoredBytes);
        foreach (var jobId in evictions) Remove(_jobs[jobId]);
        if (evictions.Count > 0) _log($"Stored response budget evicted {evictions.Count} results.");
    }

    private void Remove(Entry entry)
    {
        _jobs.Remove(entry.JobId);
        _expired.Set(entry.JobId, true);
        if (!IsDurable(entry.Command)) return;
        RemoveFiles(entry.JobId);
    }

    private void RemoveFiles(string jobId)
    {
        if (_resultDirectory is null || !Guid.TryParseExact(jobId, "N", out _)) return;
        foreach (var extension in new[] { "json", "cancel", "journal" })
        {
            try
            {
                File.Delete(Path.Combine(_resultDirectory, $"{jobId}.{extension}"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log($"Request {jobId}: the old {extension} file could not be deleted ({ex.GetType().Name}).");
            }
        }
    }

    public void PublishProgress(string jobId, string response, bool persist = false)
    {
        lock (_sync)
        {
            if (_running?.JobId != jobId) return;
            if (persist)
            {
                TryStoreResult(_running, response);
                return;
            }
            _running.Result = Environment.GetEnvironmentVariable("REVIT_MCP_REDACT_PATHS") == "1"
                ? CommandResponseJsonSerializer.RedactPaths(response)
                : response;
        }
    }

    private void TryStoreResult(Entry entry, string result)
    {
        try
        {
            StoreResult(entry, result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"Request {entry.JobId}: the result could not be saved to disk ({ex.GetType().Name}). It is lost if Revit closes.");
        }
    }

    private static string Fingerprint(string payload)
    {
        using var hash = SHA256.Create();
        using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(payload), XmlDictionaryReaderQuotas.Max);
        var request = XElement.Load(reader);
        request.Element("attempt")?.Remove();
        return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(request.ToString(SaveOptions.DisableFormatting))));
    }

    private void Restore(string jobId)
    {
        if (_jobs.ContainsKey(jobId) || _resultDirectory is null || !Guid.TryParseExact(jobId, "N", out _)) return;
        var journalPath = Path.Combine(_resultDirectory, $"{jobId}.journal");
        if (!File.Exists(journalPath)) return;
        var metadata = File.ReadAllLines(journalPath);
        if (metadata.Length is not (2 or 3) && !(metadata.Length == 4 && metadata[3] == "waiting_approval"))
            throw new IOException("Invalid request journal.");
        var resultPath = Path.Combine(_resultDirectory, $"{jobId}.json");
        var hasResult = File.Exists(resultPath);
        var storedUtc = File.GetLastWriteTimeUtc(hasResult ? resultPath : journalPath);
        if (storedUtc < _clock().UtcDateTime.AddHours(-24))
        {
            _expired.Set(jobId, true);
            return;
        }
        var result = hasResult ? File.ReadAllText(resultPath) : "";
        var finished = ResultEnvelope.TryReadFlags(result, out var success, out var partial) && (!partial || success);
        if (finished && partial)
        {
            // The JSON XML reader tolerates missing closing delimiters.
            var depth = 0;
            var quoted = false;
            var escaped = false;
            foreach (var character in result)
            {
                if (quoted)
                {
                    if (escaped) escaped = false;
                    else if (character == '\\') escaped = true;
                    else if (character == '"') quoted = false;
                }
                else if (character == '"') quoted = true;
                else if (character is '{' or '[') depth++;
                else if (character is '}' or ']')
                {
                    if (--depth < 0) break;
                }
            }
            finished = depth == 0 && !quoted;
        }
        if (!finished)
        {
            var unknown = CommandResponse<string>.Fail(metadata[0],
                "Action outcome unknown after restart. Inspect the affected document before submitting another action.", 0);
            unknown.JobId = jobId;
            result = metadata.Length == 4
                ? ApprovalAbandoned(metadata[0], jobId, ReadApprovalClient(result))
                : CommandResponseJsonSerializer.Serialize(unknown);
        }
        var entry = new Entry(jobId, "recovered", "unknown", metadata[0], "{}", new DateTimeOffset(File.GetLastWriteTimeUtc(journalPath), TimeSpan.Zero))
        {
            Fingerprint = metadata[1],
            TargetDocument = metadata.Length >= 3 && metadata[2].Length > 0
                ? Encoding.UTF8.GetString(Convert.FromBase64String(metadata[2])) : null,
            Result = result,
            State = finished ? success ? JobState.Done : JobState.Failed : JobState.Abandoned,
            CompletedUtc = new DateTimeOffset(storedUtc, TimeSpan.Zero)
        };
        _jobs.Add(jobId, entry);
    }

    private static ClientIdentity? ReadApprovalClient(string result)
    {
        if (result.Length == 0) return null;
        try
        {
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(result), XmlDictionaryReaderQuotas.Max);
            var client = XElement.Load(reader).Element("client");
            return client?.Element("id")?.Value is { Length: > 0 } id
                ? new ClientIdentity { Id = id, Name = client?.Element("name")?.Value ?? "unknown" }
                : null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static string ApprovalAbandoned(string command, string jobId, ClientIdentity? client)
    {
        var response = CommandResponse<string>.Fail(command, "Approval was pending when Revit stopped. Nothing ran.", 0);
        response.Error = "abandoned";
        response.JobId = jobId;
        response.Client = client;
        return CommandResponseJsonSerializer.Serialize(response);
    }

    private void StoreResult(Entry entry, string result)
    {
        if (Environment.GetEnvironmentVariable("REVIT_MCP_REDACT_PATHS") == "1")
            result = CommandResponseJsonSerializer.RedactPaths(result);
        entry.Result = result;
        if (_resultDirectory is null || !IsDurable(entry.Command)) return;
        // Submit validates the id first, so this guard is defense in depth.
        if (!Guid.TryParseExact(entry.JobId, "N", out _))
            throw new ArgumentException("A persisted job id must be a GUID.");
        _writeResult(Path.Combine(_resultDirectory, $"{entry.JobId}.json"), result);
    }

    private sealed class Entry(string jobId, string clientId, string clientName, string command,
        string payload, DateTimeOffset submittedUtc)
    {
        public string JobId { get; } = jobId;
        public string ClientId { get; } = clientId;
        public string ClientName { get; } = clientName;
        public string Command { get; } = command;
        public string Payload { get; } = payload;
        public string? TargetDocument { get; init; }
        public JobOrigin? Origin { get; init; }
        public bool AwaitedApproval { get; init; }
        public string Fingerprint { get; init; } = JobScheduler.Fingerprint(payload);
        public DateTimeOffset SubmittedUtc { get; } = submittedUtc;
        public DateTimeOffset? CompletedUtc { get; set; }
        public JobState State { get; set; } = JobState.Queued;
        public string? Result { get; set; }
        public bool CancelRequested { get; set; }
        public bool CanCancel { get; set; }
        public bool Kept { get; set; }
    }
}
