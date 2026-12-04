using System;
using Microsoft.Maui.Networking;

namespace Screen_Painter.Services.Network;

public sealed class MauiNetworkConnectivity : INetworkConnectivity, IDisposable
{
    private bool _wasDisconnected;

    public MauiNetworkConnectivity()
    {
        _wasDisconnected = !HasNetworkConnection;
        try
        {
            Connectivity.Current.ConnectivityChanged += OnConnectivityChanged;
        }
        catch
        {
            // Connectivity events may be unavailable in non-UI/test contexts.
        }
    }

    public bool HasNetworkConnection
    {
        get
        {
            try
            {
                return Connectivity.Current.NetworkAccess != NetworkAccess.None;
            }
            catch
            {
                // Fail open when connectivity state cannot be queried.
                return true;
            }
        }
    }

    public event EventHandler? ConnectivityRestored;

    private void OnConnectivityChanged(object? sender, ConnectivityChangedEventArgs e)
    {
        bool connected = e.NetworkAccess != NetworkAccess.None;
        if (connected && _wasDisconnected)
        {
            _wasDisconnected = false;
            ConnectivityRestored?.Invoke(this, EventArgs.Empty);
        }
        else if (!connected)
        {
            _wasDisconnected = true;
        }
    }

    public void Dispose()
    {
        try
        {
            Connectivity.Current.ConnectivityChanged -= OnConnectivityChanged;
        }
        catch
        {
        }
    }
}
