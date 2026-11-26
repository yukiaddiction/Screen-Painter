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
/// Logs to <c>logs/app.log</c>: callers only enqueue on a channel, and one background loop writes
/// through a single buffered writer, preserving order without a file open per line. Rotation runs on
/// that same loop so the file is never moved mid-write; failures go to Debug, never swallowed.
/// </summary>
public class FileLogger : ILogger
{
    private const string LogDirectoryName = "logs";
    private const string LogFileName = "app.log";
    private const long MaxFileSizeBytes = 1 * 1024 * 1024;
    private const int MaxBackupFiles = 3;
    private const int RetentionDays = 7;
    private const int AppendAttempts = 3;

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly TimeSpan AppendRetryDelay = TimeSpan.FromMilliseconds(50);

    private static readonly Channel<LogEntry> PendingLines = Channel.CreateUnbounded<LogEntry>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

    private readonly string _categoryName;

    /// <summary>A static constructor (not a field initializer) so every static field is set before the writer starts draining.</summary>
    static FileLogger()
    {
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

        // Redact here, the one place every line passes, so no call site can leak credentials in a URL.
        var message = LogRedactor.Text(formatter(state, exception));
        var entry = FormatLogEntry(logLevel, message, exception);

        if (!PendingLines.Writer.TryWrite(LogEntry.ForLine(entry)))
        {
            ReportFailure("Enqueue", new InvalidOperationException("The log writer has stopped; this line was not written."));
        }
    }

    /// <summary>
    /// Completes once every earlier line is on disk; call before the process may stop. Returns
    /// immediately if the writer has stopped, so shutdown can't hang on it.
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

                // One flush per drained batch: a burst costs one write, a lone line still lands at once.
                FlushWriter(state, "Flush");
            }
        }
        catch (Exception ex)
        {
            ReportFailure("Writer loop", ex);
        }
        finally
        {
            // Release any flush waiters on a queue nobody reads any more, and free the file handle.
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
                // Transient failures (directory not ready, file briefly locked) must not cost the line.
                ReportFailure($"Append (attempt {attempt})", ex);
                CloseWriter(state);
                await Task.Delay(AppendRetryDelay).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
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

        // Sharing matches LogService's reader so the log viewer can refresh while the app writes.
        state.Writer = new StreamWriter(stream, Utf8NoBom) { AutoFlush = false };
        state.WrittenBytes = stream.Length;
    }

    private static void Rotate(WriterState state, string logDirectory, string logPath)
    {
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
            // Rotation is housekeeping: on failure keep appending to the existing file.
            ReportFailure("Rotate", ex);
        }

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
            // Drop the broken stream so the next line reopens the file.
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

    /// <summary>The logger can't log its own failures, so they go to the Debug output instead.</summary>
    private static void ReportFailure(string operation, Exception exception)
    {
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
            // A missing or locked file must not break startup.
            ReportFailure("Purge", ex);
        }
    }

    /// <summary>A queued line, or a flush request that completes when the writer reaches it.</summary>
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

    /// <summary>Owned exclusively by the writer loop.</summary>
    private sealed class WriterState
    {
        public StreamWriter? Writer { get; set; }

        public long WrittenBytes { get; set; }
    }
}
