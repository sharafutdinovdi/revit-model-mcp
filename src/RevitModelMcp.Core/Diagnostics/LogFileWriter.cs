using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace RevitModelMcp.Core.Diagnostics;

/// <summary>
///     Appends lines to the daily log file that all Revit processes of one user share.
///     Write only adds the line to a queue. A background task writes the file, so a caller never waits for the disk. No method throws.
/// </summary>
internal sealed class LogFileWriter(
    Func<string> resolveDirectory, Func<int?> retentionDays, string mutexName, int retryDelayMilliseconds = 100)
{
    internal const long FileSizeLimitBytes = 10 * 1024 * 1024;
    internal const int RetainedFileCountLimit = 14;
    private const int SameDayRotatedFileCountLimit = 10;
    internal const int MaximumPendingLines = 1000;
    internal const int MaximumAttempts = 20;
    private const int FlushPauseMilliseconds = 10;
    private static readonly UTF8Encoding Utf8WithoutBom = new(false);
    private readonly ConcurrentQueue<string> _pending = new();
    private readonly object _fileLock = new();
    private readonly Mutex? _processLock = CreateMutex(mutexName);
    private int _writing;

    public void Write(string line)
    {
        // A full queue drops the new line, but the next attempt still starts and can empty the queue.
        if (_pending.Count < MaximumPendingLines) _pending.Enqueue(line);
        if (Interlocked.Exchange(ref _writing, 1) == 0) _ = Task.Run(WritePendingAsync);
    }

    public void DeleteExpiredFiles()
    {
        try { DeleteExpiredFiles(resolveDirectory()); }
        catch
        {
            // Old files must not stop the start of the add-in.
        }
    }

    /// <summary>Writes the waiting lines. Returns false when the file is busy or cannot be written; the lines stay in the queue.</summary>
    public bool TryFlush(int waitMilliseconds)
    {
        if (!Monitor.TryEnter(_fileLock, waitMilliseconds)) return false;
        var ownsMutex = false;
        try
        {
            if (_pending.IsEmpty) return true;
            if (_processLock is not null)
            {
                try { ownsMutex = _processLock.WaitOne(waitMilliseconds); }
                catch (AbandonedMutexException) { ownsMutex = true; }
                if (!ownsMutex) return false;
            }
            var lines = _pending.ToArray();
            Append(string.Join(Environment.NewLine, lines) + Environment.NewLine);
            for (var index = 0; index < lines.Length; index++) _pending.TryDequeue(out _);
            return true;
        }
        catch
        {
            // Diagnostic failures must not escape into Revit or interrupt the main response.
            return false;
        }
        finally
        {
            if (ownsMutex) _processLock!.ReleaseMutex();
            Monitor.Exit(_fileLock);
        }
    }

    /// <summary>Repeats the write until it succeeds or the time is over. The disk work runs on another thread, so a folder that does not answer cannot hold the caller longer.</summary>
    public bool Flush(int maximumMilliseconds)
    {
        var watch = Stopwatch.StartNew();
        var flush = Task.Run(() =>
        {
            while (!TryFlush(FlushPauseMilliseconds))
            {
                if (watch.ElapsedMilliseconds >= maximumMilliseconds) return false;
                Thread.Sleep(FlushPauseMilliseconds);
            }
            return true;
        });
        return flush.Wait(maximumMilliseconds) && flush.Result;
    }

    private async Task WritePendingAsync()
    {
        var attempts = 0;
        do
        {
            while (!TryFlush(retryDelayMilliseconds) && ++attempts < MaximumAttempts)
                await Task.Delay(retryDelayMilliseconds).ConfigureAwait(false);
            Volatile.Write(ref _writing, 0);
        }
        // A line can arrive between the last flush and the reset of the flag.
        while (attempts < MaximumAttempts && !_pending.IsEmpty && Interlocked.Exchange(ref _writing, 1) == 0);
    }

    private void Append(string text)
    {
        var directory = resolveDirectory();
        Directory.CreateDirectory(directory);
        var path = RotateBySize(Path.Combine(directory, $"RevitModelMcp-{DateTime.Now:yyyyMMdd}.log"), out var rotated);
        var bytes = Utf8WithoutBom.GetBytes(text);
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete))
            stream.Write(bytes, 0, bytes.Length);
        if (rotated) DeleteExpiredFiles(directory);
    }

    private static Mutex? CreateMutex(string name)
    {
        try { return new Mutex(false, name); }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            // A Revit with other rights owns the name. The exclusive file handle still protects each append.
            return null;
        }
    }

    private static string RotateBySize(string path, out bool rotated)
    {
        rotated = false;
        if (!File.Exists(path) || new FileInfo(path).Length < FileSizeLimitBytes) return path;

        var directory = Path.GetDirectoryName(path)!;
        var fileName = Path.GetFileNameWithoutExtension(path);
        for (var index = 1; index <= SameDayRotatedFileCountLimit; index++)
        {
            var rotatedPath = Path.Combine(directory, $"{fileName}_{index:000}.log");
            if (!File.Exists(rotatedPath))
            {
                rotated = true;
                return rotatedPath;
            }
            if (new FileInfo(rotatedPath).Length < FileSizeLimitBytes) return rotatedPath;
        }

        var oldestPath = Enumerable.Range(1, SameDayRotatedFileCountLimit)
            .Select(index => Path.Combine(directory, $"{fileName}_{index:000}.log"))
            .OrderBy(File.GetLastWriteTimeUtc)
            .First();
        File.Delete(oldestPath);
        rotated = true;
        return oldestPath;
    }

    private void DeleteExpiredFiles(string directory)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, $"RevitModelMcp-{DateTime.Now:yyyyMMdd}_*.log")
                         .OrderByDescending(File.GetLastWriteTimeUtc)
                         .Skip(SameDayRotatedFileCountLimit))
            {
                File.Delete(file);
            }

            foreach (var file in Directory.EnumerateFiles(directory, "RevitModelMcp-*.log")
                         .OrderByDescending(File.GetLastWriteTimeUtc)
                         .Skip(RetainedFileCountLimit))
            {
                File.Delete(file);
            }

            if (retentionDays() is int days)
            {
                var cutoff = DateTime.UtcNow.AddDays(-days);
                foreach (var file in Directory.EnumerateFiles(directory, "RevitModelMcp-*.log")
                             .Where(file => File.GetLastWriteTimeUtc(file) < cutoff))
                {
                    File.Delete(file);
                }
            }
        }
        catch
        {
            // Logging must continue even if rotation fails.
        }
    }
}
