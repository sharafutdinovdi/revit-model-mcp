using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Serialization;
using RevitModelMcp.Output;
using RevitModelMcp.Policy;

namespace RevitModelMcp.Control;

internal sealed class HttpChannel : IDisposable
{
    private const long MaxJobBytes = 1024 * 1024;
    private static readonly HttpClient ProbeClient = new(new HttpClientHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(3)
    };
    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<string, HttpJob> _jobs = new();
    private readonly ToolsetSettingsStore _toolsetSettings = new(ToolsetSettingsStore.DefaultPath);
    private readonly ControlChannel _channel;
    private readonly Action _requestExecution;
    private readonly HttpSettings _settings;
    private readonly string _version;
    private readonly int _processId = Process.GetCurrentProcess().Id;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly DrainGate _gate = new();
    private int _disposed;
    private long _unauthorizedLogTicks;
    private volatile bool _closing;
    private Timer? _cleanup;
    private volatile string _documentName = string.Empty;

    public HttpChannel(ControlChannel channel, Action requestExecution, string version, HttpSettings settings)
    {
        _channel = channel;
        _requestExecution = requestExecution;
        _version = version;
        _settings = settings;
        _channel.Scheduler.SetBudget(_settings.Limits.MaxStoredResponses, _settings.Limits.MaxStoredBytes);
    }

    public int? BoundPort { get; private set; }
    public HttpListenerStatus Status { get; private set; } = HttpListenerStatus.DisabledBySettings();
    public event Action<HttpListenerStatus>? StatusChanged;

    public void UpdateDocument(string? name) => _documentName = name ?? string.Empty;

    public void Start()
    {
        if (!_settings.HttpEnabled) return;
        var prefix = $"http://{(_settings.HttpBind == "0.0.0.0" ? "+" : _settings.HttpBind)}:{_settings.HttpPort}/";
        _listener.Prefixes.Add(prefix);
        try
        {
            _listener.Start();
            BoundPort = _settings.HttpPort;
            Status = HttpListenerStatus.Started();
            StatusChanged?.Invoke(Status);
            _cleanup = new Timer(_ => RemoveExpiredResults(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            _ = Task.Run(ListenAsync);
            _ = Task.Run(ProbeAsync);
            PluginLog.Info($"HTTP is on at {prefix}.");
        }
        catch (HttpListenerException exception) when (exception.NativeErrorCode == 5)
        {
            Status = HttpListenerStatus.FromStartFailure(exception.NativeErrorCode, prefix);
            StatusChanged?.Invoke(Status);
            using var identity = WindowsIdentity.GetCurrent();
            PluginLog.Warn($"HTTP listener NOT started: access denied for '{prefix}'. Run once from an elevated command prompt: netsh http add urlacl url={prefix} user=\"{identity.Name}\"");
        }
        catch (HttpListenerException exception)
        {
            Status = HttpListenerStatus.FromStartFailure(exception.NativeErrorCode, prefix);
            StatusChanged?.Invoke(Status);
            PluginLog.Warn($"HTTP is off in this Revit: {prefix} is in use or not available " +
                $"({exception.GetType().Name}: {exception.Message}). Another open Revit may use it.");
        }
    }

    private async Task ProbeAsync()
    {
        try
        {
            int? statusCode = null;
            string? exceptionTypeName = null;
            string? nonce = null;
            string? proof = null;
            using var random = RandomNumberGenerator.Create();
            var nonceBytes = new byte[32];
            var host = _settings.HttpBind == "0.0.0.0" ? "127.0.0.1" : _settings.HttpBind;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (_shutdown.IsCancellationRequested || _closing) return;
                statusCode = null;
                exceptionTypeName = null;
                proof = null;
                random.GetBytes(nonceBytes);
                nonce = Convert.ToBase64String(nonceBytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{host}:{_settings.HttpPort}/health");
                    request.Headers.Add("X-RevitMcp-Nonce", nonce);
                    using var response = await ProbeClient.SendAsync(request,
                        HttpCompletionOption.ResponseHeadersRead, _shutdown.Token).ConfigureAwait(false);
                    statusCode = (int)response.StatusCode;
                    if (response.Headers.TryGetValues("X-RevitMcp-Proof", out var proofs))
                        proof = proofs.SingleOrDefault();
                }
                catch (Exception exception)
                {
                    exceptionTypeName = exception.GetType().Name;
                }
                if (!HttpListenerStatus.FromSelfProbe(statusCode, exceptionTypeName, _settings.Token, nonce, proof).IsFailed) break;
                if (attempt < 2)
                    await Task.Delay(1000, _shutdown.Token).ConfigureAwait(false);
            }
            if (_shutdown.IsCancellationRequested || _closing) return;
            Status = HttpListenerStatus.FromSelfProbe(statusCode, exceptionTypeName, _settings.Token, nonce, proof);
            StatusChanged?.Invoke(Status);
            if (Status.IsFailed)
                PluginLog.Warn($"HTTP started but does not answer: {Status.Reason}.{(statusCode == 503 ? $" A wildcard reservation for the same port (http://+:{_settings.HttpPort}/) also causes this; remove it with netsh http delete urlacl url=http://+:{_settings.HttpPort}/." : string.Empty)}");
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (_shutdown.IsCancellationRequested) return;
            PluginLog.Warn($"HTTP started but the check failed ({exception.GetType().Name}).");
        }
    }

    private async Task ListenAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            try
            {
                var context = await _listener.GetContextAsync().ConfigureAwait(false);
                // Health requests (including the self-probe) are trivial and never counted as in-flight work.
                if (context.Request.HttpMethod == "GET" && context.Request.Url?.AbsolutePath == "/health")
                {
                    _ = Task.Run(() => HandleAsync(context));
                    continue;
                }
                var scope = _gate.TryEnter();
                if (scope is null)
                {
                    try
                    {
                        await JsonAsync(context, 503, new() { ["error"] = "shutting_down" }).ConfigureAwait(false);
                        context.Response.Close();
                    }
                    catch (Exception) { context.Response.Abort(); }
                    continue;
                }
                _ = Task.Run(async () =>
                {
                    using (scope) await HandleAsync(context).ConfigureAwait(false);
                });
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException)
            {
                if (!_shutdown.IsCancellationRequested) PluginLog.Error("HTTP stopped. It stays off until Revit restarts.", exception);
                return;
            }
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            // HTTP.sys prefixes match Host headers; the local address also constrains the interface.
            if (_settings.HttpBind != "0.0.0.0" &&
                !Equals(context.Request.LocalEndPoint.Address, IPAddress.Parse(_settings.HttpBind)))
            {
                await JsonAsync(context, 403, new() { ["error"] = "This network interface is disabled." }).ConfigureAwait(false);
                return;
            }
            var headerStatus = HttpRequestPolicy.ValidateHeaders(_settings.HttpBind, _settings.HttpPort,
                context.Request.LocalEndPoint.Address, context.Request.Headers["Host"], context.Request.Headers["Origin"],
                context.Request.HasEntityBody, context.Request.ContentType);
            if (headerStatus != 0)
            {
                context.Response.KeepAlive = false;
                await JsonAsync(context, headerStatus, new() { ["error"] = HttpRequestPolicy.RefusalReason(headerStatus) }).ConfigureAwait(false);
                return;
            }
            var path = context.Request.Url!.AbsolutePath;
            var method = context.Request.HttpMethod;
            var authorization = context.Request.Headers["Authorization"];
            var isHealthProbe = false;
            if (method == "GET" && path == "/health" &&
                HealthProof.TryCompute(_settings.Token, context.Request.Headers["X-RevitMcp-Nonce"], out var proof))
            {
                context.Response.Headers["X-RevitMcp-Proof"] = proof;
                isHealthProbe = authorization is null;
            }
            if (!HttpRequestPolicy.Authenticated(_settings.Token, authorization))
            {
                // A client checks the add-in without a key first. This is not a wrong key.
                if (!isHealthProbe) LogUnauthorized();
                context.Response.AddHeader("WWW-Authenticate", "Bearer");
                await JsonAsync(context, 401, new() { ["error"] = "A valid bearer token is required." }).ConfigureAwait(false);
                return;
            }
            if (method == "GET" && path == "/health")
            {
                var enabledToolsets = _toolsetSettings.Load(out var toolsetDiagnostic);
                var health = new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["revitVersion"] = _version,
                    ["addinVersion"] = Application.AddinVersion,
                    ["protocolVersion"] = Application.ProtocolVersion,
                    ["commands"] = _channel.HasPackRoutes
                        ? Application.SupportedCommands.Concat(ControlExecutionPolicy.PackCommands).Distinct(StringComparer.Ordinal).ToArray()
                        : Application.SupportedCommands,
                    ["documentName"] = _documentName,
                    ["processId"] = _processId,
                    ["startedUtc"] = ChannelDirectory.StartedUtc,
                    ["readOnly"] = ActionCommandExecutor.ReadOnlyLock.State,
                    ["policy"] = Consent.ConsentSession.Summary()
                };
                if (toolsetDiagnostic is null) health["enabledToolsets"] = enabledToolsets;
                await JsonAsync(context, 200, health).ConfigureAwait(false);
                return;
            }
            if (method == "GET" && path.StartsWith("/jobs/", StringComparison.Ordinal))
            {
                RemoveExpiredResults();
                if (!_jobs.TryGetValue(path.Substring(6), out var existing))
                {
                    var stored = _channel.Scheduler.Status(path.Substring(6));
                    if (stored is not null && ActionJobParser.IsAction(stored.Command))
                        await SendStatusAsync(context, stored.JobId, null).ConfigureAwait(false);
                    else if (_channel.Scheduler.WasExpired(path.Substring(6)))
                        await ExpiredAsync(context, path.Substring(6)).ConfigureAwait(false);
                    else
                        await JsonAsync(context, 404, new() { ["error"] = "Job not found or expired." }).ConfigureAwait(false);
                    return;
                }
                if (ControlExecutionPolicy.IsPackCommand(existing.Command.Command) &&
                    !string.Equals(context.Request.Headers["X-Model-MCP-Client-Id"], existing.Command.ClientId, StringComparison.Ordinal))
                {
                    await JsonAsync(context, 404, new() { ["error"] = "Job not found or expired." }).ConfigureAwait(false);
                    return;
                }
                await SendStatusAsync(context, existing, 0).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path.StartsWith("/jobs/", StringComparison.Ordinal) && path.EndsWith("/cancel", StringComparison.Ordinal))
            {
                var jobId = path.Substring(6, path.Length - 13);
                var payload = await ReadBodyAsync(context).ConfigureAwait(false);
                if (payload is null) return;
                var request = ControlJobParser.Parse(payload);
                if (ActionCommandExecutor.ReadOnlyMode)
                {
                    await JsonAsync(context, 403, new() { ["error"] = PolicyProvider.ReadOnlyMessage, ["correlationId"] = request.CorrelationId ?? string.Empty }).ConfigureAwait(false);
                    return;
                }
                var cancellation = _channel.CancelJob(jobId, request.ClientId);
                await JsonAsync(context, cancellation.State is null ? 404 : 200, new()
                {
                    ["cancelled"] = cancellation.Cancelled,
                    ["state"] = cancellation.State is null ? "unknown" : ControlChannel.StateName(cancellation.State.Value),
                    ["message"] = cancellation.Message
                }).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path == "/jobs")
            {
                if (!TryTimeout(context, out var timeout)) return;
                var payload = await ReadBodyAsync(context).ConfigureAwait(false);
                if (payload is null) return;
                var job = await SubmitAsync(context, ControlJobParser.Parse(payload), payload).ConfigureAwait(false);
                if (job is not null) await SendStatusAsync(context, job, timeout).ConfigureAwait(false);
                return;
            }
            if (method == "GET" && path.StartsWith("/views/", StringComparison.Ordinal) && path.EndsWith("/image", StringComparison.Ordinal))
            {
                var pixel = 1600;
                var parameter = context.Request.QueryString["pixel"];
                if (parameter is not null && (!int.TryParse(parameter, out pixel) || pixel is < 32 or > 4000))
                {
                    await JsonAsync(context, 400, new() { ["error"] = "pixel must be between 32 and 4000; Revit rejects smaller images." }).ConfigureAwait(false);
                    return;
                }
                var name = Uri.UnescapeDataString(path.Substring(7, path.Length - 13));
                var payload = new Dictionary<string, object>
                {
                    ["command"] = "export-view",
                    ["view"] = name,
                    ["pixelSize"] = pixel,
                    ["zoomToFit"] = true
                };
                if (context.Request.QueryString["document"] is { } document) payload["targetDocument"] = document;
                HttpJob? job;
                if (context.Request.QueryString["jobId"] is { } jobId)
                {
                    RemoveExpiredResults();
                    if (!_jobs.TryGetValue(jobId, out job) || job.Command.Kind != ControlJobKind.ExportView ||
                        job.Command.View != name || job.Command.PixelSize != pixel ||
                        job.Command.TargetDocument != context.Request.QueryString["document"])
                    {
                        if (_channel.Scheduler.WasExpired(jobId))
                            await ExpiredAsync(context, jobId).ConfigureAwait(false);
                        else
                            await JsonAsync(context, 404, new() { ["error"] = "Matching image job not found or expired." }).ConfigureAwait(false);
                        return;
                    }
                }
                else
                {
                    var serialized = ControlPayloadJsonSerializer.Serialize(payload);
                    job = await SubmitAsync(context, ControlJobParser.Parse(serialized), serialized).ConfigureAwait(false);
                }
                if (job is null) return;
                if (!await WaitAsync(job, 120).ConfigureAwait(false))
                {
                    await JsonAsync(context, 202, new() { ["jobId"] = job.Id, ["correlationId"] = job.Command.CorrelationId ?? string.Empty }).ConfigureAwait(false);
                    return;
                }
                var result = await job.Completion.ConfigureAwait(false);
                if (!ResultEnvelope.TryReadFlags(result, out var success, out _) || !success)
                {
                    await BytesAsync(context, 422, Encoding.UTF8.GetBytes(result), "application/json").ConfigureAwait(false);
                    return;
                }
                string? fileName = null;
                using (var reader = JsonReaderWriterFactory.CreateJsonReader(
                           Encoding.UTF8.GetBytes(result), System.Xml.XmlDictionaryReaderQuotas.Max))
                {
                    reader.MoveToContent();
                    reader.ReadStartElement();
                    while (reader.MoveToContent() == System.Xml.XmlNodeType.Element)
                    {
                        if (reader.LocalName == "data")
                        {
                            using var dataReader = reader.ReadSubtree();
                            dataReader.Read();
                            dataReader.ReadStartElement();
                            while (dataReader.MoveToContent() == System.Xml.XmlNodeType.Element)
                            {
                                if (dataReader.LocalName == "fileName")
                                {
                                    fileName = dataReader.ReadElementContentAsString();
                                    break;
                                }
                                dataReader.Skip();
                            }
                            break;
                        }
                        reader.Skip();
                    }
                }
                if (string.IsNullOrEmpty(fileName) || Path.GetFileName(fileName) != fileName)
                    throw new InvalidDataException("Invalid image artifact name.");
                var imagePath = Path.Combine(ChannelDirectory.OutputDirectory, fileName);
                var bytes = File.ReadAllBytes(imagePath);
                job.ImagePath = imagePath;
                context.Response.Headers["X-Revit-Job-Id"] = job.Id;
                await BytesAsync(context, 200, bytes, "image/png").ConfigureAwait(false);
                return;
            }
            await JsonAsync(context, 404, new() { ["error"] = "Endpoint not found." }).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Request headers, bodies and exception messages may contain credentials.
            PluginLog.Warn($"HTTP request {RouteName(context.Request)} failed ({exception.GetType().Name}).");
            try { await JsonAsync(context, 500, new() { ["error"] = "HTTP request failed; check the add-in log." }).ConfigureAwait(false); }
            catch (Exception responseException)
            {
                PluginLog.Debug($"The HTTP error answer could not be sent ({responseException.GetType().Name}).");
                context.Response.Abort();
            }
        }
        finally
        {
            context.Response.Close();
        }
    }

    private async Task<string?> ReadBodyAsync(HttpListenerContext context)
    {
        if (context.Request.ContentLength64 > MaxJobBytes)
        {
            await JsonAsync(context, 413, new() { ["error"] = "Job exceeds 1 MiB." }).ConfigureAwait(false);
            return null;
        }
        var result = await BoundedBodyReader.ReadAsync(context.Request.InputStream, MaxJobBytes,
            TimeSpan.FromSeconds(_settings.RequestReadTimeoutSeconds), _shutdown.Token).ConfigureAwait(false);
        if (result.Status == BodyReadStatus.TooLarge)
        {
            await JsonAsync(context, 413, new() { ["error"] = "Job exceeds 1 MiB." }).ConfigureAwait(false);
            return null;
        }
        if (result.Status == BodyReadStatus.TimedOut)
        {
            context.Response.KeepAlive = false;
            await JsonAsync(context, 408, new()
            {
                ["error"] = "request_timeout",
                ["message"] = $"The request body was not received within {_settings.RequestReadTimeoutSeconds} seconds."
            }).ConfigureAwait(false);
            return null;
        }
        if (!StrictUtf8.TryDecode(result.Body, out var text))
        {
            await JsonAsync(context, 400, new()
            {
                ["error"] = "invalid_request",
                ["message"] = "The request body is not valid UTF-8."
            }).ConfigureAwait(false);
            return null;
        }
        return text;
    }

    private Task ExpiredAsync(HttpListenerContext context, string jobId)
    {
        context.Response.Headers["X-Revit-Job-Id"] = jobId;
        return JsonAsync(context, 410, new()
        {
            ["error"] = "expired",
            ["retryable"] = false,
            ["jobId"] = jobId,
            ["message"] = "The result expired or was evicted and cannot be fetched again. Do not retry polling this job; if it was an action, inspect the model before resubmitting."
        });
    }


    private static bool TryTimeout(HttpListenerContext context, out int timeout)
    {
        timeout = 120;
        var value = context.Request.QueryString["timeout"];
        if (value is null) return true;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out timeout) && timeout is >= 0 and <= 600) return true;
        context.Response.StatusCode = 400;
        context.Response.ContentType = "application/json";
        var bytes = Encoding.UTF8.GetBytes("{\"error\":\"timeout must be between 0 and 600 seconds.\"}");
        context.Response.OutputStream.Write(bytes, 0, bytes.Length);
        return false;
    }

    /// <summary>A wrong key can come with every poll of a client, so the log gets one line per minute. The key is never written.</summary>
    private void LogUnauthorized()
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _unauthorizedLogTicks);
        if (now - last < TimeSpan.TicksPerMinute || Interlocked.CompareExchange(ref _unauthorizedLogTicks, now, last) != last) return;
        PluginLog.Warn("HTTP request refused: the access key is missing or wrong. More such requests in this minute are not logged.");
    }

    /// <summary>A fixed name, because a URL can hold data of the caller.</summary>
    private static string RouteName(HttpListenerRequest request)
    {
        var path = request.Url?.AbsolutePath ?? string.Empty;
        return path == "/health" || path == "/jobs" ? path :
            path.StartsWith("/jobs/", StringComparison.Ordinal) ? "/jobs/{id}" :
            path.StartsWith("/views/", StringComparison.Ordinal) ? "/views/{name}/image" : "to an unknown address";
    }

    private async Task<HttpJob?> SubmitAsync(HttpListenerContext context, ControlJobParseResult command, string payload)
    {
        RemoveExpiredResults();
        if (_channel.AdmissionRefusal(command, JobOrigin.Http) is string refusal)
        {
            ControlChannel.LogRefused(command, JobOrigin.Http, refusal);
            await JsonAsync(context, 403, new() { ["error"] = refusal, ["correlationId"] = command.CorrelationId ?? string.Empty }).ConfigureAwait(false);
            return null;
        }
        var submitted = _channel.SubmitTransport(command, payload, JobOrigin.Http, out var completion);
        if (submitted.Job is null)
        {
            var body = new Dictionary<string, object>
            {
                ["error"] = submitted.Error ?? "submission_failed",
                ["retryAfterMs"] = submitted.RetryAfterMs
            };
            if (JobScheduler.SubmissionMessage(submitted.Error) is { } message) body["message"] = message;
            ControlChannel.LogRefused(command, JobOrigin.Http, JobScheduler.SubmissionMessage(submitted.Error) ?? submitted.Error ?? "not given.");
            await JsonAsync(context, submitted.Error switch { "queue_full" => 429, "persist_failed" => 503, _ => 400 }, body).ConfigureAwait(false);
            return null;
        }
        var job = new HttpJob(submitted.Job.JobId, command, completion!);
        _jobs[job.Id] = job;
        _ = MarkCompletedAsync(job);
        _requestExecution();
        return job;
    }

    private static async Task MarkCompletedAsync(HttpJob job)
    {
        await job.Completion.ConfigureAwait(false);
        Interlocked.Exchange(ref job.CompletedTicks, DateTime.UtcNow.Ticks);
    }

    private async Task<bool> WaitAsync(HttpJob job, int seconds)
    {
        if (job.Completion.IsCompleted) return true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        var delay = Task.Delay(TimeSpan.FromSeconds(seconds), timeout.Token);
        var completed = await Task.WhenAny(job.Completion, delay).ConfigureAwait(false) == job.Completion;
        timeout.Cancel();
        return completed;
    }

    private async Task SendStatusAsync(HttpListenerContext context, HttpJob job, int seconds)
    {
        await WaitAsync(job, seconds).ConfigureAwait(false);
        await SendStatusAsync(context, job.Id, job.Command.CorrelationId).ConfigureAwait(false);
    }

    private async Task SendStatusAsync(HttpListenerContext context, string jobId, string? correlationId)
    {
        context.Response.Headers["X-Revit-Job-Id"] = jobId;
        var status = _channel.Scheduler.Status(jobId);
        if (status is null)
        {
            if (_channel.Scheduler.WasExpired(jobId))
                await ExpiredAsync(context, jobId).ConfigureAwait(false);
            else
                await JsonAsync(context, 404, new() { ["error"] = "Job not found or expired." }).ConfigureAwait(false);
            return;
        }
        var result = new Dictionary<string, object>
        {
            ["jobId"] = status.JobId,
            ["state"] = ControlChannel.StateName(status.State),
            ["position"] = status.Position,
            ["correlationId"] = correlationId ?? string.Empty
        };
        var json = ControlPayloadJsonSerializer.Serialize(result);
        if (status.Result is not null)
            json = json.Substring(0, json.Length - 1) + ",\"result\":" + status.Result + "}";
        await BytesAsync(context, status.State is JobState.Done or JobState.Failed or JobState.Cancelled or JobState.Abandoned ? 200 : 202,
            Encoding.UTF8.GetBytes(json), "application/json").ConfigureAwait(false);
    }

    private void RemoveExpiredResults()
    {
        _channel.Scheduler.ActiveJobs();
        var now = DateTime.UtcNow;
        var actionCutoff = now.AddHours(-24).Ticks;
        var readCutoff = now.AddMinutes(-10).Ticks;
        foreach (var entry in _jobs)
        {
            var completed = Interlocked.Read(ref entry.Value.CompletedTicks);
            var cutoff = ActionJobParser.IsAction(entry.Value.Command.Command) ? actionCutoff : readCutoff;
            if (!_channel.Scheduler.WasExpired(entry.Key) && (completed == 0 || completed >= cutoff)) continue;
            if (_jobs.TryRemove(entry.Key, out var removed) && removed.ImagePath is not null)
            {
                try { File.Delete(removed.ImagePath); }
                catch (IOException) { PluginLog.Debug("Expired HTTP image could not be deleted."); }
                catch (UnauthorizedAccessException) { PluginLog.Debug("Expired HTTP image could not be deleted."); }
            }
        }
    }

    private static Task JsonAsync(HttpListenerContext context, int status, Dictionary<string, object> payload) =>
        BytesAsync(context, status, Encoding.UTF8.GetBytes(ControlPayloadJsonSerializer.Serialize(payload)), "application/json");

    private static async Task BytesAsync(HttpListenerContext context, int status, byte[] bytes, string contentType)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = contentType;
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _closing = true;
        _gate.Close();
        // Queued jobs become cancelled ("Revit is closing") and waiting long-polls are released with their job state
        // while the listener still accepts connections, so every open request is answered before the listener stops.
        _channel.Shutdown();
        var drained = _gate.WaitDrained(TimeSpan.FromSeconds(_settings.ShutdownDrainSeconds));
        if (!drained) PluginLog.Warn($"Revit closed while {_gate.Active} HTTP requests were still open.");
        try { if (_listener.IsListening) _listener.Stop(); }
        catch (ObjectDisposedException) { }
        _shutdown.Cancel();
        _cleanup?.Dispose();
        _listener.Close();
        if (drained) _shutdown.Dispose();
    }

    private sealed class HttpJob(string id, ControlJobParseResult command, Task<string> completion)
    {
        public string Id { get; } = id;
        public ControlJobParseResult Command { get; } = command;
        public Task<string> Completion { get; } = completion;
        public long CompletedTicks;
        public string? ImagePath;
    }
}

[DataContract]
internal sealed record HttpSettings
{
    [DataMember(Name = "httpEnabled", Order = 1)] public bool HttpEnabled { get; set; } = false;
    [DataMember(Name = "httpBind", Order = 2)] public string HttpBind { get; set; } = "127.0.0.1";
    [DataMember(Name = "httpPort", Order = 3)] public int HttpPort { get; set; } = 53110;
    [DataMember(Name = "token", Order = 4)] public string Token { get; set; } = string.Empty;
    [DataMember(Name = "showActivityPaneOnAction", Order = 5)] public bool ShowActivityPaneOnAction { get; set; } = true;
    [DataMember(Name = "tabActivityHighlight", Order = 13)] public bool TabActivityHighlight { get; set; } = true;
    [DataMember(Name = "trustedNetworkRoots", Order = 6)] public string[] TrustedNetworkRoots { get; set; } = [];
#if !STORE_CHANNEL
    [DataMember(Name = "updateCheck", Order = 7)] public bool UpdateCheck { get; set; } = true;
    [DataMember(Name = "updateMode", Order = 12, EmitDefaultValue = false)] public string? UpdateMode { get; set; }
#endif
    [DataMember(Name = "maxStoredResponses", Order = 8)] public int MaxStoredResponses { get; set; } = HttpLimits.DefaultMaxStoredResponses;
    [DataMember(Name = "maxStoredBytes", Order = 9)] public long MaxStoredBytes { get; set; } = HttpLimits.DefaultMaxStoredBytes;
    [DataMember(Name = "requestReadTimeoutSeconds", Order = 10)] public int RequestReadTimeoutSeconds { get; set; } = HttpLimits.DefaultRequestReadTimeoutSeconds;
    [DataMember(Name = "shutdownDrainSeconds", Order = 11)] public int ShutdownDrainSeconds { get; set; } = HttpLimits.DefaultShutdownDrainSeconds;

    public HttpLimits Limits => new(MaxStoredResponses, MaxStoredBytes, RequestReadTimeoutSeconds, ShutdownDrainSeconds);

    [OnDeserializing]
    private void SetDefaults(StreamingContext context)
    {
        HttpEnabled = false;
        HttpBind = "127.0.0.1";
        HttpPort = 53110;
        Token = string.Empty;
        ShowActivityPaneOnAction = true;
        TabActivityHighlight = true;
        TrustedNetworkRoots = [];
#if !STORE_CHANNEL
        UpdateCheck = true;
#endif
        MaxStoredResponses = HttpLimits.DefaultMaxStoredResponses;
        MaxStoredBytes = HttpLimits.DefaultMaxStoredBytes;
        RequestReadTimeoutSeconds = HttpLimits.DefaultRequestReadTimeoutSeconds;
        ShutdownDrainSeconds = HttpLimits.DefaultShutdownDrainSeconds;
    }

    public static HttpSettings Load(string? directory = null)
    {
        directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RevitModelMcp");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "settings.json");
        var serializer = new DataContractJsonSerializer(typeof(HttpSettings));
        HttpSettings settings;
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        using var identity = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        var rights = FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.ChangePermissions;
#if NETFRAMEWORK
        using (var stream = new FileStream(path, FileMode.OpenOrCreate, rights, FileShare.None, 4096, FileOptions.None, security))
#else
        using (var stream = new FileInfo(path).Create(FileMode.OpenOrCreate, rights, FileShare.None, 4096, FileOptions.None, security))
#endif
        {
            stream.SetAccessControl(security);
            if (stream.Length == 0)
            {
                settings = new HttpSettings();
            }
            else
            {
                var content = new byte[stream.Length];
                var offset = 0;
                while (offset < content.Length)
                {
                    var count = stream.Read(content, offset, content.Length - offset);
                    if (count == 0) throw new EndOfStreamException();
                    offset += count;
                }
                using var jsonStream = new MemoryStream(Utf8Bom.Strip(content));
                settings = (HttpSettings)serializer.ReadObject(jsonStream)!;
            }
            if (string.IsNullOrWhiteSpace(settings.Token))
            {
                var bytes = new byte[32];
                using var random = RandomNumberGenerator.Create();
                random.GetBytes(bytes);
                settings.Token = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                stream.Position = 0;
                serializer.WriteObject(stream, settings);
                stream.SetLength(stream.Position);
            }
        }
        return settings;
    }

    /// <summary>Applies the environment variables, then the optional policy HttpEnabled value, so a policy value always wins over the environment.</summary>
    public void ApplyHttpOverrides(bool? policyHttpEnabled = null)
    {
        var enabled = Environment.GetEnvironmentVariable("REVIT_MCP_HTTP_ENABLED");
        if (!string.IsNullOrWhiteSpace(enabled))
            HttpEnabled = enabled switch { "0" => false, "1" => true, _ => throw new InvalidDataException("REVIT_MCP_HTTP_ENABLED must be 0 or 1.") };
        HttpEnabled = policyHttpEnabled ?? HttpEnabled;
        var bind = Environment.GetEnvironmentVariable("REVIT_MCP_HTTP_BIND");
        if (!string.IsNullOrWhiteSpace(bind))
            HttpBind = bind;
        var port = Environment.GetEnvironmentVariable("REVIT_MCP_HTTP_PORT");
        if (!string.IsNullOrWhiteSpace(port))
            HttpPort = int.TryParse(port, out var parsed) ? parsed : 0;
        var token = Environment.GetEnvironmentVariable("REVIT_MCP_TOKEN");
        if (!string.IsNullOrWhiteSpace(token))
        {
            if (token.Length < 32)
                throw new InvalidDataException("REVIT_MCP_TOKEN must be at least 32 characters.");
            Token = token;
        }
        if (!IPAddress.TryParse(HttpBind, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new InvalidDataException("httpBind must be an IPv4 interface address, or explicitly 0.0.0.0.");
        if (HttpPort is < 1 or > 65535) throw new InvalidDataException("httpPort must be between 1 and 65535.");
        if (string.IsNullOrWhiteSpace(Token) || Token.Any(char.IsControl))
            throw new InvalidDataException("The HTTP token must be nonempty and contain no control characters.");
        if (Limits.Validate() is { } limitError) throw new InvalidDataException(limitError);
    }
}
