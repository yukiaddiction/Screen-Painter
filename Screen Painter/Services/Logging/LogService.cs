using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui.Storage;

namespace Screen_Painter.Services.Logging;

public class LogService
{
    private const int DefaultTailLines = 500;

    public string GetLogFilePath()
    {
        return Path.Combine(FileSystem.AppDataDirectory, "logs", "app.log");
    }

    public async Task<string> ReadTailAsync(int lineCount = DefaultTailLines)
    {
        var lines = await ReadTailLinesAsync(lineCount);
        return lines.Count == 0 ? "No logs recorded yet." : string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// The lines nearest the end of the log, oldest first, for the paged viewer.
    ///
    /// <para>
    /// Files are streamed oldest-first through a ring buffer sized to the requested window, so the
    /// viewer never materialises the whole log to show its last page. <paramref name="skipFromEnd"/>
    /// pages backwards: the returned block ends that many lines before the newest one.
    /// </para>
    /// </summary>
    public Task<List<string>> ReadTailLinesAsync(int take, int skipFromEnd = 0, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var result = new List<string>();
            if (take <= 0)
                return result;

            var logDir = Path.Combine(FileSystem.AppDataDirectory, "logs");
            if (!Directory.Exists(logDir))
                return result;

            int capacity = take + Math.Max(0, skipFromEnd);
            var ring = new Queue<string>(Math.Min(capacity, 4096));

            foreach (var file in GetSortedLogFiles(logDir))
            {
                ct.ThrowIfCancellationRequested();
                foreach (var line in ReadLinesShared(file))
                {
                    ct.ThrowIfCancellationRequested();
                    ring.Enqueue(line);
                    if (ring.Count > capacity)
                        ring.Dequeue();
                }
            }

            if (ring.Count == 0)
                return result;

            var tail = ring.ToArray();
            int end = Math.Max(0, tail.Length - Math.Max(0, skipFromEnd));
            int start = Math.Max(0, end - take);
            for (int i = start; i < end; i++)
                result.Add(tail[i]);

            return result;
        }, ct);
    }

    /// <summary>
    /// Reads a log file while the logger may still be appending to it. <c>File.ReadAllText</c> opens
    /// with a share mode that fails when an append is in flight; this shares read/write/delete so a
    /// refresh never fails just because one line was being written at that moment.
    /// </summary>
    private static IEnumerable<string> ReadLinesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (reader.ReadLine() is { } line)
            yield return line;
    }

    public Task<string> ReadAllLogsAsync()
    {
        var logDir = Path.Combine(FileSystem.AppDataDirectory, "logs");
        if (!Directory.Exists(logDir))
            return Task.FromResult("No logs recorded yet.");

        var sb = new StringBuilder();
        var files = GetSortedLogFiles(logDir);

        foreach (var file in files)
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.AppendLine($"--- {Path.GetFileName(file)} ({new FileInfo(file).LastWriteTime:yyyy-MM-dd HH:mm}) ---");
            sb.Append(File.ReadAllText(file));
        }

        return Task.FromResult(sb.ToString());
    }

    public async Task CopyLogsToClipboardAsync()
    {
        var content = await ReadAllLogsAsync();
        await Clipboard.Default.SetTextAsync(content);
    }

    public async Task OpenLogFileAsync()
    {
        var path = GetLogFilePath();
        if (File.Exists(path))
        {
            await Launcher.Default.OpenAsync(new OpenFileRequest("Application Logs", new ReadOnlyFile(path)));
        }
    }

    public string GetLogSummary()
    {
        var logDir = Path.Combine(FileSystem.AppDataDirectory, "logs");
        if (!Directory.Exists(logDir)) return "No logs";

        var files = Directory.GetFiles(logDir, "app*.log");
        long totalBytes = 0;
        int totalLines = 0;
        foreach (var f in files)
        {
            totalBytes += new FileInfo(f).Length;
            try { totalLines += File.ReadAllLines(f).Length; } catch { }
        }

        var sizeText = totalBytes < 1024 * 1024
            ? $"{totalBytes / 1024} KB"
            : $"{totalBytes / (1024 * 1024.0):F1} MB";

        return $"{files.Length} file(s) · {sizeText} · {totalLines:N0} lines · {RetentionText()} retention";
    }

    private static string[] GetSortedLogFiles(string logDir)
    {
        var files = Directory.GetFiles(logDir, "app*.log");

        // Oldest first: app.3.log, app.2.log, app.1.log, app.log. The rotation moves app.log to
        // app.1.log, so ascending suffix order put the newest lines first and made the tail the
        // oldest content on disk.
        LogFileOrder.SortOldestFirst(files);
        return files;
    }

    private static string RetentionText()
    {
        var logDir = Path.Combine(FileSystem.AppDataDirectory, "logs");
        if (!Directory.Exists(logDir)) return "7d";

        var oldest = DateTime.MaxValue;
        foreach (var f in Directory.GetFiles(logDir, "app*.log"))
        {
            var t = new FileInfo(f).LastWriteTime;
            if (t < oldest) oldest = t;
        }

        if (oldest == DateTime.MaxValue) return "7d";
        var age = (DateTime.Now - oldest).Days;
        return age == 0 ? "today" : $"{age}d";
    }
}
