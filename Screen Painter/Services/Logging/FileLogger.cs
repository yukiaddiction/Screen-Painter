using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Storage;

namespace Screen_Painter.Services.Logging;

/// <summary>
/// Writes formatted log lines to <c>logs/app.log</c> through one ordered background writer.
///
/// <para>
/// <see cref="Log"/> only formats the line and enqueues it on a channel; a single long-lived loop
/// drains that channel into one buffered <see cref="StreamWriter"/>. The previous implementation
/// opened, appended and closed the file for every line, which paid a file open per entry, and left
/// the order of concurrent lines to whichever caller happened to take a lock first.
/// </para>
///
/// <para>
/// A failed append is retried and then reported to <see cref="Debug"/>; it is never swallowed by an
/// empty catch. Rotation (1 MB, three backups, seven-day purge) still runs on this writer thread, so
/// the file is never moved while another thread is in the middle of a write.
/// </para>
/// </summary>
public class FileLogger : ILogger
{
    private const string LogDirectoryName = "logs";
    private const string LogFileName = "app.log";
    private const long MaxFileSizeBytes = 1 * 1024 * 1024;
    private const int MaxBackupFiles = 3;
    private const int RetentionDays = 7;
    private const int AppendAttempts = 3;

    /// <summary>UTF-8 without a BOM, matching what <c>File.AppendAllText</c> produced before.</summary>
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly TimeSpan AppendRetryDelay = TimeSpan.FromMilliseconds(50);

    // One queue, one reader: lines reach the file in exactly the order Log() accepted them. It is
    // unbounded so a caller never blocks behind disk I/O — the UI thread logs too.
    private static readonly Channel<LogEntry> PendingLines = Channel.CreateUnbounded<LogEntry>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

    private readonly string _categoryName;

    static FileLogger()
    {
        // A static constructor (rather than a field initialiser) guarantees every static field the
        // writer touches is initialised before the first line can be drained.
        _ = Task.Run(DrainAsync);
    }

    public FileLogger(string categoryName)
    {
        _categoryName = categoryName;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;

        // Redacted here rather than at each call site: this is the one place every line passes
        // through, so a URL that carries credentials or a signed query cannot reach the file.
        var message = LogRedactor.Text(formatter(state, exception));
        var entry = FormatLogEntry(logLevel, message, exception);

        // Handing the line to the writer is the only I/O the calling thread does; the write itself
        // happens on the single background loop, which keeps the submitted order.
        if (!PendingLines.Writer.TryWrite(LogEntry.ForLine(entry)))
        {
            ReportFailure("Enqueue", new InvalidOperationException("The log writer has stopped; this line was not written."));
        }
    }

    /// <summary>
    /// Completes once every line submitted before this call has reached the file.
    ///
    /// <para>
    /// The writer batches appends, so call this when the process may stop soon (a window stopping,
    /// app teardown) instead of losing buffered lines with it. Resolves immediately when the writer
    /// has already stopped, so a shutdown can never hang on a flush that will not happen.
    /// </para>
    /// </summary>
    public static async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        if (!PendingLines.Writer.TryWrite(LogEntry.ForFlush(completion)))
            return;

        await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private string FormatLogEntry(LogLevel logLevel, string message, Exception? exception)
    {
        var sb = new StringBuilder();
        sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.Append(" [");
        sb.Append(logLevel.ToString().ToUpperInvariant().PadRight(5));
        sb.Append("] [");
        sb.Append(_categoryName);
        sb.Append("] ");
        sb.Append(message);

        if (exception != null)
        {
            sb.Append(" | Exception: ");
            sb.Append(exception.Message);
            if (exception.InnerException != null)
            {
                sb.Append(" -> ");
                sb.Append(exception.InnerException.Message);
            }
        }

        return sb.ToString();
    }

    private static async Task DrainAsync()
    {
        var state = new WriterState();

        try
        {
            while (await PendingLines.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (PendingLines.Reader.TryRead(out var item))
                {
                    if (item.Flush is { } completion)
                    {
                        FlushWriter(state, "Flush");
                        completion.TrySetResult();
                        continue;
                    }

                    await AppendLineAsync(state, item.Line!).ConfigureAwait(false);
                }

                // One flush per drained batch: a burst of lines costs one write syscall, while a
                // lone line still reaches the file immediately because its batch ends at once.
                FlushWriter(state, "Flush");
            }
        }
        catch (Exception ex)
        {
            ReportFailure("Writer loop", ex);
        }
        finally
        {
            // Never leave a flush caller waiting on a queue nothing reads any more, and release the
            // file handle so the log viewer (or the next process) sees a complete file.
            CloseWriter(state);
            PendingLines.Writer.TryComplete();

            while (PendingLines.Reader.TryRead(out var leftover))
            {
                if (leftover.Flush is { } completion)
                {
                    completion.TrySetResult();
                }
                else
                {
                    ReportFailure("Shutdown", new IOException("The writer stopped before queued lines could be written."));
                }
            }
        }
    }

    private static async Task AppendLineAsync(WriterState state, string line)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                EnsureWriter(state);
                state.Writer!.WriteLine(line);
                state.WrittenBytes += Utf8NoBom.GetByteCount(line) + Environment.NewLine.Length;
                return;
            }
            catch (Exception ex) when (attempt < AppendAttempts)
            {
                // Retain the line and retry: a transient failure (directory not ready, file briefly
                // locked by the viewer) must not cost the entry.
                ReportFailure($"Append (attempt {attempt})", ex);
                CloseWriter(state);
                await Task.Delay(AppendRetryDelay).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Even when the line is finally given up on, the failure is observable — an empty
                // catch here is exactly the silent loss this writer exists to prevent.
                ReportFailure("Append", ex);
                CloseWriter(state);
                return;
            }
        }
    }

    private static void EnsureWriter(WriterState state)
    {
        var logDirectory = GetLogDirectory();
        var logPath = Path.Combine(logDirectory, LogFileName);

        if (state.Writer is null)
        {
            OpenWriter(state, logDirectory, logPath);
            return;
        }

        if (state.WrittenBytes < MaxFileSizeBytes)
            return;

        Rotate(state, logDirectory, logPath);
    }

    private static void OpenWriter(WriterState state, string logDirectory, string logPath)
    {
        Directory.CreateDirectory(logDirectory);

        var stream = new FileStream(
            logPath,
            FileMode.Append,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);

        // Buffered UTF-8 writer kept open between lines. The sharing matches LogService's reader so
        // the log viewer can refresh while the app is still writing.
        state.Writer = new StreamWriter(stream, Utf8NoBom) { AutoFlush = false };
        state.WrittenBytes = stream.Length;
    }

    private static void Rotate(WriterState state, string logDirectory, string logPath)
    {
        // The file has to be closed before it can be moved; doing this on the writer thread keeps
        // every other caller out of the file while it is replaced.
        CloseWriter(state);

        try
        {
            for (int i = MaxBackupFiles - 1; i >= 1; i--)
            {
                var oldFile = Path.Combine(logDirectory, $"app.{i}.log");
                var newFile = Path.Combine(logDirectory, $"app.{i + 1}.log");
                if (File.Exists(oldFile))
                {
                    if (File.Exists(newFile)) File.Delete(newFile);
                    File.Move(oldFile, newFile);
                }
            }

            var backupPath = Path.Combine(logDirectory, "app.1.log");
            if (File.Exists(backupPath)) File.Delete(backupPath);
            File.Move(logPath, backupPath);
        }
        catch (Exception ex)
        {
            // Rotation is housekeeping, not correctness: keep appending to the existing file so the
            // line in hand is not lost, and report why the rollover did not happen.
            ReportFailure("Rotate", ex);
        }

        // Reopens app.log — fresh after a successful roll, the same file after a failed one.
        OpenWriter(state, logDirectory, logPath);
    }

    private static void FlushWriter(WriterState state, string operation)
    {
        if (state.Writer is null)
            return;

        try
        {
            state.Writer.Flush();
        }
        catch (Exception ex)
        {
            // Buffered lines may not have reached the disk; report it rather than let a failed flush
            // look like success, and drop the broken stream so the next line reopens the file.
            ReportFailure(operation, ex);
            CloseWriter(state);
        }
    }

    private static void CloseWriter(WriterState state)
    {
        var writer = state.Writer;
        if (writer is null)
            return;

        state.Writer = null;
        state.WrittenBytes = 0;

        try
        {
            writer.Dispose();
        }
        catch (Exception ex)
        {
            ReportFailure("Close", ex);
        }
    }

    private static string GetLogDirectory() => Path.Combine(FileSystem.AppDataDirectory, LogDirectoryName);

    private static void ReportFailure(string operation, Exception exception)
    {
        // There is no second log to write to from here, so the debug channel that AddDebug() already
        // wires up is the observable surface: a failing log path is visible instead of swallowed.
        Debug.WriteLine($"[FileLogger] {operation} failed: {exception.GetType().Name}: {exception.Message}");
    }

    public static void PurgeOldLogs()
    {
        try
        {
            var logDir = GetLogDirectory();
            if (!Directory.Exists(logDir)) return;

            var cutoff = DateTime.Now.AddDays(-RetentionDays);
            foreach (var file in Directory.GetFiles(logDir, "app*.log"))
            {
                var fi = new FileInfo(file);
                if (fi.LastWriteTime < cutoff)
                {
                    fi.Delete();
                }
            }
        }
        catch (Exception ex)
        {
            // Purging is housekeeping; a missing or locked file must not break startup, but the
            // failure should still be visible.
            ReportFailure("Purge", ex);
        }
    }

    /// <summary>One item in the writer queue: either a formatted line or a request to flush.</summary>
    private readonly struct LogEntry
    {
        private LogEntry(string? line, TaskCompletionSource? flush)
        {
            Line = line;
            Flush = flush;
        }

        public string? Line { get; }

        public TaskCompletionSource? Flush { get; }

        public static LogEntry ForLine(string line) => new LogEntry(line, null);

        public static LogEntry ForFlush(TaskCompletionSource completion) => new LogEntry(null, completion);
    }

    /// <summary>Mutable state owned exclusively by the writer loop.</summary>
    private sealed class WriterState
    {
        public StreamWriter? Writer { get; set; }

        public long WrittenBytes { get; set; }
    }
}
