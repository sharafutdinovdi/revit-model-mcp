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
