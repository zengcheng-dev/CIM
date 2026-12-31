using CIM.Core;
using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace CIM.Infrastructure;

/// <summary>LAN presence only. The transport authenticates the advertised ID before use.</summary>
public sealed class Discovery(string id, string name, int tcpPort, int discoveryPort = 45873,
    DeviceKind device = DeviceKind.Unknown) : IPeerDiscovery, IAvatarDiscovery
{
    private static readonly IPAddress Group = IPAddress.Parse("239.255.67.73");
    private static volatile Link[] _links = OperatingSystem.IsAndroid() ? AndroidLinks([]) : ReadLinks();
    private static event Action? AndroidLinksChanged;
    private readonly HashSet<IPAddress> _joined = [];
    private readonly Dictionary<string, (Peer Peer, long SeenAt)> _peers = new(StringComparer.Ordinal);
    private readonly Lock _peerLock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _refresh = new(0, 1);
    private volatile string _name = name;
    private volatile string? _avatarDigest;
    private Task? _worker;
    private long _lastReply;

    public event Action<Peer>? Seen;
    public event Action<string>? Left;
    public event Action<string>? Warning;
    public event Action<Peer, string>? AvatarAdvertised;

    public void SetAvatarDigest(string digest)
    {
        _avatarDigest = digest;
        if (_worker != null) Refresh();
    }

    // Android supplies the active Wi-Fi/Ethernet prefixes through ConnectivityManager.
    // Never fall back to a guessed subnet, a cellular interface or a VPN route.
    public static void ConfigureAndroidLinks(IEnumerable<(IPAddress Address, int PrefixLength)> addresses)
    {
        if (!OperatingSystem.IsAndroid()) return;
        var next = AndroidLinks(addresses);
        if (_links.AsSpan().SequenceEqual(next)) return;
        _links = next;
        AndroidLinksChanged?.Invoke();
    }

    internal static Link[] AndroidLinks(IEnumerable<(IPAddress Address, int PrefixLength)> addresses)
    {
        List<Link> links = [new(IPAddress.Loopback, 0xff000000)];
        foreach (var (address, prefix) in addresses)
        {
            if (prefix is < 1 or > 32 || address.AddressFamily != AddressFamily.InterNetwork ||
                IPAddress.IsLoopback(address) || Number(address) is < 0x01000000 or >= 0xe0000000) continue;
            var link = new Link(address, uint.MaxValue << (32 - prefix));
            if (link.Contains(Number(address)) && !links.Contains(link)) links.Add(link);
        }
        return links.ToArray();
    }

    public void Start()
    {
        if (_worker != null || _stop.IsCancellationRequested) return;
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.ExclusiveAddressUse = false;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));
            socket.EnableBroadcast = true;
            socket.MulticastLoopback = true;
            socket.Ttl = 1;
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
            _worker = Task.Run(() => RunAsync(socket, _stop.Token));
        }
        catch (SocketException ex)
        {
            socket.Dispose();
            Warning?.Invoke($"无法启动局域网发现（UDP {discoveryPort}）· {ex.Message}");
        }
    }

    public void Rename(string name)
    {
        _name = name;
        Refresh();
    }

    public void Refresh()
    {
        if (_stop.IsCancellationRequested) return;
        try { _refresh.Release(); }
        catch (SemaphoreFullException) { } // Coalesce repeated manual scans.
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
    }

    private void AddressChanged(object? sender, EventArgs args) => Refresh();

    private async Task RunAsync(Socket socket, CancellationToken token)
    {
        var packet = new byte[256];
        Task<SocketReceiveFromResult>? receive = null;
        var watching = false;
        try
        {
            // Adapter enumeration is relatively expensive. React immediately to address changes,
            // retaining a periodic rescan for missed events (or the original cadence without events).
            if (OperatingSystem.IsAndroid()) AndroidLinksChanged += Refresh;
            else
            {
                try
                {
                    NetworkChange.NetworkAddressChanged += AddressChanged;
                    watching = true;
                }
                catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or SocketException) { }
            }
            UpdateLinks(socket);
            Announce(socket, "hello");
            var heartbeat = Environment.TickCount64 + 5_000;
            var rescan = Environment.TickCount64 + 60_000;
            var tick = _refresh.WaitAsync(1_000, token);
            // One reader owns multicast membership and outgoing interface selection.
            while (!token.IsCancellationRequested)
            {
                receive ??= socket.ReceiveFromAsync(packet.AsMemory(), SocketFlags.None,
                    new IPEndPoint(IPAddress.Any, 0), token).AsTask();
                await Task.WhenAny(receive, tick);
                var now = Environment.TickCount64;
                if (tick.IsCompleted)
                {
                    var refresh = await tick;
                    if (refresh || now >= heartbeat)
                    {
                        if (refresh || !watching || now >= rescan)
                        {
                            UpdateLinks(socket);
                            rescan = now + 60_000;
                        }
                        Announce(socket, refresh ? "hello" : "here");
                        heartbeat = now + 5_000;
                    }
                    lock (_peerLock)
                    {
                        List<string>? expired = null;
                        foreach (var entry in _peers)
                            if (now - entry.Value.SeenAt >= 18_000) (expired ??= []).Add(entry.Key);
                        if (expired != null)
                        {
                            foreach (var key in expired)
                            {
                                _peers.Remove(key);
                                Left?.Invoke(key);
                            }
                        }
                    }
                    tick = _refresh.WaitAsync(1_000, token);
                }
                if (!receive.IsCompleted) continue;
                try
                {
                    var result = await receive;
                    if (result.ReceivedBytes < packet.Length)
                        Observe(socket, packet.AsSpan(0, result.ReceivedBytes), ((IPEndPoint)result.RemoteEndPoint).Address, now);
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset) { }
                receive = null;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SocketException ex)
        {
            Warning?.Invoke($"局域网发现已中断 · {ex.Message}");
        }
        finally
        {
            if (OperatingSystem.IsAndroid()) AndroidLinksChanged -= Refresh;
            else if (watching) NetworkChange.NetworkAddressChanged -= AddressChanged;
            Announce(socket, "bye");
            socket.Dispose();
        }
    }

    private void Observe(Socket socket, ReadOnlySpan<byte> packet, IPAddress address, long now)
    {
        if (!packet.StartsWith("CIM/1|"u8) || !IsLocal(address)) return;
        // The receive buffer bounds each datagram to 255 bytes. Parse in place so unchanged
        // multicast/broadcast heartbeats never allocate split strings or a new Peer.
        Span<char> chars = stackalloc char[256];
        ReadOnlySpan<char> text = chars[..Encoding.UTF8.GetChars(packet, chars)];
        Span<Range> fields = stackalloc Range[5];
        if (text.Split(fields, '|') != 5) return;
        var kind = text[fields[1]];
        var sender = text[fields[2]];
        var nickname = text[fields[4]];
        if (sender.Length != 64 || sender.SequenceEqual(id) ||
            !ushort.TryParse(text[fields[3]], out var port) || port == 0)
            return;
        foreach (var c in sender) if (!char.IsAsciiHexDigitUpper(c)) return;

        // Never use a destination supplied in a datagram. Prefer loopback for another local instance.
        foreach (var link in _links)
            if (link.Address.Equals(address)) { address = IPAddress.Loopback; break; }
        if (kind is "device")
        {
            // Like avatar hints, these cannot create a peer, change its endpoint or keep it online.
            if (nickname is not [>= '1' and <= '6']) return;
            var category = (DeviceKind)(nickname[0] - '0');
            lock (_peerLock)
            {
                if (!_peers.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(sender, out var known) ||
                    known.Peer.Port != port || !known.Peer.Address.Equals(address) ||
                    known.Peer.Device == category) return;
                Remember(known.Peer with { Device = category }, known.SeenAt);
            }
            return;
        }
        if (kind is "avatar")
        {
            var digest = text[fields[4]];
            if (digest is not "-")
            {
                if (digest.Length != 64) return;
                foreach (var c in digest) if (!char.IsAsciiHexDigitUpper(c)) return;
            }
            Peer peer;
            lock (_peerLock)
            {
                if (!_peers.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(sender, out var known) ||
                    known.Peer.Port != port || !known.Peer.Address.Equals(address)) return;
                peer = known.Peer;
            }
            // A hint neither creates a peer nor extends its presence.
            AvatarAdvertised?.Invoke(peer, digest is "-" ? "-" : digest.ToString());
            return;
        }
        if (kind is not ("hello" or "here" or "bye") || nickname.Length > 24 || nickname.IsWhiteSpace()) return;
        foreach (var c in nickname) if (char.IsControl(c)) return;
        lock (_peerLock)
        {
            var known = _peers.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(sender, out var previous);
            var sameAddress = known && previous.Peer.Address.Equals(address);
            if (kind is "bye")
            {
                if (sameAddress && previous.Peer.Port == port && _peers.Remove(previous.Peer.Id))
                    Left?.Invoke(previous.Peer.Id);
                return;
            }
            // A device visible through several network adapters should not oscillate between addresses.
            if (known && !sameAddress && now - previous.SeenAt < 10_000) return;
            if (sameAddress && previous.Peer.Port == port && nickname.SequenceEqual(previous.Peer.Name))
                _peers[previous.Peer.Id] = (previous.Peer, now);
            else
                Remember(new Peer(sender.ToString(), nickname.ToString(), address, port), now);
        }
        if (kind is "hello" && now - _lastReply >= 1_000)
        {
            _lastReply = now;
            Announce(socket, "here");
        }
    }

    // Allow replies even when a verified message arrives before its UDP announcement.
    public void ObserveAuthenticated(Peer peer)
    {
        lock (_peerLock) Remember(peer, Environment.TickCount64);
    }

    private void Remember(Peer peer, long now)
    {
        var known = _peers.TryGetValue(peer.Id, out var previous);
        if (!known && _peers.Count >= 512) return;
        // Nickname announcements and authenticated chat packets predate device hints.
        if (known && peer.Device == DeviceKind.Unknown && previous.Peer.Device != DeviceKind.Unknown)
            peer = peer with { Device = previous.Peer.Device };
        _peers[peer.Id] = (peer, now);
        if (!known || previous.Peer != peer) Seen?.Invoke(peer);
    }

    private void Announce(Socket socket, string kind)
    {
        var bytes = Encoding.UTF8.GetBytes($"CIM/1|{kind}|{id}|{tcpPort}|{_name}");
        // Older peers consume the entire last field as a nickname, including pipes.
        // Keep all previous datagrams intact and send optional hints separately.
        var category = kind != "bye" && device != DeviceKind.Unknown && Enum.IsDefined(device)
            ? Encoding.ASCII.GetBytes($"CIM/1|device|{id}|{tcpPort}|{(int)device}") : null;
        var avatar = kind != "bye" && _avatarDigest is { } hash
            ? Encoding.ASCII.GetBytes($"CIM/1|avatar|{id}|{tcpPort}|{hash}") : null;
        void Send(IPAddress address)
        {
            var target = new IPEndPoint(address, discoveryPort);
            socket.SendTo(bytes, target);
            if (category != null) socket.SendTo(category, target);
            if (avatar != null) socket.SendTo(avatar, target);
        }
        foreach (var link in _links)
        {
            try
            {
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, link.Address.GetAddressBytes());
                Send(Group);
            }
            catch (SocketException) { } // A VPN or wireless adapter may not support multicast.
            if (IPAddress.IsLoopback(link.Address) || link.Mask >= 0xfffffffe) continue;
            try { Send(link.Broadcast); }
            catch (SocketException) { } // Interface went down, try the next one.
        }
    }

    private void UpdateLinks(Socket socket)
    {
        var links = OperatingSystem.IsAndroid() ? _links : (_links = ReadLinks());
        foreach (var old in _joined.Except(links.Select(l => l.Address)).ToArray())
        {
            try { socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.DropMembership, new MulticastOption(Group, old)); }
            catch (SocketException) { }
            _joined.Remove(old);
        }
        foreach (var link in links)
        {
            if (_joined.Contains(link.Address)) continue;
            try
            {
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group, link.Address));
                _joined.Add(link.Address);
            }
            catch (SocketException) { } // Broadcast is still available.
        }
    }

    public static bool IsLocal(IPAddress address) => IsLocal(address, _links);

    internal static bool IsLocal(IPAddress address, ReadOnlySpan<Link> links)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var ip = Number(address);
        if (ip is < 0x01000000 or >= 0xe0000000) return false;
        foreach (var link in links) if (link.Contains(ip)) return true;
        return false;
    }

    private static uint Number(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        address.TryWriteBytes(bytes, out _);
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    internal readonly record struct Link(IPAddress Address, uint Mask)
    {
        private uint Network { get; } = Number(Address) & Mask;
        public IPAddress Broadcast => new(IPAddress.HostToNetworkOrder(unchecked((int)(Network | ~Mask))) & 0xffffffffL);
        public bool Contains(uint ip) => (ip & Mask) == Network &&
            (Mask >= 0xfffffffe || (ip != Network && ip != (Network | ~Mask)));
    }

    private static Link[] ReadLinks()
    {
        List<Link> links = [new(IPAddress.Loopback, 0xff000000)];
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)
                    continue;
                foreach (var ip in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ip.Address.AddressFamily != AddressFamily.InterNetwork || ip.PrefixLength == 0) continue;
                    links.Add(new(ip.Address, uint.MaxValue << (32 - ip.PrefixLength)));
                }
            }
        }
        catch (NetworkInformationException) { } // A partial list still enables local discovery.
        return links.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        if (_worker != null) await _worker.ConfigureAwait(false);
        _stop.Dispose();
        _refresh.Dispose();
    }
}
