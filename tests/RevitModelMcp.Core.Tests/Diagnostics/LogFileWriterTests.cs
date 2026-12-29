using RevitModelMcp.Core.Diagnostics;

namespace RevitModelMcp.Core.Tests.Diagnostics;

public sealed class LogFileWriterTests
{
    [Test]
    public async Task Write_TwoWritersAtOnceLoseNoLine()
    {
        var directory = CreateDirectory();
        try
        {
            var mutexName = "RevitModelMcp.Test." + Guid.NewGuid().ToString("N");
            var first = new LogFileWriter(() => directory, () => null, mutexName);
            var second = new LogFileWriter(() => directory, () => null, mutexName);

            await Task.WhenAll(
                Task.Run(() => WriteLines(first, "first")),
                Task.Run(() => WriteLines(second, "second")));
            await Flush(first);
            await Flush(second);

            var lines = ReadLines(directory);
            await Assert.That(lines).Count().IsEqualTo(400);
            await Assert.That(lines.Distinct()).Count().IsEqualTo(400);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Test]
    public async Task Write_WhileAnotherProcessHoldsTheFileReturnsAtOnceAndWritesLater()
    {
        var directory = CreateDirectory();
        try
        {
            var writer = new LogFileWriter(() => directory, () => null, "RevitModelMcp.Test." + Guid.NewGuid().ToString("N"));
            writer.Write("one");
            await Flush(writer);
            using (new FileStream(Directory.GetFiles(directory).Single(), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                writer.Write("two");
                writer.Write("three");
                await Assert.That(writer.TryFlush(0)).IsFalse();
            }
            await Flush(writer);

            await Assert.That(ReadLines(directory)).IsEquivalentTo(["one", "two", "three"]);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Test]
    public async Task Write_DoesNotWaitForASlowFolder()
    {
        var directory = CreateDirectory();
        try
        {
            using var folderAnswers = new ManualResetEventSlim();
            var answeredInTime = false;
            var writer = new LogFileWriter(() =>
            {
                answeredInTime = folderAnswers.Wait(TimeSpan.FromSeconds(10));
                return directory;
            }, () => null, "RevitModelMcp.Test." + Guid.NewGuid().ToString("N"));

            writer.Write("one");
            folderAnswers.Set();
            await Flush(writer);

            await Assert.That(answeredInTime).IsTrue();
            await Assert.That(ReadLines(directory)).IsEquivalentTo(["one"]);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Test]
    public async Task Write_AfterAFullQueueContinuesWhenTheFolderReturns()
    {
        var directory = CreateDirectory();
        try
        {
            var attempts = 0;
            var available = false;
            var writer = new LogFileWriter(() =>
            {
                Interlocked.Increment(ref attempts);
                return Volatile.Read(ref available) ? directory : throw new IOException("The folder is not available.");
            }, () => null, "RevitModelMcp.Test." + Guid.NewGuid().ToString("N"), retryDelayMilliseconds: 1);

            for (var index = 0; index < LogFileWriter.MaximumPendingLines; index++) writer.Write($"line {index}");
            for (var wait = 0; wait < 500 && Volatile.Read(ref attempts) < LogFileWriter.MaximumAttempts; wait++) await Task.Delay(10);
            Volatile.Write(ref available, true);
            for (var wait = 0; wait < 500 && Directory.GetFiles(directory).Length == 0; wait++)
            {
                writer.Write("next");
                await Task.Delay(10);
            }
            // The file appears before the queue is empty, and a full queue drops new lines.
            await Flush(writer);
            writer.Write("last");
            await Flush(writer);

            var lines = ReadLines(directory);
            await Assert.That(lines[0]).IsEqualTo("line 0");
            await Assert.That(lines[^1]).IsEqualTo("last");
        }
        finally { Directory.Delete(directory, true); }
    }

    [Test]
    public async Task Flush_RepeatsUntilTheFileIsFree()
    {
        var directory = CreateDirectory();
        try
        {
            // The background writer waits a minute after its first failure, so only Flush can write the line.
            var attempts = 0;
            var writer = new LogFileWriter(
                () => Interlocked.Increment(ref attempts) > 4 ? directory : throw new IOException("The file is busy."),
                () => null, "RevitModelMcp.Test." + Guid.NewGuid().ToString("N"), retryDelayMilliseconds: 60_000);

            writer.Write("last");

            await Assert.That(writer.Flush(10_000)).IsTrue();
            await Assert.That(ReadLines(directory)).IsEquivalentTo(["last"]);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Test]
    public async Task Flush_StopsWaitingForAFolderThatDoesNotAnswer()
    {
        var folderAnswers = new ManualResetEventSlim();
        var writer = new LogFileWriter(() =>
        {
            folderAnswers.Wait(TimeSpan.FromSeconds(30));
            throw new IOException("The folder is not available.");
        }, () => null, "RevitModelMcp.Test." + Guid.NewGuid().ToString("N"));
        writer.Write("last");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var flushed = writer.Flush(50);
        watch.Stop();
        folderAnswers.Set();

        await Assert.That(flushed).IsFalse();
        await Assert.That(watch.Elapsed).IsLessThan(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task Write_BrokenFolderDoesNotStopTheCaller()
    {
        var file = Path.GetTempFileName();
        try
        {
            var writer = new LogFileWriter(() => Path.Combine(file, "Logs"), () => null, "RevitModelMcp.Test." + Guid.NewGuid().ToString("N"));

            writer.Write("one");
            writer.DeleteExpiredFiles();

            await Assert.That(writer.TryFlush(0)).IsFalse();
        }
        finally { File.Delete(file); }
    }

    [Test]
    public async Task Write_FullFileContinuesInANumberedFile()
    {
        var directory = CreateDirectory();
        try
        {
            var path = Path.Combine(directory, $"RevitModelMcp-{DateTime.Now:yyyyMMdd}.log");
            using (var stream = File.Create(path)) stream.SetLength(LogFileWriter.FileSizeLimitBytes);
            var writer = new LogFileWriter(() => directory, () => null, "RevitModelMcp.Test." + Guid.NewGuid().ToString("N"));

            writer.Write("next");
            await Flush(writer);

            var next = Directory.GetFiles(directory, "*_001.log").Single();
            await Assert.That((await File.ReadAllTextAsync(next)).Trim()).IsEqualTo("next");
            await Assert.That(new FileInfo(path).Length).IsEqualTo(LogFileWriter.FileSizeLimitBytes);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Test]
    public async Task DeleteExpiredFiles_KeepsTheNewestFilesAndTheRetentionDays()
    {
        var directory = CreateDirectory();
        try
        {
            for (var day = 1; day <= 20; day++)
            {
                var path = Path.Combine(directory, $"RevitModelMcp-202601{day:00}.log");
                await File.WriteAllTextAsync(path, "old");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(day - 21));
            }

            new LogFileWriter(() => directory, () => null, "RevitModelMcp.Test." + Guid.NewGuid().ToString("N")).DeleteExpiredFiles();
            await Assert.That(Directory.GetFiles(directory)).Count().IsEqualTo(LogFileWriter.RetainedFileCountLimit);

            new LogFileWriter(() => directory, () => 3, "RevitModelMcp.Test." + Guid.NewGuid().ToString("N")).DeleteExpiredFiles();
            await Assert.That(Directory.GetFiles(directory).Select(path => Path.GetFileName(path)!))
                .IsEquivalentTo(["RevitModelMcp-20260119.log", "RevitModelMcp-20260120.log"]);
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void WriteLines(LogFileWriter writer, string name)
    {
        for (var index = 0; index < 200; index++) writer.Write($"{name} {index}");
    }

    private static async Task Flush(LogFileWriter writer)
    {
        for (var attempt = 0; attempt < 100 && !writer.TryFlush(100); attempt++) await Task.Delay(20);
    }

    private static string[] ReadLines(string directory) => Directory.GetFiles(directory).SelectMany(File.ReadAllLines).ToArray();

    private static string CreateDirectory() => Directory.CreateTempSubdirectory("rmm-log-").FullName;
}
