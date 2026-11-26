using System;

namespace Screen_Painter;

/// <summary>
/// Composition-root bridge for the components Android constructs itself — broadcast receivers and
/// the foreground service. Those entry points have no constructor the app owns, so they are the one
/// place allowed to look services up statically. Pages, view models and services take their
/// dependencies through constructors instead.
/// </summary>
public static class ServiceAccessor
{
    private static IServiceProvider? _serviceProvider;

    /// <summary>
    /// Handed the container once by <c>MauiProgram</c>. A second call is a composition error: it
    /// would silently swap the provider the OS-owned components already resolve from.
    /// </summary>
    public static void Initialize(IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        if (_serviceProvider != null)
            throw new InvalidOperationException("ServiceAccessor has already been initialised for this process.");

        _serviceProvider = serviceProvider;
    }

    public static T? GetService<T>() where T : class
        => _serviceProvider?.GetService(typeof(T)) as T;
}
