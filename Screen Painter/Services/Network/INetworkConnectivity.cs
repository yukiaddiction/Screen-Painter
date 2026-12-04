using System;

namespace Screen_Painter.Services.Network;

/// <summary>
/// Platform-agnostic network readiness check so cloud cache refills skip work while disconnected
/// and immediately drop failure backoff when connectivity comes back.
/// </summary>
public interface INetworkConnectivity
{
    /// <summary>
    /// True whenever the device has any active network (including LAN-only Wi-Fi for local WebDAV NAS).
    /// False only when the OS explicitly reports no connectivity.
    /// </summary>
    bool HasNetworkConnection { get; }

    event EventHandler? ConnectivityRestored;
}
