using System.Buffers.Binary;
using System.Security.Cryptography;

namespace CIM.Core;

/// <summary>Optional discovery extension. A UDP hint is never proof of an avatar change.</summary>
public interface IAvatarDiscovery
{
    event Action<Peer, string>? AvatarAdvertised;
    void SetAvatarDigest(string digest);
}

public sealed partial class ChatNode
{
    private const int MaxAvatarBytes = 24 * 1024;
    private sealed record AvatarData(byte[]? Bytes)
    {
        public string Digest { get; } = Bytes == null ? "-" : Convert.ToHexString(SHA256.HashData(Bytes));
    }

    private readonly Lock _avatarLock = new();
    private readonly Dictionary<string, AvatarData> _avatars = [];
    private readonly Dictionary<string, Task> _avatarWork = [];
    private readonly Dictionary<string, (long Until, int Seconds)> _avatarBackoff = [];
    private readonly CancellationTokenSource _avatarStop = new();
    private readonly SemaphoreSlim _avatarSlots = new(3);

    /// <summary>Returns a shared, read-only JPEG snapshot. The reference changes when the photo changes.</summary>
    public byte[]? Avatar(string id)
    {
        if (id.Length != 64) return null;
        lock (_avatarLock) return _closing ? null : CachedAvatar(id).Bytes;
    }

    public void SetAvatar(byte[]? jpeg)
    {
        if (jpeg != null && !IsAvatar(jpeg))
            throw new ArgumentException("头像需要是 128 × 128 的 JPEG 图片，且不超过 24 KB。", nameof(jpeg));
        var photo = new AvatarData(jpeg?.ToArray());
        lock (_avatarLock)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            if (CachedAvatar(Id).Digest == photo.Digest) return;
            Store.SaveAvatar(Id, photo.Bytes);
            _avatars[Id] = photo;
            if (_discovery is IAvatarDiscovery discovery) discovery.SetAvatarDigest(photo.Digest);
        }
        Changed?.Invoke(null);
    }

    // Called under _avatarLock. Cache missing entries too, so unchanged heartbeats
    // and repeated row bindings never have to query SQLite or rehash an image.
    private AvatarData CachedAvatar(string id)
    {
        if (_avatars.TryGetValue(id, out var cached)) return cached;
        var data = Store.LoadAvatar(id);
        if (_avatars.Count >= 1024) _avatars.Remove(_avatars.Keys.First(key => key != Id));
        return _avatars[id] = new AvatarData(data != null && IsAvatar(data) ? data : null);
    }

    // Check the JPEG frame dimensions before accepting untrusted data. No full
    // image decode or native graphics dependency is needed in the network layer.
    private static bool IsAvatar(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 16 or > MaxAvatarBytes || data[0] != 0xff || data[1] != 0xd8 ||
            data[^2] != 0xff || data[^1] != 0xd9) return false;
        for (var i = 2; i + 4 < data.Length;)
        {
            if (data[i++] != 0xff) return false;
            while (i < data.Length && data[i] == 0xff) i++;
            if (i + 3 > data.Length) return false;
            byte marker = data[i++];
            int length = BinaryPrimitives.ReadUInt16BigEndian(data[i..]);
            if (length < 2 || i + length > data.Length - 2) return false;
            if (marker is 0xc0 or 0xc1 or 0xc2)
                return length >= 11 && data[i + 2] == 8 &&
                    BinaryPrimitives.ReadUInt16BigEndian(data[(i + 3)..]) == 128 &&
                    BinaryPrimitives.ReadUInt16BigEndian(data[(i + 5)..]) == 128;
            if (marker is 0xda or 0xd9) return false;
            i += length;
        }
        return false;
    }

    private void OnAvatarAdvertised(Peer peer, string digest)
    {
        lock (_avatarLock)
        {
            if (_closing || peer.Id == Id || _avatarWork.Count >= 64 || _avatarWork.ContainsKey(peer.Id) ||
                !_online.TryGetValue(peer.Id, out var current) || current != peer ||
                (_avatars.TryGetValue(peer.Id, out var photo) && photo.Digest == digest) ||
                (_avatarBackoff.TryGetValue(peer.Id, out var delay) && delay.Until > Environment.TickCount64)) return;
            // Queue at most one job per peer. A later heartbeat retries dropped or
            // superseded hints without a persistent background timer.
            _avatarWork[peer.Id] = Task.Run(() => FetchAvatarAsync(peer, digest));
        }
    }

    private async Task FetchAvatarAsync(Peer peer, string digest)
    {
        try
        {
            await _avatarSlots.WaitAsync(_avatarStop.Token).ConfigureAwait(false);
            try
            {
                lock (_avatarLock)
                {
                    if (_closing || !_online.TryGetValue(peer.Id, out var current) || current != peer ||
                        CachedAvatar(peer.Id).Digest == digest) return;
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_avatarStop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(6));
                var query = NewPacket("avatar-get") with { Text = digest };
                await _transport.ConnectAsync(peer, async (stream, token) =>
                {
                    await Wire.WriteAsync(stream, query, token).ConfigureAwait(false);
                    var reply = await Wire.ReadAsync(stream, token).ConfigureAwait(false);
                    if (reply.Kind != "avatar" || reply.Id != query.Id || reply.Text != digest ||
                        reply.Size is < 0 or > MaxAvatarBytes || (reply.Size == 0) != (digest == "-"))
                        throw new InvalidDataException();
                    byte[]? bytes = null;
                    if (reply.Size > 0)
                    {
                        bytes = new byte[(int)reply.Size];
                        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                        if (!IsAvatar(bytes)) throw new InvalidDataException();
                    }
                    var photo = new AvatarData(bytes);
                    if (photo.Digest != digest) throw new InvalidDataException();
                    lock (_avatarLock)
                    {
                        if (_closing || !_online.TryGetValue(peer.Id, out var current) || current != peer) return;
                        Store.SaveAvatar(peer.Id, photo.Bytes);
                        _avatars[peer.Id] = photo;
                        _avatarBackoff.Remove(peer.Id);
                    }
                    Changed?.Invoke(null);
                }, timeout.Token).ConfigureAwait(false);
            }
            finally { _avatarSlots.Release(); }
        }
        catch (Exception)
        {
            // Do not interrupt chats for an offline peer or a dropped hint.
            lock (_avatarLock)
            {
                if (!_closing && _online.ContainsKey(peer.Id))
                {
                    int seconds = Math.Clamp(_avatarBackoff.GetValueOrDefault(peer.Id).Seconds * 2, 4, 60);
                    _avatarBackoff[peer.Id] = (Environment.TickCount64 + seconds * 1000L, seconds);
                }
            }
        }
        finally { lock (_avatarLock) _avatarWork.Remove(peer.Id); }
    }

    private async Task ServeAvatarAsync(Packet request, Stream stream, CancellationToken token)
    {
        if (request.Lobby || request.Group != null || request.GroupId != null) return;
        AvatarData photo;
        lock (_avatarLock)
        {
            if (_closing) return;
            photo = CachedAvatar(Id); // Never expose cached photos of other devices.
        }
        if (request.Text != photo.Digest) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        var reply = NewPacket("avatar", request.Id) with { Text = photo.Digest, Size = photo.Bytes?.Length ?? 0 };
        await Wire.WriteAsync(stream, reply, timeout.Token).ConfigureAwait(false);
        if (photo.Bytes != null) await stream.WriteAsync(photo.Bytes, timeout.Token).ConfigureAwait(false);
    }

    private async Task StopAvatarsAsync()
    {
        if (_discovery is IAvatarDiscovery discovery) discovery.AvatarAdvertised -= OnAvatarAdvertised;
        await _avatarStop.CancelAsync().ConfigureAwait(false);
        Task[] work;
        lock (_avatarLock) work = _avatarWork.Values.ToArray();
        await Task.WhenAll(work).ConfigureAwait(false);
        _avatarStop.Dispose();
        _avatarSlots.Dispose();
    }
}
