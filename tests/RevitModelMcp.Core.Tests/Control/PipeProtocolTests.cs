using System.Text;
using System.Text.Json;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Models;

namespace RevitModelMcp.Core.Tests.Control;

public sealed class PipeProtocolTests
{
    [Test]
    public async Task SubmitMessageRoundTripsItsJobObject()
    {
        const string job = "{\"command\":\"query-elements\",\"jobId\":\"j1\",\"clientId\":\"c1\",\"limit\":25," +
                           "\"categories\":[\"Walls\",\"Двери\"],\"parameterFilters\":[{\"name\":\"Mark\",\"value\":\"A \\\"1\\\"\"}]," +
                           "\"weird key\":{\"nested\":null,\"flag\":true,\"ratio\":1.5e3}}";
        var line = "{\"type\":\"submit\",\"id\":\"r1\",\"job\":" + job + "}";

        var parsed = PipeProtocol.Parse(line);
        var reparsed = PipeProtocol.Parse(PipeProtocol.Serialize(parsed));

        await Assert.That(reparsed.Type).IsEqualTo("submit");
        await Assert.That(reparsed.Id).IsEqualTo("r1");
        using var expected = JsonDocument.Parse(job);
        using var actual = JsonDocument.Parse(reparsed.Job!);
        await Assert.That(SameJson(expected.RootElement, actual.RootElement)).IsTrue();
    }

    [Test]
    public async Task HelloRoundTripsItsPolicyObject()
    {
        var hello = new PipeMessage { Type = "hello", Policy = "{\"readOnly\":\"true\",\"toolDeny\":\"delete\"}" };

        var reparsed = PipeProtocol.Parse(PipeProtocol.Serialize(hello));

        using var actual = JsonDocument.Parse(reparsed.Policy!);
        await Assert.That(actual.RootElement.GetProperty("readOnly").GetString()).IsEqualTo("true");
        await Assert.That(actual.RootElement.GetProperty("toolDeny").GetString()).IsEqualTo("delete");
    }

    [Test]
    [Arguments(null)]
    [Arguments("doc:stable")]
    public async Task HelloPreservesOptionalDocumentIdentity(string? documentId)
    {
        var hello = new PipeMessage
        {
            Type = "hello",
            Documents = [new InstanceDocument { Title = "Same", DocumentId = documentId }]
        };
        var parsed = PipeProtocol.Parse(PipeProtocol.Serialize(hello));
        await Assert.That(parsed.Documents![0].DocumentId).IsEqualTo(documentId);
    }

    [Test]
    [Arguments("{\"type\":\"status\",\"jobId\":\"j1\"}", null)]
    [Arguments("{\"type\":\"status\",\"jobId\":\"j1\",\"keep\":true,\"later\":1}", true)]
    public async Task StatusKeepIsOptionalAndUnknownFieldsAreIgnored(string line, bool? keep)
    {
        var parsed = PipeProtocol.Parse(line);
        await Assert.That(parsed.Keep).IsEqualTo(keep);
        await Assert.That(PipeProtocol.Parse(PipeProtocol.Serialize(parsed)).Keep).IsEqualTo(keep);
    }

    [Test]
    [Arguments(null)]
    [Arguments("{\"steps\":{\"completed\":1,\"total\":3,\"current\":\"move\"}}")]
    public async Task JobProgressRoundTrips(string? progress)
    {
        var message = new PipeMessage { Type = "job", JobId = "batch", State = "running", Progress = progress };
        var line = PipeProtocol.Serialize(message);
        var parsed = PipeProtocol.Parse(line);
        await Assert.That(parsed.Progress).IsEqualTo(progress);
        using var json = JsonDocument.Parse(line);
        await Assert.That(json.RootElement.TryGetProperty("progress", out _)).IsEqualTo(progress is not null);
    }

    [Test]
    public async Task StoredProgressChangesAreThrottledAndRetried()
    {
        var tracker = new PipeProgressTracker();
        const string first = """{"steps":{"completed":1,"total":3}}""";
        const string second = """{"steps":{"completed":2,"total":3}}""";
        await Assert.That(tracker.ShouldPush("running", first, TimeSpan.Zero)).IsTrue();
        await Assert.That(tracker.ShouldPush("running", first, TimeSpan.FromSeconds(1))).IsFalse();
        await Assert.That(tracker.ShouldPush("running", second, TimeSpan.FromMilliseconds(499))).IsFalse();
        await Assert.That(tracker.ShouldPush("running", second, TimeSpan.FromMilliseconds(500))).IsTrue();
        await Assert.That(tracker.ShouldPush("running", second, TimeSpan.FromSeconds(2))).IsFalse();
    }

    [Test]
    public async Task StateChangesAreImmediateAndProgressExtractionIgnoresOtherResultChanges()
    {
        var tracker = new PipeProgressTracker();
        await Assert.That(tracker.ShouldPush("queued", null, TimeSpan.Zero)).IsTrue();
        await Assert.That(tracker.ShouldPush("running", null, TimeSpan.FromMilliseconds(1))).IsTrue();
        const string response = """{"data":{"steps":[],"progress":{"steps":{"completed":1,"total":2,"current":"move"}}}}""";
        await Assert.That(PipeProtocol.ReadProgress(response))
            .IsEqualTo("""{"steps":{"completed":1,"total":2,"current":"move"}}""");
        await Assert.That(PipeProtocol.ReadProgress("""{"data":{"steps":[]}}""")).IsNull();
        await Assert.That(PipeProtocol.ReadProgress(null)).IsNull();
        await Assert.That(PipeProtocol.ReadProgress("""{"data":{"currentIndex":1,"total":2,"currentPath":"A.rvt","models":[]}}"""))
            .IsEqualTo("""{"currentIndex":1,"total":2,"currentPath":"A.rvt"}""");
    }

    private static bool SameJson(JsonElement left, JsonElement right) =>
        left.ValueKind == right.ValueKind && left.ValueKind switch
        {
            JsonValueKind.Object => left.EnumerateObject().Count() == right.EnumerateObject().Count() &&
                                    left.EnumerateObject().All(property =>
                                        right.TryGetProperty(property.Name, out var value) &&
                                        SameJson(property.Value, value)),
            JsonValueKind.Array => left.GetArrayLength() == right.GetArrayLength() &&
                                   left.EnumerateArray().Zip(right.EnumerateArray())
                                       .All(pair => SameJson(pair.First, pair.Second)),
            JsonValueKind.String => left.GetString() == right.GetString(),
            JsonValueKind.Number => left.GetDouble() == right.GetDouble(),
            _ => true
        };

    [Test]
    public async Task HelloReplyAndJobPushRoundTrip()
    {
        var hello = new PipeMessage
        {
            Type = "hello",
            Id = "r0",
            Protocol = PipeProtocol.Version,
            InstanceId = "0f8fad5bd9cb469fa16570867728950e",
            Pid = 4242,
            RevitVersion = "2026",
            AddinVersion = "0.6.0",
            ProtocolVersion = 1,
            Commands = ["ping", "document-info"],
            Documents =
            [
                new InstanceDocument { Title = "Tower \"A\"", Path = @"C:\Models\Tower.rvt", IsActive = true },
                new InstanceDocument { Title = "Door", Path = "", IsFamilyDocument = true }
            ]
        };
        var push = new PipeMessage
        {
            Type = "job",
            JobId = "j1",
            State = "done",
            Position = 0,
            Cancelled = false,
            Result = "{\n  \"command\": \"ping\",\n  \"success\": true\n}"
        };

        var helloLine = PipeProtocol.Serialize(hello);
        var pushLine = PipeProtocol.Serialize(push);
        var helloBack = PipeProtocol.Parse(helloLine);
        var pushBack = PipeProtocol.Parse(pushLine);

        await Assert.That(helloLine.Contains('\n')).IsFalse();
        await Assert.That(pushLine.Contains('\n')).IsFalse();
        await Assert.That(helloBack.Pid).IsEqualTo(4242);
        await Assert.That(helloBack.AddinVersion).IsEqualTo("0.6.0");
        await Assert.That(helloBack.ProtocolVersion).IsEqualTo(1);
        await Assert.That(helloBack.Commands![1]).IsEqualTo("document-info");
        await Assert.That(helloBack.InstanceId).IsEqualTo(hello.InstanceId);
        await Assert.That(helloBack.Documents!.Count).IsEqualTo(2);
        await Assert.That(helloBack.Documents[0].Title).IsEqualTo("Tower \"A\"");
        await Assert.That(helloBack.Documents[0].Path).IsEqualTo(@"C:\Models\Tower.rvt");
        await Assert.That(helloBack.Documents[0].IsActive).IsTrue();
        await Assert.That(helloBack.Documents[1].IsFamilyDocument).IsTrue();
        await Assert.That(pushBack.State).IsEqualTo("done");
        await Assert.That(pushBack.Cancelled!.Value).IsFalse();
        using var result = JsonDocument.Parse(pushBack.Result!);
        await Assert.That(result.RootElement.GetProperty("success").GetBoolean()).IsTrue();
    }

    [Test]
    [Arguments("[1,2]")]
    [Arguments("{\"id\":\"r1\"}")]
    [Arguments("{\"type\":\"submit\",\"job\":\"{}\"}")]
    [Arguments("{\"type\":7}")]
    [Arguments("""{"type":"job","progress":[]}""")]
    [Arguments("{\"type\":")]
    public async Task InvalidMessagesAreRejected(string line)
    {
        await Assert.That(() => PipeProtocol.Parse(line)).Throws<PipeProtocolException>();
    }

    [Test]
    public async Task OversizeMessageIsRejectedByParserAndReader()
    {
        var padding = new string('x', PipeProtocol.MaxMessageBytes);
        var line = "{\"type\":\"submit\",\"job\":{\"command\":\"ping\",\"pad\":\"" + padding + "\"}}";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(line + "\n"));

        await Assert.That(() => PipeProtocol.Parse(line)).Throws<PipeProtocolException>();
        await Assert.That(async () => await new PipeLineReader(stream).ReadLineAsync(CancellationToken.None))
            .Throws<PipeProtocolException>();
    }

    [Test]
    public async Task ReaderSplitsLinesAtTheLimitAndReportsEndOfStream()
    {
        var atLimit = new string('a', PipeProtocol.MaxMessageBytes);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("{\"type\":\"hello\"}\r\n" + atLimit + "\n"));
        var reader = new PipeLineReader(stream);

        await Assert.That(await reader.ReadLineAsync(CancellationToken.None)).IsEqualTo("{\"type\":\"hello\"}");
        await Assert.That((await reader.ReadLineAsync(CancellationToken.None))!.Length).IsEqualTo(atLimit.Length);
        await Assert.That(await reader.ReadLineAsync(CancellationToken.None)).IsNull();
    }
}
