#if ANDROID
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Screen_Painter.Services;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// The one logger factory access for platform code that is not constructed through DI (receivers
/// and the foreground service itself). Every copy of this lookup used the same category, so the
/// log file keeps the single "ScreenPainter.Platform" writer it always had.
/// </summary>
internal static class AndroidLog
{
    private const string Category = "ScreenPainter.Platform";

    /// <summary>
    /// Resolves the application logger, falling back to a no-op logger before the composition root
    /// has run. Resolved per call on purpose: a receiver can be created during process start before
    /// <see cref="ServiceAccessor"/> is initialised, and caching the miss would silence the log for
    /// the rest of the process.
    /// </summary>
    public static ILogger For<T>() => For();

    public static ILogger For()
    {
        var factory = ServiceAccessor.GetService<ILoggerFactory>();
        return factory != null ? factory.CreateLogger(Category) : NullLogger.Instance;
    }
}
#endif
