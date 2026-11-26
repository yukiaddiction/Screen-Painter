using System;

namespace Screen_Painter;

/// <summary>
/// Service lookup for components Android constructs itself (broadcast receivers, the foreground
/// service), which cannot take constructor injection. Everything else should use constructors.
/// </summary>
public static class ServiceAccessor
{
    private static IServiceProvider? _serviceProvider;

    /// <summary>A second call throws: it would silently swap the provider OS-owned components already use.</summary>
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
