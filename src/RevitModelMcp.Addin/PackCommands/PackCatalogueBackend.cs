#if PACKS_INTEGRATED
using System.Globalization;
using System.IO;
using System.Text;
using Autodesk.Revit.UI;
using RevitModelMcp.Catalogue;
using RevitModelMcp.Control;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Tools;
using RevitModelMcp.Output;

namespace RevitModelMcp.PackCommands;

internal abstract class PackCatalogueBackend : IPackBridgeBackend
{
    private readonly PackStore _packs = new(MyTools.Store);

    public PackMutation ReviewMutation(UIApplication application, PackReviewRequest request, byte[]? incoming)
    {
        var year = Year(application);
        Action? boundary = null;
        var lifecycle = Lifecycle(year, () => { boundary?.Invoke(); return null; });
        var plan = request.Operation == "remove"
            ? lifecycle.ReviewRemove(request.Source!.PackId!)
            : lifecycle.ReviewInstall(incoming ?? throw new InvalidDataException("The reviewed pack file is missing."),
                request.AllowDowngrade == true, request.ReplaceModified);
        return new(plan.Review, check =>
        {
            boundary = check;
            if (Year(application) != year) throw new InvalidOperationException("The target Revit version changed. Review the pack again.");
            var result = lifecycle.Apply(plan, member => Compile(application, member));
            PackRibbon.RequestRefresh();
            return result with { RibbonRefresh = PackRibbon.Reconcile(application) ?? "refreshed" };
        });
    }

    public PackReview Diff(UIApplication application, PackReviewRequest request, byte[]? before, byte[]? after)
    {
        var lifecycle = Lifecycle(Year(application), () => null);
        var difference = (before, after) switch
        {
            (null, null) => lifecycle.Diff(request.Before!.PackId!, request.After!.PackId!),
            (null, not null) => lifecycle.Diff(request.Before!.PackId!, ToolShare.ParsePack(after)),
            (not null, null) => lifecycle.Diff(ToolShare.ParsePack(before), request.After!.PackId!),
            _ => lifecycle.Diff(ToolShare.ParsePack(before!), ToolShare.ParsePack(after!))
        };
        return new("diff", "diffed", [], [], false, [], 0, difference.After, difference.AfterManifest, Diff: difference);
    }

    public PackExportPlan Describe(UIApplication application, PackDescribeRequest request)
    {
        var shares = new List<ToolShare>();
        PackExchange exchange;
        string[] warnings;
        Func<byte[]> export;
        if (request.PackId is string packId)
        {
            var accepted = _packs.ReadAcceptedFile(packId);
            exchange = ToolShare.ParsePack(accepted);
            var scan = Lifecycle(Year(application), () => null).Diff(packId, exchange);
            warnings = scan.Members.Any(member => member.LocallyModified)
                ? ["Local changes are not included. Export uses the exact previously accepted pack file."] : [];
            shares.AddRange(exchange.Tools.Select(member => new ToolShare
            {
                Name = member.Name, Label = member.Label, Description = member.Description, Code = member.Code, Parameters = member.Parameters
            }));
            export = () =>
            {
                var current = _packs.ReadAcceptedFile(packId);
                if (!current.AsSpan().SequenceEqual(accepted)) throw new InvalidOperationException("The installed pack changed. Review export again.");
                return current;
            };
        }
        else
        {
            var names = request.Tools ?? throw new ArgumentException("Select the saved tools to export.");
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
                throw new ArgumentException("A saved tool can be selected only once.");
            foreach (var name in names)
            {
                var (definition, presentation) = MyTools.Store.GetWithPresentation(name);
                shares.Add(ToolShare.From(definition, presentation));
            }
            exchange = ToolShare.CreatePack(request.Pack!, shares);
            warnings = [];
            export = () =>
            {
                var currentShares = names.Select(name =>
                {
                    var (definition, presentation) = MyTools.Store.GetWithPresentation(name);
                    return ToolShare.From(definition, presentation);
                }).ToArray();
                var current = ToolShare.CreatePack(request.Pack!, currentShares);
                if (current.Fingerprint != exchange.Fingerprint) throw new InvalidOperationException("A selected saved tool changed. Review export again.");
                return Encoding.UTF8.GetBytes(ToolShare.ToPackText(current));
            };
        }
        var scanResults = ToolShare.FindPrivateDataBatch(shares);
        var findings = scanResults.SelectMany(item => item.Data?.Findings.Select(finding => $"{item.Share.Name}: {finding.Kind} in {finding.Field}") ?? []).ToArray();
        var review = new PackReview("export", "review", exchange.Tools.Select(member => new PackReviewMember(member.Name, member.Name,
            false, "export", After: member)).ToArray(), warnings, false, [], 0,
            new PackIdentity(exchange.Pack.Id, exchange.Pack.Version, exchange.Fingerprint), exchange.Pack, PublisherTrust: "unverified");
        return new(review, export, findings, scanResults.All(item => !item.Incomplete));
    }

    public abstract ManagedPackRun DescribeRun(UIApplication application, PackFileRunPrepareRequest request, string client);

    public abstract void QueueRun(UIApplication application, ManagedPackRun plan, IReadOnlyDictionary<string, Stream> inputs,
        PackBridgeScope scope, PackTransfers transfers, CommandResponseFileWriter output, Action executionGate);

    private static int Year(UIApplication application) => int.Parse(application.Application.VersionNumber, CultureInfo.InvariantCulture);

    private static PackLifecycle Lifecycle(int year, Func<string?> refusal) => new(MyTools.Store, Application.AddinVersion, year, refusal);

    private static void Compile(UIApplication application, PackExchangeMember member)
    {
        var compilation = CodeExecution.Execute(application, null, null,
            new ActionJobContract { Code = member.Code, TransactionMode = member.Transaction, ToolRevision = member.Fingerprint },
            new ActionCommandExecutor.ActionFailures(), "import", null, compileOnly: true);
        if (compilation.CodeError is not null)
            throw new InvalidOperationException($"{member.Name}: {compilation.CodeError}\n" +
                string.Join("\n", compilation.Diagnostics?.Select(item => $"{item.Line}:{item.Column} {item.Id} {item.Message}") ?? []));
    }
}
#endif
