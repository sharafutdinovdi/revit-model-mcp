using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using RevitModelMcp.Consent;
using RevitModelMcp.Core.Activity;
using RevitModelMcp.Core.Batch;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Output;

#if !NETFRAMEWORK
using System.Runtime.Loader;
#endif

namespace RevitModelMcp.Control;

public sealed class ScriptContext
{
    private readonly ScriptLog _log = new();
    [ThreadStatic] internal static ScriptContext? Current;
    private readonly List<IDisposable> _scopes = [];
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    internal int? MaxSeconds { get; init; }
    internal bool CooperativeCancellation { get; init; }
    internal bool TracksScopes { get; init; }

    /// <summary>Registers a disposable scope with the current script execution.</summary>
    /// <typeparam name="T">The disposable scope type.</typeparam>
    /// <param name="scope">The scope to track.</param>
    /// <returns>The supplied scope.</returns>
    public static T TrackScope<T>(T scope) where T : IDisposable
    {
        if (scope is not null && Current is { TracksScopes: true } context) context._scopes.Add(scope);
        return scope!;
    }

    internal bool CloseOpenScopes()
    {
        var leftOpen = false;
        List<Exception>? errors = null;
        foreach (var scope in _scopes.AsEnumerable().Reverse())
        {
            try
            {
                switch (scope)
                {
                    case SubTransaction { IsValidObject: true } subTransaction when subTransaction.GetStatus() == TransactionStatus.Started:
                        leftOpen = true;
                        subTransaction.RollBack();
                        break;
                    case Transaction { IsValidObject: true } transaction when transaction.GetStatus() == TransactionStatus.Started:
                        leftOpen = true;
                        transaction.RollBack();
                        break;
                    case TransactionGroup { IsValidObject: true } group when group.GetStatus() == TransactionStatus.Started:
                        leftOpen = true;
                        group.RollBack();
                        break;
                    case EditScope { IsValidObject: true, IsActive: true } editScope:
                        leftOpen = true;
                        editScope.Cancel();
                        break;
                }
            }
            catch (Exception exception)
            {
                (errors ??= []).Add(exception);
            }
        }
        if (errors is not null) throw new AggregateException("Could not close all script scopes.", errors);
        return leftOpen;
    }

    internal ScriptContext(UIApplication uiApplication, UIDocument? uiDocument, Document? document)
    {
        UiApplication = uiApplication;
        UiDocument = uiDocument;
        Document = document;
    }

    /// <summary>Gets the Revit UI application for the script execution.</summary>
    public UIApplication UiApplication { get; }
    /// <summary>Gets the Revit application for the script execution.</summary>
    public Autodesk.Revit.ApplicationServices.Application Application => UiApplication.Application;
    /// <summary>Gets the target UI document, or <see langword="null" /> when none is available.</summary>
    public UIDocument? UiDocument { get; }
    /// <summary>Gets the target document, or <see langword="null" /> when none is available.</summary>
    public Document? Document { get; }
    /// <summary>Gets the messages recorded by the script.</summary>
    public IReadOnlyList<string> Lines => _log.Lines;
    /// <summary>Gets the arguments supplied to the script.</summary>
    public IReadOnlyDictionary<string, object> Args { get; internal set; } = new Dictionary<string, object>();
    /// <summary>Gets whether cancellation or the cooperative execution limit was requested.</summary>
    public bool CancellationRequested => CooperativeCancellation && CodeSource.CancellationRequested(
        ResponseDelivery.CancellationRequested?.Invoke() == true, _stopwatch.Elapsed, MaxSeconds);
    /// <summary>Throws when cancellation or the cooperative execution limit was requested.</summary>
    public void ThrowIfCancellationRequested()
    {
        if (!CooperativeCancellation) return;
        CodeSource.ThrowIfCancellationRequested(
            ResponseDelivery.CancellationRequested?.Invoke() == true, _stopwatch.Elapsed, MaxSeconds);
    }
    /// <summary>Records nonempty message lines up to the execution limit of 2000 lines.</summary>
    /// <param name="message">The message to record.</param>
    public void Log(string message) => _log.Add(message);
    internal void ApplyLogTo(ActionResultData result) => _log.ApplyTo(result);
    /// <summary>Converts a length from Revit internal feet to millimeters.</summary>
    /// <param name="feet">The length in feet.</param>
    /// <returns>The length in millimeters.</returns>
    public double ToMm(double feet) => feet * 304.8;
    /// <summary>Converts a length from millimeters to Revit internal feet.</summary>
    /// <param name="millimeters">The length in millimeters.</param>
    /// <returns>The length in feet.</returns>
    public double FromMm(double millimeters) => millimeters / 304.8;
}

internal static class CodeExecution
{
    private sealed class CompiledCode(byte[] assembly, byte[] symbols)
    {
        public byte[] Assembly { get; } = assembly;
        public byte[] Symbols { get; } = symbols;
        public System.Reflection.Assembly? Loaded { get; set; }
    }

#if !NETFRAMEWORK
    private sealed class ScriptLoadContext(string name) : AssemblyLoadContext(name, isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName) =>
            GetBoundAssemblies().Concat(AppDomain.CurrentDomain.GetAssemblies())
                .FirstOrDefault(assembly => assembly.GetName().Name == assemblyName.Name);
    }
#endif

    private static readonly BoundedLruCache<string, CompiledCode> Cache = new(32);
    [ThreadStatic] private static ActionCommandExecutor.ActionFailures? _currentFailures;

    public static ActionResultData Execute(UIApplication application, Document? document, UIDocument? uiDocument,
        ActionJobContract action, ActionCommandExecutor.ActionFailures failures, string clientName, string? jobId,
        bool compileOnly = false, bool ribbonSource = false, bool cooperativeCancellation = false, bool processModels = false,
        Func<bool>? remainsVisibleAndBound = null)
    {
        var stopwatch = Stopwatch.StartNew();
        var code = action.Code ?? throw new ArgumentException("code is required.");
        CodeSource.ValidateDisplayText(code);
        var command = processModels ? "process-models" : action.ToolName is null ? "execute-code" : "run-tool";
        var consentMode = ConsentSession.Mode;
        if (!compileOnly)
        {
            if (consentMode == CodeConsentMode.Ask && application.Application.IsJournalPlaying())
                throw new InvalidOperationException("Code approval is unavailable during journal playback.");
            ConsentSession.RequireExecution(command, action, document, ribbonSource);
        }
        var documentTitle = document?.Title ?? string.Empty;
        var result = new ActionResultData
        {
            Title = document?.Title,
            Log = [],
            DryRun = action.DryRun,
            Summary = ActionSummaryBuilder.BuildSummary(new ActionSummaryContext
            {
                Command = "execute-code",
                DocumentTitle = documentTitle,
                DryRun = action.DryRun
            })
        };
        if (action.TransactionMode == "none")
            result.Warning = "The script owns transactions and document lifecycle. Undo is not guaranteed.";
        if (!compileOnly) WriteAudit(code, clientName, document?.Title, document?.PathName, action.TransactionMode, jobId);
        if (!compileOnly && action.ToolName is not null)
            PluginLog.Info(ToolSession.AuditText(action.ToolName, action.ToolRevision!, action.Args.Keys) + (ribbonSource ? "; source=ribbon" : "; source=mcp"));
        var key = CodeSource.CacheKey(code, action.TransactionMode);
        if (!Cache.TryGet(key, out var compiled) || compileOnly)
        {
            var source = CodeSource.BuildSource(code);
            var references = GetReferences();
            var compilation = CSharpCompilation.Create("McpScript_" + key.Replace(":", "_").Substring(0, 16),
                [CSharpSyntaxTree.ParseText(source, CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest))],
                references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: OptimizationLevel.Release));
            if (action.TransactionMode is "auto" or "group")
            {
                var tree = compilation.SyntaxTrees.Single();
                var rewritten = new ScopeTrackingRewriter(compilation.GetSemanticModel(tree)).Visit(tree.GetRoot())!;
                compilation = compilation.ReplaceSyntaxTree(tree, tree.WithRootAndOptions(rewritten, tree.Options));
            }
            using var assemblyStream = new MemoryStream();
            using var symbolsStream = new MemoryStream();
            var emitted = compilation.Emit(assemblyStream, symbolsStream,
                options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
            if (!emitted.Success)
            {
                result.CodeError = "compilation failed";
                result.Summary = ActionSummaryBuilder.BuildSummary(new ActionSummaryContext
                {
                    Command = "execute-code",
                    DocumentTitle = documentTitle,
                    CodeFailure = CodeFailureKind.Compilation
                });
                result.Diagnostics = emitted.Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error)
                    .Select(item =>
                    {
                        var position = item.Location.GetMappedLineSpan().StartLinePosition;
                        return new CodeDiagnostic
                        {
                            Line = Math.Max(1, position.Line + 1),
                            Column = Math.Max(1, position.Character + 1),
                            Id = item.Id,
                            Message = item.GetMessage()
                        };
                    }).ToList();
                result.ElapsedMs = stopwatch.ElapsedMilliseconds;
                return result;
            }
            if (compileOnly)
            {
                var scripts = compilation.GetSymbolsWithName("Script", SymbolFilter.Type).OfType<INamedTypeSymbol>()
                    .Where(type => type.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public).ToList();
                var methods = scripts.SelectMany(type => type.GetMembers("Execute").OfType<IMethodSymbol>()).ToList();
                if (scripts.Count != 1 || methods.Count != 1 || methods[0].DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public ||
                    !methods[0].IsStatic || methods[0].ReturnType.SpecialType != Microsoft.CodeAnalysis.SpecialType.System_Object ||
                    methods[0].Parameters.Length != 1 || methods[0].Parameters[0].Type.ToDisplayString() != typeof(ScriptContext).FullName)
                {
                    result.CodeError = "Script must declare public static object Execute(ScriptContext ctx).";
                    result.Summary = "Tool was not saved: invalid Script.Execute signature.";
                    return result;
                }
            }
            compiled = new CompiledCode(assemblyStream.ToArray(), symbolsStream.ToArray());
            Cache.Set(key, compiled);
        }

        if (compileOnly) return result;
        var context = new ScriptContext(application, uiDocument, document)
        {
            Args = action.Args,
            MaxSeconds = action.MaxSeconds,
            CooperativeCancellation = cooperativeCancellation,
            TracksScopes = action.TransactionMode is "auto" or "group"
        };
        void ProcessFailures(object? sender, FailuresProcessingEventArgs arguments)
        {
            if (ReferenceEquals(_currentFailures, failures)) failures.ProcessCallFailures(arguments);
        }
        var identity = new DocumentIdentityComparer<Document>((first, second) => first.Equals(second), candidate => candidate.IsValidObject);
        var initialDocuments = new HashSet<Document>(application.Application.Documents.Cast<Document>(), identity);
        var receipts = new Dictionary<Document, CodeDocumentReceipt>(identity);
        var groups = new Dictionary<Document, TransactionGroup>(identity);
        Transaction? transaction = null;
        var rollbackRequested = action.DryRun || action.ToolMode == "read" && action.ToolName is not null;
        var failed = false;
        var counting = action.TransactionMode is "auto" or "group";
        var undoName = action.ToolName is null
            ? ActionSummaryBuilder.BuildGroupName(clientName, "Execute code") : "Model MCP: " + action.ToolName;
        CodeDocumentReceipt Receipt(Document touched)
        {
            if (!receipts.TryGetValue(touched, out var receipt))
            {
                receipt = new CodeDocumentReceipt
                {
                    Document = touched.Title,
                    DocumentKey = touched.GetHashCode().ToString("X8", System.Globalization.CultureInfo.InvariantCulture),
                    OpenedByCall = !initialDocuments.Contains(touched),
                    Outcome = "unchanged"
                };
                receipts.Add(touched, receipt);
            }
            return receipt;
        }
        void ObserveOpened(Document? opened)
        {
            if (opened is { IsValidObject: true, IsLinked: false } && !initialDocuments.Contains(opened)) Receipt(opened);
        }
        void Opened(object? sender, Autodesk.Revit.DB.Events.DocumentOpenedEventArgs arguments) =>
            ObserveOpened(arguments.Document);
        void Created(object? sender, Autodesk.Revit.DB.Events.DocumentCreatedEventArgs arguments) =>
            ObserveOpened(arguments.Document);
        void CountChanges(object? sender, Autodesk.Revit.DB.Events.DocumentChangedEventArgs arguments)
        {
            if (arguments.Operation != Autodesk.Revit.DB.Events.UndoOperation.TransactionCommitted) return;
            var receipt = Receipt(arguments.GetDocument());
            receipt.Added += arguments.GetAddedElementIds().Count;
            receipt.Modified += arguments.GetModifiedElementIds().Count;
            receipt.Deleted += arguments.GetDeletedElementIds().Count;
            receipt.Outcome = "unknown";
        }
        void RollBackGroup(Document touched, TransactionGroup ownedGroup)
        {
            var receipt = Receipt(touched);
            try
            {
                if (ownedGroup.IsValidObject && ownedGroup.GetStatus() == TransactionStatus.Started)
                    receipt.Outcome = CodeDocumentReceipt.GroupOutcome(true,
                        ownedGroup.RollBack() == TransactionStatus.RolledBack, receipt.HasChanges);
            }
            catch (Exception rollbackException)
            {
                receipt.Outcome = "unknown";
                receipt.Warning = "Rollback failed: " + rollbackException.Message;
            }
        }
        if (counting)
        {
            application.Application.DocumentChanged += CountChanges;
            application.Application.DocumentOpened += Opened;
            application.Application.DocumentCreated += Created;
        }
#if !NETFRAMEWORK
        var loadContext = new ScriptLoadContext("McpScript_" + key.Substring(0, 12));
#endif
        var previousContext = ScriptContext.Current;
        var previousDiagnostics = SkippedReadDiagnostics.Current;

        void SetReturnValue(object? value)
        {
            if (SkippedReadDiagnostics.Current is { Count: > 0 } diagnostics)
                value = new { skipped = diagnostics.Items, skippedCount = diagnostics.Count, value };
            var limited = CodeResultLimiter.Limit(value, ConvertSpecial);
            result.ReturnValue = limited.Value;
            result.ResultCompleteness = limited;
            if (limited.FullJson is not null)
                result.ResultArtifact = Convert.ToBase64String(Encoding.UTF8.GetBytes(limited.FullJson));
        }
        var previousFailures = _currentFailures;
        _currentFailures = failures;
        using var handlers = new ScopedCallHandlers(
            () => application.Application.FailuresProcessing += ProcessFailures,
            () => application.Application.FailuresProcessing -= ProcessFailures);
        try
        {
            SkippedReadDiagnostics.Current = null;
            if (counting)
            {
                if (document is null) throw new InvalidOperationException("No active Revit document.");
                var blockedDocuments = new List<string>();
                foreach (var candidate in initialDocuments.OrderByDescending(candidate => candidate.Equals(document)))
                {
                    if (candidate.IsLinked) continue;
                    var receipt = Receipt(candidate);
                    if (!CodeDocumentReceipt.ShouldProtect(candidate.IsLinked, candidate.IsReadOnly, candidate.IsModifiable))
                    {
                        receipt.Warning = candidate.IsModifiable
                            ? "The document has an open transaction or edit mode."
                            : "The document is read-only.";
                        if (CodeDocumentReceipt.RefusesUnprotectedDocument(action.TransactionMode,
                                candidate.IsLinked, candidate.IsReadOnly, false))
                            blockedDocuments.Add($"{receipt.Document} [{receipt.DocumentKey}]: {receipt.Warning}");
                        continue;
                    }
                    var ownedGroup = new TransactionGroup(candidate, undoName);
                    try
                    {
                        if (ownedGroup.Start() != TransactionStatus.Started)
                            throw new InvalidOperationException("Could not start the document transaction group.");
                        groups.Add(candidate, ownedGroup);
                    }
                    catch (Exception protectionException)
                    {
                        receipt.Warning = "Transaction group protection unavailable: " + protectionException.Message;
                        if (CodeDocumentReceipt.RefusesUnprotectedDocument(action.TransactionMode,
                                candidate.IsLinked, candidate.IsReadOnly, false))
                            blockedDocuments.Add($"{receipt.Document} [{receipt.DocumentKey}]: {receipt.Warning}");
                        ownedGroup.Dispose();
                    }
                }
                if (blockedDocuments.Count > 0)
                    throw new InvalidOperationException("The script did not run because document protection is unavailable: "
                        + string.Join("; ", blockedDocuments)
                        + ". Finish the open edit or transaction in each listed document, or close it, before running managed code.");
            }
            if (action.TransactionMode == "auto")
            {
                transaction = new Transaction(document!, "revit_execute_code");
                if (transaction.Start() != TransactionStatus.Started)
                    throw new InvalidOperationException("Could not start the action transaction.");
            }
#if NETFRAMEWORK
            // .NET Framework cannot unload assemblies, so load once per cache entry.
            // Reuse bounds growth to the cache size per distinct source.
            var script = compiled.Loaded ??= Assembly.Load(compiled.Assembly, compiled.Symbols);
#else
            using var assemblyInput = new MemoryStream(compiled.Assembly);
            using var symbolsInput = new MemoryStream(compiled.Symbols);
            var script = loadContext.LoadFromStream(assemblyInput, symbolsInput);
#endif
            var method = script.GetTypes().SingleOrDefault(type => type.Name == "Script" && type.IsPublic)
                ?.GetMethod("Execute", BindingFlags.Public | BindingFlags.Static);
            if (method is null || method.ReturnType != typeof(object) ||
                method.GetParameters() is not [{ ParameterType: var parameterType }] || parameterType != typeof(ScriptContext))
                throw new InvalidOperationException("Script must declare public static object Execute(ScriptContext ctx).");
            object? returned;
            try
            {
                ScriptContext.Current = context;
                if (cooperativeCancellation) context.ThrowIfCancellationRequested();
                var origin = ribbonSource ? JobOrigin.Ribbon : ConsentSession.CurrentOrigin ?? JobOrigin.Http;
                if (ConsentSession.ExecutionRefusal(command, origin) is string refusal) throw new InvalidOperationException(refusal);
                if (ConsentSession.Mode != consentMode || document?.IsValidObject == false)
                    throw new InvalidOperationException("The code policy or target model changed before execution.");
                if (remainsVisibleAndBound?.Invoke() == false || action.ToolName is string name &&
                    ConsentSession.ExecutionBinding(MyTools.Store.Get(name), action.TransactionMode) != ConsentSession.ExecutionBinding(action))
                    throw new InvalidOperationException("The saved tool changed. Review it again before running.");
                returned = method.Invoke(null, [context]);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }
            if (cooperativeCancellation) context.ThrowIfCancellationRequested();
            if (failures.Message is not null) throw new InvalidOperationException(failures.Message);
            if (context.CloseOpenScopes() || action.TransactionMode == "group" && document!.IsModifiable)
                throw new InvalidOperationException("The script left a transaction or edit scope open. Inspect documentReceipts for rollback outcomes.");
            SetReturnValue(returned);
            if (transaction is not null)
            {
                var status = rollbackRequested ? transaction.RollBack() : transaction.Commit();
                if (status != (rollbackRequested ? TransactionStatus.RolledBack : TransactionStatus.Committed))
                    throw new InvalidOperationException(failures.Message ?? "Could not complete the action transaction.");
            }
            foreach (var owned in groups.Reverse())
            {
                var receipt = Receipt(owned.Key);
                if (rollbackRequested || !receipt.HasChanges)
                {
                    RollBackGroup(owned.Key, owned.Value);
                }
                else
                {
                    if (owned.Value.Assimilate() != TransactionStatus.Committed)
                        throw new InvalidOperationException("Could not assimilate a document transaction group.");
                    receipt.Outcome = CodeDocumentReceipt.GroupOutcome(false, true, receipt.HasChanges);
                    receipt.UndoName = undoName;
                    if (owned.Key.Equals(document)) result.UndoName = undoName;
                }
            }
        }
        catch (Exception exception)
        {
            failed = true;
            try
            {
                context.CloseOpenScopes();
            }
            catch (Exception cleanupException)
            {
                result.Warning = "Scope cleanup failed: " + cleanupException.Message;
            }
            try
            {
                if (transaction?.GetStatus() == TransactionStatus.Started) transaction.RollBack();
            }
            catch (Exception rollbackException)
            {
                Receipt(document!).Warning = "Transaction rollback failed: " + rollbackException.Message;
            }
            foreach (var owned in groups.Reverse()) RollBackGroup(owned.Key, owned.Value);
            result.CodeError = exception.GetType().Name + ": " + exception.Message;
            result.Summary = ActionSummaryBuilder.BuildSummary(new ActionSummaryContext
            {
                Command = "execute-code",
                DocumentTitle = documentTitle,
                CodeFailure = CodeFailureKind.Execution
            });
            result.ExceptionType = exception.GetType().FullName;
            result.StackTrace = (exception.StackTrace ?? string.Empty).Split(['\n'])
                .Select(line => line.Trim()).Where(line => line.Contains("Script.Execute") || line.Contains("submitted.cs"))
                .ToList();
        }
        finally
        {
            context.ApplyLogTo(result);
            if (result.ResultCompleteness is null && SkippedReadDiagnostics.Current is { Count: > 0 })
                SetReturnValue(null);
            SkippedReadDiagnostics.Current = previousDiagnostics;
            ScriptContext.Current = previousContext;
            handlers.Dispose();
            _currentFailures = previousFailures;
            result.Failures = failures.Records.Count > 0 ? failures.Records : null;
            if (counting)
            {
                foreach (var opened in application.Application.Documents.Cast<Document>().ToList()) ObserveOpened(opened);
                foreach (var opened in receipts.Where(item => item.Value.OpenedByCall).Reverse())
                {
                    try
                    {
                        if (rollbackRequested || failed)
                        {
                            opened.Value.Outcome = opened.Key.IsValidObject && opened.Key.Close(false) ? "rolledBack" : "unknown";
                        }
                        else
                        {
                            opened.Value.Outcome = opened.Key.IsValidObject ? "leftOpen" : "closed";
                        }
                    }
                    catch (Exception closeException)
                    {
                        opened.Value.Outcome = "unknown";
                        opened.Value.Warning = "Could not close the document without saving: " + closeException.Message;
                    }
                }
                application.Application.DocumentChanged -= CountChanges;
                application.Application.DocumentOpened -= Opened;
                application.Application.DocumentCreated -= Created;
            }
            try
            {
                transaction?.Dispose();
            }
            catch (Exception disposalException)
            {
                var receipt = Receipt(document!);
                receipt.Outcome = "unknown";
                receipt.Warning = "Transaction disposal failed: " + disposalException.Message;
            }
            foreach (var owned in groups.Reverse())
            {
                try
                {
                    owned.Value.Dispose();
                }
                catch (Exception disposalException)
                {
                    var receipt = Receipt(owned.Key);
                    receipt.Outcome = "unknown";
                    receipt.Warning = "Transaction group disposal failed: " + disposalException.Message;
                }
            }
#if !NETFRAMEWORK
            loadContext.Unload();
#endif
            result.ElapsedMs = stopwatch.ElapsedMilliseconds;
        }
        if (receipts.Count > 0)
        {
            foreach (var receipt in receipts.Values.Where(receipt => receipt.Outcome == "unknown"))
                receipt.Warning ??= "A document without a usable transaction group changed, or could not be closed without saving. Changes may remain.";
            result.DocumentReceipts = receipts.Values.ToList();
            CodeDocumentReceipt.ApplyOutcome(result, result.DocumentReceipts);
            if (!failed && !rollbackRequested && receipts.Values.All(receipt => !receipt.HasChanges && !receipt.OpenedByCall)
                && result.RolledBack == true)
                result.Summary = ActionSummaryBuilder.BuildSummary(new ActionSummaryContext
                {
                    Command = "execute-code",
                    DocumentTitle = documentTitle,
                    NoChanges = true
                });
        }
        if (action.ToolName is not null) result.Summary = $"{action.ToolName}: {result.Summary}";
        return result;
    }

    private sealed class ScopeTrackingRewriter(SemanticModel model) : CSharpSyntaxRewriter
    {

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            var visited = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
            if (node.Expression is not MemberAccessExpressionSyntax member || member.Name.Identifier.ValueText != "Start")
                return visited;
            if (!IsScope(model.GetTypeInfo(member.Expression).Type)) return visited;
            var visitedMember = (MemberAccessExpressionSyntax)visited.Expression;
            return visited.WithExpression(visitedMember.WithExpression(Track(visitedMember.Expression)));
        }

        public override SyntaxNode? VisitConditionalAccessExpression(ConditionalAccessExpressionSyntax node)
        {
            var visited = (ConditionalAccessExpressionSyntax)base.VisitConditionalAccessExpression(node)!;
            if (node.WhenNotNull is InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax member }
                && member.Name.Identifier.ValueText == "Start" && IsScope(model.GetTypeInfo(node.Expression).Type))
                return visited.WithExpression(Track(visited.Expression));
            return visited;
        }

        private static bool IsScope(ITypeSymbol? type)
        {
            for (var current = type; current is not null; current = current.BaseType)
            {
                if (current.ToDisplayString() is "Autodesk.Revit.DB.Transaction" or "Autodesk.Revit.DB.SubTransaction"
                    or "Autodesk.Revit.DB.TransactionGroup" or "Autodesk.Revit.DB.EditScope") return true;
            }
            return false;
        }

        private static ExpressionSyntax Track(ExpressionSyntax scope) => SyntaxFactory.InvocationExpression(
            SyntaxFactory.ParseExpression("global::RevitModelMcp.Control.ScriptContext.TrackScope"),
            SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(scope))));
    }

    private static IEnumerable<Assembly> GetBoundAssemblies() =>
        new[] { typeof(ScriptContext).Assembly, typeof(Document).Assembly, typeof(UIApplication).Assembly,
            typeof(Enumerable).Assembly, typeof(Nice3point.Revit.Extensions.FilteredElementCollectorExtensions).Assembly }.Distinct();

    private static IEnumerable<MetadataReference> GetReferences()
    {
        var extensionType = typeof(Nice3point.Revit.Extensions.FilteredElementCollectorExtensions);
        var bound = GetBoundAssemblies().ToList();
        CodeSource.AssemblyReference Describe(Assembly assembly) => new(assembly.FullName!, assembly.Location,
            assembly.GetType(extensionType.FullName!) is not null);
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(assembly => !assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location))
            .Select(Describe).ToList();
#if !NETFRAMEWORK
        references.AddRange(((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
            .Split(Path.PathSeparator).Where(File.Exists)
            .Select(path => new CodeSource.AssemblyReference(AssemblyName.GetAssemblyName(path).FullName!, path)));
#endif
        return CodeSource.SelectReferences(references, bound.Select(Describe).ToList())
            .Select(reference => MetadataReference.CreateFromFile(reference.Location));
    }

    private static object? ConvertSpecial(object value) => value switch
    {
        ElementId id => GetId(id),
        Element element => new Dictionary<string, object?>
        {
            ["id"] = GetId(element.Id),
            ["uniqueId"] = element.UniqueId,
            ["category"] = element.Category?.Name,
            ["name"] = element.Name
        },
        XYZ point => new Dictionary<string, object?>
        {
            ["x_mm"] = point.X * 304.8,
            ["y_mm"] = point.Y * 304.8,
            ["z_mm"] = point.Z * 304.8
        },
        _ => value
    };

    private static long GetId(ElementId id)
    {
#if REVIT2024_OR_GREATER
        return id.Value;
#else
        return id.IntegerValue;
#endif
    }

    private static void WriteAudit(string code, string clientName, string? documentTitle, string? documentPath,
        string mode, string? jobId)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RevitModelMcp", "code");
        Directory.CreateDirectory(directory);
        var safeId = Regex.Replace(jobId ?? Guid.NewGuid().ToString("N"), "[^A-Za-z0-9_-]", "");
        var path = Path.Combine(directory, DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfffZ") + "-" + safeId + ".cs");
        static string Header(string? value) => (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Replace("*/", "* /");
        if (Environment.GetEnvironmentVariable("REVIT_MCP_REDACT_PATHS") == "1")
        {
            if (!string.IsNullOrEmpty(documentPath))
                code = code.Replace(documentPath!, "[redacted model path]")
                    .Replace(documentPath!.Replace("\\", "\\\\"), "[redacted model path]");
            code = Regex.Replace(code, @"(?:[A-Za-z]:\\|\\\\)[^""'\r\n]+", "[redacted path]");
        }
        File.WriteAllText(path, $"/* Client: {Header(clientName)}; Document: {Header(documentTitle)}; Transaction: {mode} */\n" + code);
        foreach (var oldFile in Directory.GetFiles(directory, "*.cs").OrderByDescending(File.GetCreationTimeUtc).Skip(500))
            File.Delete(oldFile);
    }
}
