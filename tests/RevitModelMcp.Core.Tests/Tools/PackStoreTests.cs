using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;
using RevitModelMcp.Core.Serialization;
using RevitModelMcp.Core.Tools;

namespace RevitModelMcp.Core.Tests.Tools;

public sealed class PackStoreTests
{
    [Test]
    [Arguments("install")]
    [Arguments("update")]
    [Arguments("remove")]
    public async Task ChatMutationReviewOmitsSavedAndIncomingSourceWhenGetToolIsDenied(string operation)
    {
        using var fixture = new StoreFixture();
        var installed = Pack("1.0.0", [Share("demo_tool", "return 1701;")]);
        if (operation != "install") fixture.Lifecycle.Apply(fixture.Lifecycle.ReviewInstall(installed), _ => { });
        var incoming = Pack("2.0.0", [Share("demo_tool", "return 1702;")]);
        var review = (operation == "remove"
            ? fixture.Lifecycle.ReviewRemove(installed.Pack.Id)
            : fixture.Lifecycle.ReviewInstall(incoming)).Review;
        var allowed = Serialize(PackChatReview.Mutation(review, canReadSource: true));
        var denied = Serialize(PackChatReview.Mutation(review, canReadSource: false));
        using var parsed = JsonDocument.Parse(denied);
        var data = parsed.RootElement.GetProperty("data");
        var member = data.GetProperty("members")[0];

        await Assert.That(review.Status).IsEqualTo(operation);
        await Assert.That(allowed).Contains(operation == "remove" ? "return 1701;" : "return 1702;");
        await Assert.That(denied).DoesNotContain("return 1701;");
        await Assert.That(denied).DoesNotContain("return 1702;");
        await Assert.That(member.TryGetProperty("before", out _)).IsFalse();
        await Assert.That(member.TryGetProperty("after", out _)).IsFalse();
        await Assert.That(member.GetProperty("finalName").GetString()).IsEqualTo("demo_tool");
        await Assert.That(denied).Contains("Source review is disabled by policy.");

        static string Serialize(PackReview reply) =>
            CommandResponseJsonSerializer.Serialize(CommandResponse<PackReview>.Ok(PackBridgeRoutes.Review, reply, 0));
    }

    [Test]
    public async Task ChatPrepareKeepsConfirmationDetailsWithoutSourceWhenGetToolIsDenied()
    {
        const string details = "Target model: Example";
        const string source = "return 1701;";
        var prepared = new PackFileRunPrepareResponse("needs_confirmation", ConfirmToken: "token");
        var response = CommandResponse<PackFileRunPrepareResponse>.Ok(PackBridgeRoutes.PrepareFileRun, prepared, 0);
        response.Message = PackChatReview.PrepareMessage(details, source, canReadSource: false);
        var denied = CommandResponseJsonSerializer.Serialize(response);

        await Assert.That(denied).Contains(details);
        await Assert.That(denied).Contains("Source review is disabled by policy.");
        await Assert.That(denied).Contains("\"confirmToken\":\"token\"");
        await Assert.That(denied).DoesNotContain(source);
        await Assert.That(PackChatReview.PrepareMessage(details, source, canReadSource: true)).Contains(source);
    }

    [Test]
    public async Task Install_RetainsExactAcceptedFileAndBindsItsBytes()
    {
        using var fixture = new StoreFixture();
        var pack = Pack("1.0.0", [Share("demo_tool")]);
        var formatted = ToolShare.ToPackText(pack);
        var exact = Encoding.UTF8.GetBytes("\uFEFF" + formatted.Replace("\n", "\r\n", StringComparison.Ordinal));
        var review = fixture.Lifecycle.ReviewInstall(exact);
        await Assert.That(review.Binding).IsNotEqualTo(fixture.Lifecycle.ReviewInstall(pack).Binding);
        fixture.Lifecycle.Apply(review, _ => { });
        await Assert.That(fixture.Packs.ReadAcceptedFile(pack.Pack.Id).SequenceEqual(exact)).IsTrue();
    }

    [Test]
    public async Task Install_StoresTestCasesAndUpdateReportsTheirChange()
    {
        const string cases = """[{"name":"stored"}]""";
        using var fixture = new StoreFixture();
        var before = Pack("1.0.0", [Share("demo_tool") with { Tests = cases }]);
        var after = Pack("2.0.0", [Share("demo_tool") with { Tests = """[{"name":"changed"}]""" }]);
        var exchanged = ToolShare.ParsePack(Encoding.UTF8.GetBytes(ToolShare.ToPackText(before)));
        await Assert.That(exchanged.Fingerprint).IsEqualTo(before.Fingerprint);
        await Assert.That(before.Fingerprint).IsNotEqualTo(Pack("1.0.0", [Share("demo_tool")]).Fingerprint);
        fixture.Lifecycle.Apply(fixture.Lifecycle.ReviewInstall(exchanged), _ => { });

        await Assert.That(fixture.Tools.Get("demo_tool").Tests).IsEqualTo(cases);
        var diff = fixture.Lifecycle.Diff(before, after);
        await Assert.That(diff.Members.Single().ChangedFields.SequenceEqual(["tests"])).IsTrue();
    }

    [Test]
    public async Task Install_ReservesFreeOriginalNamesAndRetainsAliasesAcrossUpdates()
    {
        using var fixture = new StoreFixture();
        fixture.Tools.Save(Definition("demo_tool"));
        var incoming = Pack("1.0.0", [Share("demo_tool"), Share("acme_sample_demo_tool")]);
        var plan = fixture.Lifecycle.ReviewInstall(incoming);
        await Assert.That(plan.Review.Members.Select(member => member.FinalName).ToArray())
            .IsEquivalentTo(["acme_sample_demo_tool_2", "acme_sample_demo_tool"]);
        var receipt = fixture.Lifecycle.Apply(plan, _ => { });
        await Assert.That(receipt.FinalNames[0]).IsEqualTo("acme_sample_demo_tool_2");
        await Assert.That(fixture.Packs.Owner(receipt.FinalNames[0])).IsEqualTo(PackStore.Identity(incoming));
        await Assert.That(fixture.Packs.Owner("demo_tool")).IsNull();

        var updated = Pack("2.0.0", [Share("demo_tool", "return 2;"), Share("new_tool")]);
        var review = fixture.Lifecycle.ReviewInstall(updated);
        await Assert.That(review.Review.Members[0].FinalName).IsEqualTo(receipt.FinalNames[0]);
        await Assert.That(review.Review.Diff!.Members.Select(member => member.Change).ToArray())
            .IsEquivalentTo(["changed", "added", "removed"]);
        fixture.Lifecycle.Apply(review, _ => { });
        await Assert.That(fixture.Tools.Get(receipt.FinalNames[0]).Code).IsEqualTo("return 2;\n");
        await Assert.That(fixture.Tools.Get("demo_tool").Code).IsEqualTo("return 1;\n");
        await Assert.That(Directory.Exists(Path.Combine(fixture.Tools.DirectoryPath, "acme_sample_demo_tool"))).IsFalse();
    }

    [Test]
    public async Task Apply_RequiresExactReviewAndAcknowledgedDowngrade()
    {
        using var fixture = new StoreFixture();
        var first = Pack("2.0.0+release", [Share("demo_tool")]);
        var firstPlan = fixture.Lifecycle.ReviewInstall(first);
        fixture.Lifecycle.Apply(firstPlan, _ => { });
        var bytes = ReadRegistry(fixture);
        await Assert.That(fixture.Lifecycle.ReviewInstall(first).Review.Status).IsEqualTo("alreadyInstalled");
        await Assert.That(fixture.Lifecycle.ReviewInstall(Pack("2.0.0+different", [Share("demo_tool")])).Review.Status).IsEqualTo("conflict");
        var lower = Pack("1.0.0", [Share("demo_tool")]);
        var unacknowledged = fixture.Lifecycle.ReviewInstall(lower);
        await Assert.That(unacknowledged.Review.Status).IsEqualTo("downgradeRequired");
        await Assert.That(() => fixture.Lifecycle.Apply(unacknowledged, _ => { })).Throws<InvalidOperationException>();
        await Assert.That(ReadRegistry(fixture)).IsEqualTo(bytes);

        var staleRemove = fixture.Lifecycle.ReviewRemove(first.Pack.Id);
        fixture.Lifecycle.Apply(fixture.Lifecycle.ReviewInstall(lower, allowDowngrade: true), _ => { });
        await Assert.That(() => fixture.Lifecycle.Apply(staleRemove, _ => { })).Throws<InvalidOperationException>();
        await Assert.That(fixture.Packs.Get(first.Pack.Id).Exchange.Pack.Version).IsEqualTo("1.0.0");
    }

    [Test]
    public async Task UpdateAndRemove_KeepModifiedMembersLoose()
    {
        using var fixture = new StoreFixture();
        var original = Pack("1.0.0", [Share("demo_tool"), Share("drop_tool"), Share("keep_tool")]);
        fixture.Lifecycle.Apply(fixture.Lifecycle.ReviewInstall(original), _ => { });
        var presentation = new ToolPresentationStore(fixture.Tools.PresentationDirectory);
        foreach (var name in new[] { "demo_tool", "drop_tool" })
            presentation.Save(name, presentation.Get(name, null) with { Label = "Edited label" });
        await Assert.That(fixture.Packs.Owner("demo_tool")).IsNull();
        await Assert.That(fixture.Packs.Catalogue().Single().Members[0].LocallyModified).IsTrue();

        var next = Pack("2.0.0", [Share("demo_tool", "return 2;"), Share("keep_tool")]);
        var plan = fixture.Lifecycle.ReviewInstall(next);
        await Assert.That(plan.Review.Diff!.Members[0].Before!.Label).IsEqualTo("Edited label");
        await Assert.That(plan.Review.Diff.Members[0].ChangedFields).Contains("provenance");
        var receipt = fixture.Lifecycle.Apply(plan, _ => { });
        await Assert.That(receipt.PreservedNames).Contains("demo_tool");
        await Assert.That(receipt.RetainedLooseNames).Contains("drop_tool");
        await Assert.That(fixture.Packs.Owner("demo_tool")).IsNull();
        await Assert.That(fixture.Tools.Get("demo_tool").Code).IsEqualTo("return 1;\n");

        var removed = fixture.Lifecycle.Apply(fixture.Lifecycle.ReviewRemove(next.Pack.Id), _ => { });
        await Assert.That(removed.RemovedNames).IsEquivalentTo(["keep_tool"]);
        await Assert.That(removed.RetainedLooseNames).IsEquivalentTo(["demo_tool"]);
        await Assert.That(fixture.Tools.List().Select(tool => tool.Name).ToArray()).IsEquivalentTo(["demo_tool", "drop_tool"]);
    }

    [Test]
    public async Task Update_ExplicitReplacementPreservesCompatiblePreferencesAndChangesExecutionBinding()
    {
        using var fixture = new StoreFixture();
        var original = Pack("1.0.0", [Share("demo_tool") with
        {
            Parameters = """{"type":"object","properties":{"keep":{"type":"integer"},"drop":{"type":"integer"}}}"""
        }]);
        fixture.Lifecycle.Apply(fixture.Lifecycle.ReviewInstall(original), _ => { });
        var originalBinding = fixture.Tools.Get("demo_tool").ApprovalBinding();
        var presentation = new ToolPresentationStore(fixture.Tools.PresentationDirectory);
        presentation.Save("demo_tool", presentation.Get("demo_tool", null) with
        {
            Label = "Edited label",
            Hidden = true,
            Order = 12,
            LastArguments = """{"keep":9,"drop":1}"""
        });
        var updated = Pack("2.0.0", [Share("demo_tool") with
        {
            Transaction = "group", Parameters = """{"type":"object","properties":{"keep":{"type":"integer"}}}"""
        }]);
        var review = fixture.Lifecycle.ReviewInstall(updated, replaceModified: ["demo_tool"]);
        fixture.Lifecycle.Apply(review, _ => { });
        var (definition, current) = fixture.Tools.GetWithPresentation("demo_tool");
        await Assert.That(current.Hidden).IsTrue();
        await Assert.That(current.Order).IsEqualTo(12);
        await Assert.That(current.LastArguments).IsEqualTo("""{"keep":9}""");
        await Assert.That(current.TransactionMode).IsEqualTo("group");
        await Assert.That(definition.Revision).IsEqualTo(ToolDefinition.Hash(original.Tools[0].Code));
        await Assert.That(definition.ApprovalBinding()).IsNotEqualTo(originalBinding);
        await Assert.That(fixture.Packs.Owner("demo_tool")).IsEqualTo(PackStore.Identity(updated));
    }

    [Test]
    public async Task ReadAndCompetingWrite_ObserveOneCommittedState()
    {
        using var fixture = new StoreFixture();
        using var writerInsideBoundary = new ManualResetEventSlim();
        using var readerStarted = new ManualResetEventSlim();
        using var releaseWriter = new ManualResetEventSlim();
        var first = Pack("1.0.0", [Share("demo_tool"), Share("extra_tool")]);
        var competing = new PackLifecycle(new ToolStore(fixture.Tools.DirectoryPath), "2.2.0", 2022, () => null);
        var second = competing.ReviewInstall(Pack("1.0.0", [Share("demo_tool")], "acme.other"));
        var lifecycle = new PackLifecycle(fixture.Tools, "2.2.0", 2026, () =>
        {
            if (File.Exists(Path.Combine(fixture.Tools.DirectoryPath, PackJournal.FileName)))
            {
                writerInsideBoundary.Set();
                if (!releaseWriter.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            }
            return null;
        });
        var order = new ConcurrentQueue<string>();
        var reviewed = lifecycle.ReviewInstall(first);
        var writer = Task.Factory.StartNew(() => lifecycle.Apply(reviewed, member =>
        {
            var snapshot = Task.Factory.StartNew(() => new PackStore(new ToolStore(fixture.Tools.DirectoryPath)).List(), TaskCreationOptions.LongRunning)
                .WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            if (snapshot.Length != 0) throw new InvalidOperationException();
            order.Enqueue(member.Name);
        }), TaskCreationOptions.LongRunning);
        var reader = Task.Factory.StartNew(() =>
        {
            if (!writerInsideBoundary.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            readerStarted.Set();
            return new PackStore(new ToolStore(fixture.Tools.DirectoryPath)).Catalogue();
        }, TaskCreationOptions.LongRunning);
        try
        {
            await Assert.That(readerStarted.Wait(TimeSpan.FromSeconds(15))).IsTrue();
            await Assert.That(reader.IsCompleted).IsFalse();
        }
        finally { releaseWriter.Set(); }
        await writer;
        var committed = await reader;
        await Assert.That(committed.Single().Members.Select(member => member.Disposition).ToArray()).IsEquivalentTo(["managed", "managed"]);
        await Assert.That(order.ToArray().SequenceEqual(new[] { "demo_tool", "extra_tool" })).IsTrue();
        await Assert.That(() => competing.Apply(second, _ => { })).Throws<InvalidOperationException>();
    }

    // The store waits two seconds for its lock, which a busy test host can exceed.
    [Test]
    [NotInParallel]
    public async Task PresentationSaveAndCatalogueRead_ShareTheStoreLock()
    {
        using var fixture = new StoreFixture();
        using var writerEntered = new ManualResetEventSlim();
        using var readerEntered = new ManualResetEventSlim();
        using var allowWrite = new ManualResetEventSlim();
        var store = fixture.Tools;
        var original = Definition("demo_tool");
        var replacement = Definition(original.Name, "return 2;");
        store.Save(original);
        var presentation = new ToolPresentationStore(store.PresentationDirectory);
        var writer = Task.Run(() =>
        {
            using var storeLock = store.AcquireStoreLock();
            store.Save(replacement);
            writerEntered.Set();
            if (!allowWrite.Wait(TimeSpan.FromSeconds(2))) throw new TimeoutException();
            presentation.Save(original.Name, ToolPresentationStore.Defaults(original.Name, "Replacement"));
        });
        var reader = Task.Run(() =>
        {
            if (!writerEntered.Wait(TimeSpan.FromSeconds(2))) throw new TimeoutException();
            readerEntered.Set();
            return new ToolPresentationStore(store.PresentationDirectory).Get(original.Name, null);
        });
        try
        {
            await Assert.That(readerEntered.Wait(TimeSpan.FromSeconds(2))).IsTrue();
            var completed = await Task.WhenAny(reader, Task.Delay(100));
            await Assert.That(ReferenceEquals(completed, reader)).IsFalse();
        }
        finally { allowWrite.Set(); }
        await writer;
        await Assert.That((await reader).Label).IsEqualTo("Replacement");
        var snapshot = store.GetWithPresentation(original.Name);
        await Assert.That(snapshot.Definition.Revision).IsEqualTo(replacement.Revision);
        await Assert.That(snapshot.Presentation.Label).IsEqualTo("Replacement");
    }

    [Test]
    public async Task Install_RefusesWhenPermanentRibbonCapacityIsFull()
    {
        using var fixture = new StoreFixture();
        var store = fixture.Tools;
        using var storeLock = store.AcquireStoreLock();
        store.EnsureKey();
        var entries = Enumerable.Range(0, PackRibbonPlan.PackCapacity)
            .Select(index => new PackRegistration(new($"acme.pack-{index}", "1.0.0", ""), "", "", []))
            .ToArray();
        PackJournal.WriteSigned(store, PackStore.RegistryFile, ToolJson.Serialize(new PackRegistry("full", entries)));
        var incoming = Pack("1.0.0", [Share("demo_tool")]);
        await Assert.That(() => fixture.Lifecycle.ReviewInstall(incoming)).Throws<InvalidOperationException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Reopen_RecoversWriterLostOnEitherSideOfRegistryWrite(bool afterRegistryWrite)
    {
        using var fixture = new StoreFixture();
        var pack = Pack("1.0.0", [Share("demo_tool")]);
        fixture.Lifecycle.Apply(fixture.Lifecycle.ReviewInstall(pack), _ => { });
        StageRemoval(fixture, pack.Pack.Id, afterRegistryWrite);
        var reader = new ToolStore(fixture.Tools.DirectoryPath);
        var packs = new PackStore(reader);
        await Assert.That(packs.List().Length).IsEqualTo(afterRegistryWrite ? 0 : 1);
        await Assert.That(reader.List().Count).IsEqualTo(afterRegistryWrite ? 0 : 1);
        await Assert.That(File.Exists(Path.Combine(reader.PresentationDirectory, "demo_tool.json"))).IsEqualTo(!afterRegistryWrite);
        await Assert.That(Directory.Exists(Path.Combine(reader.DirectoryPath, "demo_tool"))).IsEqualTo(!afterRegistryWrite);
        await Assert.That(File.Exists(Path.Combine(reader.DirectoryPath, PackJournal.FileName))).IsFalse();
    }

    [Test]
    public async Task Commit_GateChangeAfterWritesRestoresNewDirectories()
    {
        using var fixture = new StoreFixture();
        var pack = Pack("1.0.0", [Share("demo_tool")]);
        var lifecycle = new PackLifecycle(fixture.Tools, "2.2.0", 2026, () =>
            File.Exists(Path.Combine(fixture.Tools.DirectoryPath, PackJournal.FileName)) ? "Locked during apply." : null);
        var review = lifecycle.ReviewInstall(pack);
        await Assert.That(() => lifecycle.Apply(review, _ => { })).Throws<InvalidOperationException>().WithMessage("Locked during apply.");
        await Assert.That(fixture.Tools.List().Count).IsEqualTo(0);
        await Assert.That(fixture.Packs.List().Length).IsEqualTo(0);
        await Assert.That(Directory.Exists(fixture.Tools.PresentationDirectory)).IsFalse();
    }

    [Test]
    public async Task Apply_CancellationStopsCompilationAndLeavesNoPack()
    {
        using var fixture = new StoreFixture();
        using var cancellation = new CancellationTokenSource();
        var plan = fixture.Lifecycle.ReviewInstall(Pack("1.0.0", [Share("demo_tool"), Share("extra_tool")]));
        var compiled = 0;
        await Assert.That(() => fixture.Lifecycle.Apply(plan, _ =>
        {
            compiled++;
            cancellation.Cancel();
        }, cancellation.Token)).Throws<OperationCanceledException>();
        await Assert.That(compiled).IsEqualTo(1);
        await Assert.That(fixture.Packs.List().Length).IsEqualTo(0);
    }

    [Test]
    [Arguments("registry")]
    [Arguments("missing registry")]
    [Arguments("snapshot")]
    [Arguments("journal")]
    [Arguments("missing journal")]
    public async Task Tampering_RefusesAttributionAndManagedMutation(string damagedFile)
    {
        using var fixture = new StoreFixture();
        var pack = Pack("1.0.0", [Share("demo_tool")]);
        fixture.Lifecycle.Apply(fixture.Lifecycle.ReviewInstall(pack), _ => { });
        if (damagedFile.EndsWith("journal", StringComparison.Ordinal)) StageRemoval(fixture, pack.Pack.Id, false);
        var filename = damagedFile switch
        {
            "snapshot" => PackStore.SnapshotFile(pack.Pack.Id),
            "journal" or "missing journal" => PackJournal.FileName,
            _ => PackStore.RegistryFile
        };
        var path = Path.Combine(fixture.Tools.DirectoryPath, filename);
        if (damagedFile.StartsWith("missing", StringComparison.Ordinal)) File.Delete(path);
        else File.AppendAllText(path, " ");
        await Assert.That(() => fixture.Packs.Catalogue()).Throws<InvalidOperationException>();
        await Assert.That(() => fixture.Lifecycle.ReviewRemove(pack.Pack.Id)).Throws<InvalidOperationException>();
        if (damagedFile.EndsWith("journal", StringComparison.Ordinal))
            await Assert.That(() => fixture.Tools.List()).Throws<InvalidOperationException>();
    }

    // The store waits two seconds for its lock, which a busy test host can exceed.
    [Test]
    [NotInParallel]
    public async Task Migration_ConcurrentNewReadersCopyOnlyApprovedLooseDataOnce()
    {
        using var fixture = new StoreFixture();
        var legacy = new ToolStore(Path.Combine(fixture.Root, "legacy"));
        var legacyPresentation = Path.Combine(fixture.Root, "legacy-presentation");
        var old = Definition("demo_tool");
        legacy.Save(old);
        legacy.Save(Definition("demo_tool", "return 2;"));
        legacy.Save(Definition("bad_tool"));
        legacy.Save(Definition("proto_tool") with { Pack = Manifest("1.0.0") });
        File.Delete(Path.Combine(legacy.DirectoryPath, "bad_tool", old.Revision + ".approved"));
        new ToolPresentationStore(legacyPresentation).Save(old.Name, new ToolPresentation { Label = "Local label", Hidden = true });
        ToolStore NewClient() => new(fixture.Tools.DirectoryPath, legacy.DirectoryPath, legacyPresentation);
        var clients = await Task.WhenAll(Task.Run(() => NewClient().GetWithPresentation(old.Name)),
            Task.Run(() => NewClient().GetWithPresentation(old.Name)));
        await Assert.That(clients.All(client => client.Definition.Code == "return 2;\n" && client.Presentation.Label == "Local label")).IsTrue();
        var migrated = NewClient();
        await Assert.That(new PackStore(migrated).HasLegacyEpoch).IsTrue();
        await Assert.That(new PackStore(migrated).List().Length).IsEqualTo(0);
        await Assert.That(migrated.List().Count).IsEqualTo(1);
        await Assert.That(File.Exists(Path.Combine(migrated.DirectoryPath, old.Name, old.Revision + ".approved"))).IsTrue();
        legacy.Save(Definition("demo_tool", "return 3;"));
        migrated.Save(Definition("new_tool"));
        await Assert.That(NewClient().Get(old.Name).Code).IsEqualTo("return 2;\n");
        await Assert.That(legacy.Get(old.Name).Code).IsEqualTo("return 3;\n");
        await Assert.That(() => legacy.Get("new_tool")).Throws<InvalidOperationException>();
        File.Delete(Path.Combine(migrated.DirectoryPath, ".migration"));
        await Assert.That(() => NewClient().List()).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task ReservedPublisher_RequiresAnExactReleasePin()
    {
        using var fixture = new StoreFixture();
        var pack = Pack("1.0.0", [Share("demo_tool")], "modelmcp.fixture-test");
        await Assert.That(() => fixture.Lifecycle.ReviewInstall(pack)).Throws<ArgumentException>();
        var pins = new Dictionary<string, IReadOnlyList<string>> { [pack.Pack.Id] = [pack.Fingerprint] };
        var pinned = new PackLifecycle(fixture.Tools, "2.2.0", 2026, () => null, pins);
        await Assert.That(pinned.ReviewInstall(pack).Review.PublisherTrust).IsEqualTo("pinned");
        await Assert.That(() => pinned.ReviewInstall(Pack("1.0.1", [Share("demo_tool")], pack.Pack.Id))).Throws<ArgumentException>();
    }

    [Test]
    public async Task SnapshotMatchesSeparateReadsOfToolsPacksAndPresentations()
    {
        using var fixture = new StoreFixture();
        fixture.Tools.Save(Definition("loose_tool"));
        fixture.Lifecycle.Apply(fixture.Lifecycle.ReviewInstall(Pack("1.0.0", [Share("demo_tool"), Share("other_tool")])), _ => { });
        var presentations = new ToolPresentationStore(fixture.Tools.PresentationDirectory);
        presentations.Save("loose_tool", ToolPresentationStore.Defaults("loose_tool", "Renamed") with { Order = 7 });
        presentations.Save("other_tool", presentations.Get("other_tool", null) with { Label = "Changed" });
        Directory.CreateDirectory(Path.Combine(fixture.Tools.DirectoryPath, "broken_tool"));
        Directory.CreateDirectory(Path.Combine(fixture.Tools.DirectoryPath, "Not a tool name"));

        var snapshot = ToolStoreSnapshot.Read(fixture.Tools);
        var tools = fixture.Tools.List(out var invalid);

        await Assert.That(snapshot.Tools.Select(tool => tool.ApprovalBinding())).IsEquivalentTo(tools.Select(tool => tool.ApprovalBinding()));
        foreach (var tool in tools)
            await Assert.That(snapshot[tool.Name].Presentation).IsEqualTo(presentations.Get(tool.Name, null));
        await Assert.That(snapshot.Invalid.Select(entry => entry.Tool)).IsEquivalentTo(invalid);
        await Assert.That(snapshot.Packs.Single().Members.Select(member => member.Disposition)).IsEquivalentTo(["managed", "modified"]);

        var ribbon = ToolStoreSnapshot.TryRead(fixture.Tools)!;
        await Assert.That(ribbon["demo_tool"].Definition.ApprovalBinding()).IsEqualTo(snapshot["demo_tool"].Definition.ApprovalBinding());
        await Assert.That(ribbon["loose_tool"].Presentation.Label).IsEqualTo("Renamed");
    }

    [Test]
    public async Task RibbonReadDoesNotWaitWhileAnotherProcessHoldsTheStore()
    {
        using var fixture = new StoreFixture();
        fixture.Tools.Save(Definition("loose_tool"));
        var timer = System.Diagnostics.Stopwatch.StartNew();
        using (new FileStream(Path.Combine(fixture.Tools.DirectoryPath, ".lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.That(ToolStoreSnapshot.TryRead(fixture.Tools)).IsNull();
            await Assert.That(timer.ElapsedMilliseconds).IsLessThan(1500);
            await Assert.That(() => ToolStoreSnapshot.Read(fixture.Tools)).Throws<InvalidOperationException>();
        }
        await Assert.That(ToolStoreSnapshot.TryRead(fixture.Tools)!.Tools.Single().Name).IsEqualTo("loose_tool");
    }

    [Test]
    public async Task RibbonReadReportsAPermanentAccessErrorInsteadOfABusyStore()
    {
        using var fixture = new StoreFixture();
        fixture.Tools.Save(Definition("loose_tool"));
        var path = Path.Combine(fixture.Tools.DirectoryPath, ".lock");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var error = Assert.Throws<InvalidOperationException>(() => ToolStoreSnapshot.TryRead(fixture.Tools));
            await Assert.That(error.Message).DoesNotContain("busy");
            await Assert.That(error.Message).DoesNotContain(fixture.Tools.DirectoryPath);
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
        await Assert.That(ToolStoreSnapshot.TryRead(fixture.Tools)).IsNotNull();
    }

    [Test]
    public async Task RibbonReadDoesNotMigrateWhileTheLegacyStoreIsBusy()
    {
        using var fixture = new StoreFixture();
        var legacy = new ToolStore(Path.Combine(fixture.Root, "tools"));
        legacy.Save(Definition("old_tool"));
        var store = new ToolStore(fixture.Tools.DirectoryPath, legacy.DirectoryPath, Path.Combine(fixture.Root, "tool-presentation"));
        using (new FileStream(Path.Combine(legacy.DirectoryPath, ".lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.That(ToolStoreSnapshot.TryRead(store)).IsNull();
        await Assert.That(ToolStoreSnapshot.TryRead(store)!.Tools.Single().Name).IsEqualTo("old_tool");
    }

    [Test]
    public async Task SnapshotKeepsSavedToolsWhenAPackSnapshotIsDamaged()
    {
        using var fixture = new StoreFixture();
        var pack = Pack("1.0.0", [Share("demo_tool")]);
        fixture.Tools.Save(Definition("loose_tool"));
        fixture.Lifecycle.Apply(fixture.Lifecycle.ReviewInstall(pack), _ => { });
        File.AppendAllText(Path.Combine(fixture.Tools.DirectoryPath, PackStore.SnapshotFile(pack.Pack.Id)), " ");

        var snapshot = ToolStoreSnapshot.Read(fixture.Tools);

        await Assert.That(snapshot.Tools.Select(tool => tool.Name)).IsEquivalentTo(["demo_tool", "loose_tool"]);
        await Assert.That(() => snapshot.Packs).Throws<InvalidOperationException>();
    }

    private static string ReadRegistry(StoreFixture fixture) => File.ReadAllText(Path.Combine(fixture.Tools.DirectoryPath, PackStore.RegistryFile));

    private static void StageRemoval(StoreFixture fixture, string packId, bool afterRegistryWrite)
    {
        var tools = fixture.Tools;
        using var storeLock = tools.AcquireStoreLock();
        var registry = ToolJson.Serialize(new PackRegistry(Guid.NewGuid().ToString("N"), []));
        var entry = new PackJournalEntry(PackJournal.Hash(PackJournal.ReadSigned(tools, PackStore.RegistryFile)),
            PackJournal.Hash(registry)!,
            [PackJournal.Capture(tools, "demo_tool/active", null), PackJournal.Capture(tools, ".presentation/demo_tool.json", null),
                PackJournal.Capture(tools, PackStore.SnapshotFile(packId), null)], [], ["demo_tool"], []);
        PackJournal.Write(tools, entry);
        PackJournal.ApplyFiles(tools, entry);
        if (afterRegistryWrite) PackJournal.WriteSigned(tools, PackStore.RegistryFile, registry);
    }

    private static ToolDefinition Definition(string name, string code = "return 1;") => new()
    {
        Name = name,
        Description = "Sample tool.",
        Parameters = """{"type":"object"}""",
        Mode = "read",
        Code = ToolDefinition.Normalize(code),
        Revision = ToolDefinition.Hash(code)
    };

    private static ToolShare Share(string name, string code = "return 1;") => ToolShare.From(Definition(name, code),
        ToolPresentationStore.Defaults(name, null));

    private static PackManifest Manifest(string version, string id = "acme.sample") => new()
    {
        Id = id,
        Name = "Sample tools",
        Version = version,
        MinProductVersion = "2.2.0",
        Publisher = "Acme",
        Description = "Sample tools.",
        RevitYears = [2022, 2026]
    };

    private static PackExchange Pack(string version, ToolShare[] tools, string id = "acme.sample") => ToolShare.CreatePack(Manifest(version, id), tools);

    private sealed class StoreFixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "model-mcp-packs-" + Guid.NewGuid().ToString("N"));
        internal ToolStore Tools => new(Path.Combine(Root, "tools-v2"));
        internal PackStore Packs => new(Tools);
        internal PackLifecycle Lifecycle => new(Tools, "2.2.0", 2026, () => null);

        public void Dispose()
        {
            // Windows can keep .lock briefly busy after its handle closes; retry instead of failing the test on cleanup.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (Directory.Exists(Root)) Directory.Delete(Root, true);
                    return;
                }
                catch (IOException) when (attempt < 40) { Thread.Sleep(50); }
            }
        }
    }
}
