#if ANDROID
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Screen_Painter.Services;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// Logger access for platform code built outside DI (receivers, the foreground service). All of it
/// shares one "ScreenPainter.Platform" category on purpose.
/// </summary>
internal static class AndroidLog
{
    private const string Category = "ScreenPainter.Platform";

    /// <summary>
    /// Resolved per call, not cached: a receiver can run before <see cref="ServiceAccessor"/> is
    /// initialised, and caching that miss would silence logging for the rest of the process.
    /// </summary>
    public static ILogger For<T>() => For();

    public static ILogger For()
    {
        var factory = ServiceAccessor.GetService<ILoggerFactory>();
        return factory != null ? factory.CreateLogger(Category) : NullLogger.Instance;
    }
}
#endif
