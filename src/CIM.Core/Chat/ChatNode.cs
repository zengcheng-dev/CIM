using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;

namespace CIM.Core;

public sealed partial class ChatNode : IAsyncDisposable
{
    public const string Lobby = "lobby";
    private readonly IPeerTransport _transport;
    private readonly Func<string, string, int, IPeerDiscovery> _createDiscovery;
    private readonly Lock _contactLock = new();
    private readonly Dictionary<string, Contact> _contacts;
    private readonly ConcurrentDictionary<string, Peer> _online = new();
    private IPeerDiscovery? _discovery;
    private volatile string _name;
    private volatile bool _closing;

    private IChatStore Store { get; }
    public IChatHistory History => Store;
    public string Id => _transport.Id;
    public string Name => _name;
    public int Port => _transport.Port;
    public IReadOnlyDictionary<string, Peer> Online => _online;
    public event Action<string?>? Changed;
    public event Action<ChatMessage>? MessageReceived;
    public event Action<string>? Warning;

    public ChatNode(IChatStore store, IPeerTransport transport, Func<string, string, int, IPeerDiscovery> createDiscovery)
    {
        Store = store;
        _groups = store.Groups().Where(group => group.Members.Any(m => m.Id == transport.Id))
            .ToDictionary(group => group.Id);
        _createDiscovery = createDiscovery;
        _transport = transport;
        _transport.Warning += Notify;
        _transport.Handler = ReceiveAsync;
        _contacts = Store.Contacts().ToDictionary(x => x.Id);
        _preferences = new RoomPreferences(store.LoadPinnedRooms());
        _name = Store.Name ?? "";
    }

    public void Start(string name)
    {
        if (_discovery != null) throw new InvalidOperationException("已经进入局域网。");
        Rename(name);
        _transport.Start();
        _discovery = _createDiscovery(Id, Name, Port);
        if (_discovery is IAvatarDiscovery avatars)
        {
            avatars.AvatarAdvertised += OnAvatarAdvertised;
            lock (_avatarLock) avatars.SetAvatarDigest(CachedAvatar(Id).Digest);
        }
        _discovery.Warning += Notify;
        _discovery.Seen += peer =>
        {
            bool connected, announceGroups;
            lock (_receiveLock)
            {
                connected = !_online.TryGetValue(peer.Id, out var old) ||
                    old.Port != peer.Port || !old.Address.Equals(peer.Address);
                if (peer.Device == DeviceKind.Unknown && old is { Device: not DeviceKind.Unknown })
                    peer = peer with { Device = old.Device };
                // A device label is not a reconnect and must not replay every group roster.
                announceGroups = connected || old!.Name != peer.Name;
                _online[peer.Id] = peer;
                if (connected)
                    foreach (var job in _receives.Values)
                        if (job.Message.SenderId == peer.Id) job.Reconnected = true;
            }
            if (connected) ResumeReceives(peer.Id);
            Changed?.Invoke(null);
            if (announceGroups) _ = AnnounceOwnedGroupsAsync(peer);
        };
        _discovery.Left += id =>
        {
            lock (_avatarLock) _avatarBackoff.Remove(id);
            if (_online.TryRemove(id, out _))
            {
                CancelAssistance(id);
                Changed?.Invoke(null);
            }
        };
        _discovery.Start();
    }

    public static bool IsValidNickname(string? name) => Wire.ValidName(name?.Trim());

    public void Rename(string name)
    {
        name = name.Trim();
        if (!Wire.ValidName(name)) throw new ArgumentException("请填写 1 到 24 个字符的昵称。");
        Store.Name = _name = name;
        _discovery?.Rename(name);
        Changed?.Invoke(null);
    }

    public void Refresh() => _discovery?.Refresh();
    public void MarkRead(string room) => Store.MarkRead(room);
    private void Notify(string message) => Warning?.Invoke(message);

    public Contact GetContact(string id)
    {
        lock (_contactLock)
        {
            if (_contacts.TryGetValue(id, out var contact)) return contact;
            var name = _online.TryGetValue(id, out var peer) ? peer.Name : id[..Math.Min(id.Length, 8)];
            return new Contact(id, name, Relationship.None);
        }
    }

    private void SaveContact(Contact contact)
    {
        lock (_contactLock)
        {
            if (_contacts.GetValueOrDefault(contact.Id) == contact) return;
            Store.SaveContact(contact);
            _contacts[contact.Id] = contact;
        }
    }

    private Peer RequirePeer(string id) => _online.TryGetValue(id, out var peer)
        ? peer : throw new InvalidOperationException("对方已离线，等对方上线后再试。");

    // An optional device hint can arrive while a transfer is in flight.
    private bool IsCurrentEndpoint(Peer peer) => _online.TryGetValue(peer.Id, out var current) &&
        current.Port == peer.Port && current.Address.Equals(peer.Address);

    private Packet NewPacket(string kind, string? id = null) =>
        new(kind, id ?? Guid.NewGuid().ToString("N"), Name, Port);

    private async Task<Packet> ExchangeAsync(Peer peer, Packet packet, CancellationToken cancellationToken)
    {
        Packet? response = null;
        await _transport.ConnectAsync(peer, async (stream, token) =>
        {
            await Wire.WriteAsync(stream, packet, token);
            response = await Wire.ReadAsync(stream, token);
            if (response.Id == packet.Id && response.Kind == "invalid" && packet.Kind == "accept")
            {
                SaveContact(new Contact(peer.Id, response.Name, Relationship.None));
                throw new InvalidOperationException("对方的好友申请已失效，请重新加好友。");
            }
            if (response.Id != packet.Id || response.Kind is not ("ok" or "friend"))
                throw new InvalidDataException("对方未确认接收。");
        }, cancellationToken);
        return response!;
    }

    private async Task ReceiveAsync(string sender, IPAddress address, Stream stream, CancellationToken token)
    {
        if (sender == Id) return;
        var request = await Wire.ReadAsync(stream, token);
        _discovery?.ObserveAuthenticated(new Peer(sender, request.Name, address, request.Port));
        if (request.Kind == "avatar-get")
        {
            await ServeAvatarAsync(request, stream, token).ConfigureAwait(false);
            return;
        }
        if (request.Kind.StartsWith("share-", StringComparison.Ordinal))
        {
            await ReceiveShareAsync(sender, request, stream, token).ConfigureAwait(false);
            return;
        }
        if (request.Kind.StartsWith("meet-", StringComparison.Ordinal))
        {
            await ReceiveMeetingAsync(sender, address, request, stream, token);
            return;
        }
        if (request.Kind == "get")
        {
            await ServeAsync(sender, request, stream, token);
            return;
        }
        string? room = null;
        string reply = "ok";
        bool changed = true;
        if (request.Kind == "group-create")
        {
            if (!AcceptGroup(sender, request.Group)) return;
            room = request.Group!.Id;
        }
        else if (request.Kind is "text" or "offer" or "group-text" or "group-offer")
        {
            var file = request.Kind is "offer" or "group-offer";
            if (file ? !Wire.ValidFileName(request.FileName) || request.Size is < 0 or > Wire.MaxFile
                : string.IsNullOrWhiteSpace(request.Text)) return;
            if (request.Kind is "group-text" or "group-offer")
            {
                if (request.Lobby || request.GroupId == null || !IsMember(request.GroupId, sender)) return;
                room = request.GroupId;
            }
            else
            {
                if (request.GroupId != null || request.Group != null) return;
                room = request.Lobby ? Lobby : sender;
            }
            lock (_contactLock)
                SaveContact(GetContact(sender) with { Name = request.Name });
            var message = new ChatMessage(request.Id, room, sender, request.Name, DateTimeOffset.Now,
                file ? "" : request.Text, file ? request.FileName : null, file ? request.Size : 0);
            changed = file && _autoReceive ? AppendInvitation(message) : Store.Append(message, true);
            if (changed) MessageReceived?.Invoke(message);
        }
        else if (request.Kind is "request" or "accept" or "remove")
        {
            reply = ReceiveFriendship(sender, request);
            if (request.Kind == "remove") CancelAssistance(sender);
        }
        else return;

        if (changed) Changed?.Invoke(room);
        await Wire.WriteAsync(stream, NewPacket(reply, request.Id), token);
    }

    public Task<int> SendTextAsync(string room, string text, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 8000)
            throw new ArgumentException("消息长度应为 1 到 8000 个字符。");
        return SendAsync(room, NewPacket("text") with { Text = text }, null, token);
    }

    private async Task<int> SendAsync(string room, Packet packet, FileInfo? file, CancellationToken token)
    {
        var group = IsGroup(room);
        Peer[] targets = room == Lobby ? _online.Values.ToArray() : group ? GroupTargets(room) : [RequirePeer(room)];
        if (targets.Length == 0) throw new InvalidOperationException("大厅里暂时只有你，等其他人加入后再发送。");
        // Distinct packet kinds keep older clients from mistaking group traffic for private messages.
        packet = group ? packet with { Kind = "group-" + packet.Kind, GroupId = room }
            : packet with { Lobby = room == Lobby };
        if (room != Lobby && !group)
        {
            lock (_contactLock) SaveContact(GetContact(room) with { Name = targets[0].Name });
        }
        var message = new ChatMessage(packet.Id, room, Id, packet.Name, DateTimeOffset.Now,
            packet.Text, packet.FileName, packet.Size, Delivery: new Delivery(DeliveryState.Sending));
        if (file == null) Store.Append(message, false);
        else await ArchiveOfferAsync(message, file, targets, token).ConfigureAwait(false);
        Changed?.Invoke(room);
        int delivered = 0;
        try
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token };
            await Parallel.ForEachAsync(targets, options, async (peer, ct) =>
            {
                try
                {
                    await ExchangeAsync(peer, packet, ct);
                    Interlocked.Increment(ref delivered);
                }
                catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException
                    or OperationCanceledException or InvalidDataException or JsonException or InvalidOperationException)
                {
                    // One unreachable device should not prevent delivery to the rest of the lobby.
                }
            }).ConfigureAwait(false);
            return delivered;
        }
        finally
        {
            if (!_closing)
            {
                var state = delivered == 0 ? DeliveryState.Failed : DeliveryState.Delivered;
                Store.Update(Id, packet.Id, new Delivery(state, delivered, targets.Length));
                Changed?.Invoke(room);
            }
        }
    }

    public void ClearHistory(string room)
    {
        lock (_receiveLock)
        {
            foreach (var job in _receives.Values.Where(job => job.Message.Room == room).ToArray())
                job.Stop.Cancel();
            Store.ClearHistory(room);
            foreach (var (key, item) in _waiting.ToArray())
                if (item.Message.Room == room) _waiting.Remove(key);
        }
        Changed?.Invoke(room);
    }

    public async ValueTask DisposeAsync()
    {
        if (_closing) return;
        _closing = true;
        await StopAvatarsAsync().ConfigureAwait(false);
        StopSharingFolder();
        StopMeetings();
        await StopReceivesAsync().ConfigureAwait(false);
        if (_discovery != null) await _discovery.DisposeAsync().ConfigureAwait(false);
        await _transport.DisposeAsync().ConfigureAwait(false);
        Store.Dispose();
    }
}
