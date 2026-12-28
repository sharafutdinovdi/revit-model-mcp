using RevitModelMcp.Core.Diagnostics;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;

namespace RevitModelMcp.Output;

internal sealed class CommandResponseFileWriter
{
    private readonly string _path;
    private readonly ResponderInfo _responder;
    private readonly string? _correlationId;

    private CommandResponseFileWriter(string path, ResponderInfo responder, string? correlationId)
    {
        _path = path;
        _responder = responder;
        _correlationId = correlationId;
    }

    public static CommandResponseFileWriter Create(
        DateTime localTime,
        string command,
        ResponderInfo responder,
        string? correlationId = null)
    {
        var path = CommandResponseJsonFile.CreatePath(
            ChannelDirectory.OutputDirectory, localTime, command, correlationId);
        return new CommandResponseFileWriter(path, responder, correlationId);
    }

    public void Write<T>(CommandResponse<T> response)
    {
        try
        {
            response.Responder = _responder;
            response.CorrelationId = _correlationId;
            if (Control.JobDialogScope.Current is { } dialogs)
            {
                if (!response.Partial) dialogs.Finish();
                if (dialogs.DismissalWarning is string warning)
                {
                    response.DialogsSuppressed ??= [];
                    if (!response.DialogsSuppressed.Contains(warning)) response.DialogsSuppressed.Add(warning);
                }
            }
            if (ResponseDelivery.Current is { } delivery)
            {
                delivery(CommandResponseJsonSerializer.Serialize(response));
                return;
            }
            CommandResponseJsonFile.Write(_path, response);
        }
        catch (Exception exception)
        {
            var requestId = JobResponseMetadata.Current?.JobId;
            PluginLog.Error(RequestLog.About(requestId, $"the answer to {response.Command} could not be written."), exception);
            var message = $"Response delivery failed ({exception.GetType().Name}).";
            var failure = CommandResponse<object>.Fail(response.Command, message, response.ElapsedMs, _correlationId);
            failure.Error = message;
            failure.Responder = _responder;
            try
            {
                if (ResponseDelivery.Current is { } delivery)
                    delivery(CommandResponseJsonSerializer.Serialize(failure));
                else
                    CommandResponseJsonFile.Write(_path, failure);
            }
            catch (Exception fallbackException)
            {
                PluginLog.Error(RequestLog.About(requestId,
                    $"the error answer to {response.Command} could not be written either. The AI app gets no answer."), fallbackException);
                throw;
            }
        }
    }
}

internal static class ResponseDelivery
{
    [ThreadStatic] public static Action<string>? Current;
    [ThreadStatic] public static Func<bool>? CancellationRequested;
}
