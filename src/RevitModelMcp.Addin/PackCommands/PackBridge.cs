using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Autodesk.Revit.UI;
using RevitModelMcp.Capture;
using RevitModelMcp.Consent;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Output;
using RevitModelMcp.Policy;

namespace RevitModelMcp.PackCommands;

internal sealed partial class PackBridge : IDisposable
{
    private static readonly HashSet<string> EnvelopeFields = new(StringComparer.Ordinal)
        { "command", "jobId", "clientId", "clientName", "correlationId", "attempt", "targetProcessId", "targetDocument" };
    private readonly PackTransfers _transfers = new();
    private readonly PackBridgeHandlers _handlers;

    internal PackBridge() => _handlers = new(new PackCatalogueBackend(), _transfers);

    internal bool Available => true;

    internal string? Refusal(ControlJobParseResult parsed, JobOrigin origin)
    {
        try
        {
            if (parsed.ClientId == "unknown") return "Pack requests require a client identity.";
            if (ConsentSession.IsBatchWorker) return PolicyProvider.ReadOnlyMessage;
            var operation = parsed.Command;
            if (operation == PackBridgeRoutes.Apply) _ = Read<PackApplyRequest>(parsed);
            var code = ControlExecutionPolicy.IsManagedRun(operation);
            if (code && origin == JobOrigin.Http) return "Managed file runs are unavailable over HTTP.";
            if (operation == PackBridgeRoutes.Review)
            {
                var review = Read<PackReviewRequest>(parsed);
                code = review.Operation == "install";
                if (review.Operation is "install" or "remove" && ActionCommandExecutor.ReadOnlyMode) return PolicyProvider.ReadOnlyMessage;
                if (review.Operation == "remove") return ConsentSession.Refusal("delete-tool");
            }
            if (operation == PackBridgeRoutes.Apply && ActionCommandExecutor.ReadOnlyMode) return PolicyProvider.ReadOnlyMessage;
            if (code)
            {
                var refusal = ConsentSession.ExecutionRefusal(operation == PackBridgeRoutes.Review ? "save-tool" : "run-tool", origin);
                if (refusal is not null) return refusal;
            }
            if (operation == PackBridgeRoutes.Apply && origin == JobOrigin.Http && ConsentSession.Mode == CodeConsentMode.Ask)
                return CodeConsent.AskRefusal("save-tool", origin, false);
            return null;
        }
        catch (Exception exception) when (exception is InvalidDataException or SerializationException or XmlException or ArgumentException)
        {
            return "Invalid pack bridge request.";
        }
    }

    internal bool NeedsConsent(ControlJobParseResult parsed, JobOrigin origin) => parsed.Command == PackBridgeRoutes.PrepareFileRun ||
        parsed.Command == PackBridgeRoutes.Apply && _handlers.ApplyNeedsConsent(Read<PackApplyRequest>(parsed), new(parsed.ClientId, origin));

    internal ConsentReview PrepareConsent(UIApplication application, ControlJobParseResult parsed, JobOrigin origin)
    {
        if (application.Application.IsJournalPlaying()) throw new InvalidOperationException("Approval is unavailable during journal playback.");
        var scope = new PackBridgeScope(parsed.ClientId, origin);
        return parsed.Command switch
        {
            PackBridgeRoutes.Apply => _handlers.ReviewApply(application, scope, Read<PackApplyRequest>(parsed)),
            PackBridgeRoutes.PrepareFileRun => _handlers.ReviewRun(application, scope, ReadRunRequest(parsed)),
            _ => throw new InvalidOperationException("This pack route does not request approval in Revit.")
        };
    }

    internal void Execute(UIApplication application, ControlJobParseResult parsed, ScheduledJob job, JobOrigin origin,
        DateTimeOffset startedAt, Action<Func<CancellationToken, Action<UIApplication>>> runOutsideSlot)
    {
        var output = CommandResponseFileWriter.Create(startedAt.LocalDateTime, parsed.Command, ReadCommandReader.ReadResponder(application), parsed.CorrelationId);
        void Reply<T>(T data) => output.Write(CommandResponse<T>.Ok(parsed.Command, data, 0));
        try
        {
            if (Refusal(parsed, origin) is string refusal) throw new InvalidOperationException(refusal);
            var scope = new PackBridgeScope(job.ClientId, origin);
            switch (parsed.Command)
            {
                case PackBridgeRoutes.Review: Reply(_handlers.Review(application, scope, Read<PackReviewRequest>(parsed))); break;
                case PackBridgeRoutes.Apply: Reply(_handlers.Apply(application, scope, Read<PackApplyRequest>(parsed))); break;
                case PackBridgeRoutes.Describe: Reply(_handlers.Describe(application, scope, Read<PackDescribeRequest>(parsed))); break;
                case PackBridgeRoutes.Export: Reply(_handlers.Export(application, scope, Read<PackExportRequest>(parsed))); break;
                case PackBridgeRoutes.PrepareFileRun:
                    var prepared = _handlers.PrepareRun(application, scope, ReadRunRequest(parsed), out var review);
                    var response = CommandResponse<PackFileRunPrepareResponse>.Ok(parsed.Command, prepared, 0);
                    if (review is not null)
                        response.Message = $"Show the following review and ask for explicit approval before confirming.\n{review.Details}\n\n{review.Source}";
                    output.Write(response);
                    break;
                case PackBridgeRoutes.QueueFileRun:
                    _handlers.QueueRun(application, scope, Read<PackFileRunQueueRequest>(parsed), output, startedAt, runOutsideSlot);
                    break;
                case PackBridgeRoutes.Stage: Reply(_transfers.Stage(scope, Read<PackStageRequest>(parsed))); break;
                case PackBridgeRoutes.Fetch: Reply(_transfers.Fetch(scope, Read<PackFetchRequest>(parsed))); break;
                default: throw new InvalidOperationException("Unknown pack route.");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or SerializationException or XmlException or OperationCanceledException)
        {
            output.Write(CommandResponse<string>.Fail(parsed.Command, exception.Message, 0));
        }
    }

    private static PackFileRunPrepareRequest ReadRunRequest(ControlJobParseResult parsed)
    {
        var request = Read<PackFileRunPrepareRequest>(parsed);
        return request with { DocumentId = request.DocumentId ?? parsed.TargetDocument };
    }

    public void Dispose()
    {
        _handlers.Dispose();
        _transfers.Dispose();
    }

    internal static T Read<T>(ControlJobParseResult parsed)
    {
        using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(parsed.PackPayload ?? ""),
            new XmlDictionaryReaderQuotas { MaxDepth = 32, MaxStringContentLength = PipeProtocol.MaxMessageBytes, MaxArrayLength = 4096 });
        var element = XElement.Load(reader);
        Validate(element, typeof(T), envelope: true);
        foreach (var field in element.Elements().Where(field => EnvelopeFields.Contains(field.Name.LocalName)).ToArray()) field.Remove();
        using var source = element.CreateReader();
        return (T)(new DataContractJsonSerializer(typeof(T), new DataContractJsonSerializerSettings { MaxItemsInObjectGraph = 16_384 }).ReadObject(source)
            ?? throw new InvalidDataException("The pack request is empty."));
    }

    private static void Validate(XElement element, Type type, bool envelope = false)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        var kind = (string?)element.Attribute("type");
        if (type.IsArray)
        {
            if (kind != "array") throw new InvalidDataException("Expected a pack request array.");
            foreach (var child in element.Elements()) Validate(child, type.GetElementType()!);
            return;
        }
        if (type == typeof(string) || type == typeof(bool) || type == typeof(int) || type == typeof(long))
        {
            var expected = type == typeof(string) ? "string" : type == typeof(bool) ? "boolean" : "number";
            if (kind != expected && !(kind is null && expected == "string")) throw new InvalidDataException("Incorrect pack request field type.");
            return;
        }
        if (kind != "object") throw new InvalidDataException("Expected a pack request object.");
        var properties = type.GetProperties().Select(property => (Property: property, Data: property.GetCustomAttribute<DataMemberAttribute>()))
            .Where(item => item.Data is not null).ToDictionary(item => item.Data!.Name!, item => item.Property, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in element.Elements())
        {
            var name = (string?)child.Attribute("item") ?? child.Name.LocalName;
            if (!seen.Add(name)) throw new InvalidDataException("Duplicate pack request field.");
            if (envelope && EnvelopeFields.Contains(name)) continue;
            if (!properties.TryGetValue(name, out var property)) throw new InvalidDataException("Unknown pack request field.");
            Validate(child, property.PropertyType);
        }
    }
}

internal readonly record struct PackBridgeScope(string Client, JobOrigin Origin);
