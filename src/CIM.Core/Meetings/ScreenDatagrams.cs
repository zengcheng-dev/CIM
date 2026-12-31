using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace CIM.Core;

// One fresh key per direction of a negotiated TLS session. The first 12 header
// bytes (positive sequence, shard index) are also the unique GCM nonce.
internal sealed class ScreenDatagrams : IDisposable
{
    private const int Header = 16, Tag = 16, Payload = 1350 - Header - Tag;
    private const int Group = 8, MaxFrame = ScreenProfile.MaxFrameBytes;
    private readonly int _allocationsPerSecond;
    private readonly AesGcm _cipher;
    private readonly Lock _gate = new();
    private readonly PartialFrame?[] _frames = new PartialFrame[3];
    private readonly Queue<(long At, int Bytes)> _starts = new(ScreenBudget.MaxFrames);
    private int _allocated;
    private long _lastSent, _floor;
    private bool _disposed;

    internal ScreenDatagrams(byte[] key, bool highRate = false)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32) throw new ArgumentException("屏幕通道需要 32 字节密钥。", nameof(key));
        _cipher = new AesGcm(key, Tag);
        _allocationsPerSecond = ScreenBudget.DatagramLimit(highRate);
    }

    private static int Count(int length) => (length + Payload - 1) / Payload;
    private static int Groups(int count) => (count + Group - 1) / Group;
    private static int Size(int length, int index) => Math.Min(Payload, length - index * Payload);

    private static void Xor(Span<byte> target, ReadOnlySpan<byte> data)
    {
        int length = Math.Min(target.Length, data.Length);
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            for (; i <= length - Vector<byte>.Count; i += Vector<byte>.Count)
                (new Vector<byte>(target[i..]) ^ new Vector<byte>(data[i..])).CopyTo(target[i..]);
        }
        for (; i < length; i++) target[i] ^= data[i];
    }

    // The callback borrows the encrypted packet until its ValueTask completes.
    internal async Task SendAsync(long sequence, byte[] jpeg,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> send, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(jpeg);
        ArgumentNullException.ThrowIfNull(send);
        if (jpeg.Length is 0 or > MaxFrame) throw new ArgumentOutOfRangeException(nameof(jpeg));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (sequence <= _lastSent) throw new ArgumentOutOfRangeException(nameof(sequence));
            _lastSent = sequence; // Even a cancelled or failed send consumes its nonce range.
        }

        var packet = new byte[Header + Payload + Tag];
        var parity = new byte[Payload];
        BinaryPrimitives.WriteInt64BigEndian(packet, sequence);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(12), jpeg.Length);
        int count = Count(jpeg.Length);
        for (int first = 0; first < count; first += Group)
        {
            int width = Size(jpeg.Length, first);
            Array.Clear(parity, 0, width);
            for (int i = first; i < Math.Min(first + Group, count); i++)
            {
                var part = jpeg.AsMemory(i * Payload, Size(jpeg.Length, i));
                Xor(parity, part.Span);
                await Write(i, part.Span).ConfigureAwait(false);
            }
            // Parity indices follow all data indices. A short tail is zero-padded
            // for XOR only, and its exact length is authenticated in every header.
            await Write(count + first / Group, parity.AsSpan(0, width)).ConfigureAwait(false);
        }

        ValueTask Write(int index, ReadOnlySpan<byte> data)
        {
            token.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(8), index);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _cipher.Encrypt(packet.AsSpan(0, 12), data, packet.AsSpan(Header, data.Length),
                    packet.AsSpan(Header + data.Length, Tag), packet.AsSpan(0, Header));
            }
            return send(packet.AsMemory(0, Header + data.Length + Tag), token);
        }
    }

    internal byte[]? Accept(ReadOnlySpan<byte> packet, out long sequence)
    {
        sequence = 0;
        if (packet.Length is <= Header + Tag or > Header + Payload + Tag) return null;
        long id = BinaryPrimitives.ReadInt64BigEndian(packet);
        int index = BinaryPrimitives.ReadInt32BigEndian(packet[8..]);
        int length = BinaryPrimitives.ReadInt32BigEndian(packet[12..]);
        if (id <= 0 || length is <= 0 or > MaxFrame) return null;
        int count = Count(length);
        if ((uint)index >= count + Groups(count)) return null;
        int size = Size(length, index < count ? index : (index - count) * Group);
        if (packet.Length != Header + size + Tag) return null;
        Span<byte> part = stackalloc byte[size];
        lock (_gate)
        {
            if (_disposed) return null;
            try
            {
                _cipher.Decrypt(packet[..12], packet.Slice(Header, size), packet[^Tag..], part, packet[..Header]);
            }
            catch (CryptographicException) { return null; }

            // Only authenticated packets can allocate a frame, evict an earlier
            // one or advance the replay window. Never revive expired fragments.
            long now = Environment.TickCount64;
            long floor = _floor;
            foreach (var entry in _frames)
                if (entry != null && now - entry.Start >= 1000) floor = Math.Max(floor, entry.Id);
            DiscardThrough(floor);
            if (id <= _floor) return null;
            int slot = (int)(id % _frames.Length);
            var frame = _frames[slot];
            if (frame?.Id != id)
            {
                // One short authenticated fragment can request a whole image.
                // Bound both allocation rate and bytes over the last second.
                while (_starts.TryPeek(out var oldest) && now - oldest.At >= 1000)
                    _allocated -= _starts.Dequeue().Bytes;
                if (_starts.Count == ScreenBudget.MaxFrames || length > _allocationsPerSecond - _allocated)
                    return null;
                _starts.Enqueue((now, length));
                _allocated += length;
                DiscardThrough(id - _frames.Length);
                frame = _frames[slot] = new PartialFrame(id, now, length, count);
            }
            if (frame.Data.Length != length || !frame.Add(index, part)) return null;
            DiscardThrough(id);
            sequence = id;
            return frame.Data;
        }
    }

    private void DiscardThrough(long id)
    {
        if (id <= _floor) return;
        _floor = id;
        for (int i = 0; i < _frames.Length; i++)
            if (_frames[i]?.Id <= id) _frames[i] = null;
    }

    private sealed class PartialFrame(long id, long start, int length, int count)
    {
        internal long Id { get; } = id;
        internal long Start { get; } = start;
        internal byte[] Data { get; } = GC.AllocateUninitializedArray<byte>(length);
        private readonly bool[] _seen = new bool[count];
        private readonly byte[]?[] _parity = new byte[Groups(count)][];
        private int _received;

        internal bool Add(int index, ReadOnlySpan<byte> part)
        {
            int group = index < count ? index / Group : index - count;
            if (index < count)
            {
                if (_seen[index]) return false;
                part.CopyTo(Data.AsSpan(index * Payload));
                _seen[index] = true;
                if (++_received == count) return true;
                if (_parity[group] == null) return false;
                part = _parity[group];
            }
            else if (_parity[group] != null) return false;

            int first = group * Group, end = Math.Min(first + Group, count);
            int missing = -1;
            for (int i = first; i < end; i++)
            {
                if (_seen[i]) continue;
                if (missing >= 0)
                {
                    // In-order delivery rarely needs to retain a parity shard.
                    _parity[group] ??= part.ToArray();
                    return false;
                }
                missing = i;
            }
            if (missing < 0) return false;
            var recovered = Data.AsSpan(missing * Payload, Size(length, missing));
            part[..recovered.Length].CopyTo(recovered);
            for (int i = first; i < end; i++)
                if (i != missing) Xor(recovered, Data.AsSpan(i * Payload, Size(length, i)));
            _parity[group] = null;
            _seen[missing] = true;
            return ++_received == count;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _cipher.Dispose();
            _starts.Clear();
            Array.Clear(_frames);
        }
    }
}
