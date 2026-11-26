using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Screen_Painter.Services.Logging;

public class FileLoggerProvider : ILoggerProvider
{
    private static readonly TimeSpan ShutdownFlushTimeout = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new();

    public ILogger CreateLogger(string categoryName)
    {
        return _loggers.GetOrAdd(categoryName, name => new FileLogger(name));
    }

    public void Dispose()
    {
        _loggers.Clear();

        // FileLogger batches appends, so host shutdown is the last chance to get queued lines onto
        // the disk. Bounded so a wedged filesystem can never hang process teardown.
        try
        {
            if (!FileLogger.FlushAsync().Wait(ShutdownFlushTimeout))
                Debug.WriteLine("[FileLogger] Timed out flushing queued lines during provider shutdown.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FileLogger] Flush during provider shutdown failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
