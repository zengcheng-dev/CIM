using Android.Content;
using Android.Net;
using Android.Net.Wifi;
using CIM.Infrastructure;
using System.Net;
using System.Runtime.Versioning;
using Network = Android.Net.Network;

namespace CIM.Droid;

/// <summary>Owns the LAN network callback and Wi-Fi multicast reception for a running client.</summary>
[SupportedOSPlatform("android26.0")]
public sealed class MobileNetwork : IDisposable
{
    private readonly ConnectivityManager _manager;
    private readonly Listener _listener;
    private readonly WifiManager.MulticastLock? _multicast;
    private bool _disposed;

    public MobileNetwork(Context context)
    {
        var app = context.ApplicationContext ?? context;
        _manager = app.GetSystemService(Context.ConnectivityService) as ConnectivityManager
            ?? throw new InvalidOperationException("无法访问系统网络服务。");
        _listener = new Listener();
        try
        {
            // Do not require internet access. An isolated LAN can still carry CIM traffic.
            using var builder = new NetworkRequest.Builder();
            builder.AddTransportType(TransportType.Wifi);
            builder.AddTransportType(TransportType.Ethernet);
            builder.AddCapability(NetCapability.NotVpn);
            using var request = builder.Build();
            _manager.RegisterNetworkCallback(request!, _listener);
            _listener.Activate();
        }
        catch
        {
            _listener.Stop();
            _listener.Dispose();
            throw;
        }

        try
        {
            var wifi = app.GetSystemService(Context.WifiService) as WifiManager;
            _multicast = wifi?.CreateMulticastLock("CIM:Discovery");
            _multicast?.SetReferenceCounted(false);
            _multicast?.Acquire();
        }
        catch (Java.Lang.RuntimeException) { } // Directed broadcasts can still reach other clients.
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _listener.Stop();
        try { _manager.UnregisterNetworkCallback(_listener); }
        catch (Java.Lang.RuntimeException) { }
        _listener.Dispose();
        if (_multicast == null) return;
        try { if (_multicast.IsHeld) _multicast.Release(); }
        catch (Java.Lang.RuntimeException) { }
        _multicast.Dispose();
    }

    private sealed class Listener : ConnectivityManager.NetworkCallback
    {
        // An Activity may be recreated before the old client's asynchronous shutdown finishes.
        private static readonly Lock Gate = new();
        private static Listener? _active;
        private readonly Dictionary<long, (IPAddress Address, int PrefixLength)[]> _networks = [];
        private bool _stopped;

        internal void Activate()
        {
            lock (Gate)
            {
                _active = this;
                Publish();
            }
        }

        private void Publish()
        {
            if (_active == this) Discovery.ConfigureAndroidLinks(_networks.Values.SelectMany(v => v));
        }

        public override void OnLinkPropertiesChanged(Network network, LinkProperties linkProperties)
        {
            List<(IPAddress, int)> links = [];
            foreach (var link in linkProperties.LinkAddresses ?? [])
                if (link.Address?.GetAddress() is { Length: 4 } bytes)
                    links.Add((new IPAddress(bytes), link.PrefixLength));
            lock (Gate)
            {
                if (_stopped) return;
                _networks[network.NetworkHandle] = links.ToArray();
                Publish();
            }
        }

        public override void OnLost(Network network)
        {
            lock (Gate)
            {
                if (_stopped || !_networks.Remove(network.NetworkHandle)) return;
                Publish();
            }
        }

        internal void Stop()
        {
            lock (Gate)
            {
                _stopped = true;
                _networks.Clear();
                if (_active != this) return;
                _active = null;
                Discovery.ConfigureAndroidLinks([]);
            }
        }
    }
}
