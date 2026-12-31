using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace CIM.Core;

/// <summary>Optional, per-peer screen path. All negotiation and frame deadlines stay on TLS.</summary>
internal sealed class ScreenChannel : IDisposable
{
    private readonly Socket _socket;
    private readonly IPAddress _peer;
    private readonly Lock _gate = new();
    private readonly ProbeWindow _health = new();
    // All outstanding UDP pictures may complete before the first ordered TLS
    // ticket is read. Evicting one early also invalidates dependent HEVC frames.
    private readonly Queue<(long Sequence, byte[] Frame)> _frames = new(ScreenFlow.MaxSlots);
    private readonly byte[] _receiveKey = RandomNumberGenerator.GetBytes(32);
    private ScreenDatagrams? _sender, _receiver;
    private byte[] _probe = [], _reply = [], _peerProbe = [], _peerReply = [];
    private long _newest, _requested, _sent;
    private TaskCompletionSource<byte[]?>? _waiting;
    private bool _highRate;
    private volatile bool _closed;

    private ScreenChannel(Socket socket, IPAddress peer)
    {
        _socket = socket;
        _peer = peer;
        Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    internal int Port { get; }
    internal byte[] ReceiveKey => (byte[])_receiveKey.Clone();
    internal bool Ready => !_closed && _health.Ready(Environment.TickCount64);
    internal long LastCompleted { get { lock (_gate) return _newest; } }

    internal static ScreenChannel? Open(IPAddress peerAddress)
    {
        if (peerAddress?.AddressFamily != AddressFamily.InterNetwork ||
            peerAddress.GetAddressBytes()[0] is 0 or >= 224) return null;
        Socket? socket = null;
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.ReceiveBufferSize = 1024 * 1024;
            socket.SendBufferSize = 512 * 1024;
            socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            return new(socket, peerAddress);
        }
        catch
        {
            socket?.Dispose();
            return null;
        }
    }

    internal bool Connect(int port, byte[]? sendKey, bool highRate = false)
    {
        if (port is < 1024 or > 65535 || sendKey?.Length != 32 ||
            CryptographicOperations.FixedTimeEquals(sendKey, _receiveKey)) return false;
        lock (_gate)
        {
            if (_closed || _probe.Length != 0) return false;
            try
            {
                // UDP connect also restricts incoming datagrams to this TLS peer and port.
                _socket.Connect(_peer, port);
                _sender = Direction(_receiveKey, sendKey, out _probe, out _reply);
                _receiver = Direction(sendKey, _receiveKey, out _peerProbe, out _peerReply, highRate);
                _highRate = highRate;
                return true;
            }
            catch
            {
                Dispose();
                return false;
            }
        }
    }

    private static ScreenDatagrams Direction(byte[] source, byte[] destination, out byte[] probe, out byte[] reply,
        bool highRate = false)
    {
        // Both TLS-negotiated random values contribute in wire order. Use independent
        // halves of the directional HKDF output for frame encryption and probe MACs.
        Span<byte> input = stackalloc byte[64], keys = stackalloc byte[64];
        source.CopyTo(input);
        destination.CopyTo(input[32..]);
        HKDF.DeriveKey(HashAlgorithmName.SHA256, input, keys, default, "CIM/screen-udp/v1"u8);
        probe = HMACSHA256.HashData(keys[32..], "probe"u8);
        reply = HMACSHA256.HashData(keys[32..], "reply"u8);
        return new(keys[..32].ToArray(), highRate);
    }

    internal async Task RunAsync(CancellationToken token)
    {
        // The receive loop owns its codec until it exits.
        if (Interlocked.Exchange(ref _receiver, null) is not { } receiver) return;
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var probes = ProbeAsync(stop.Token);
        try
        {
            using (receiver)
            {
                var buffer = new byte[1351];
                var budget = new ReceiveBudget(_highRate);
                long lastReply = -20;
                while (!stop.IsCancellationRequested)
                {
                    int count;
                    try { count = await _socket.ReceiveAsync(buffer, SocketFlags.None, stop.Token).ConfigureAwait(false); }
                    catch (SocketException ex) when (Transient(ex))
                    {
                        // Some UDP stacks report an ICMP error on the next receive.
                        await Task.Delay(100, stop.Token).ConfigureAwait(false);
                        continue;
                    }
                    long now = Environment.TickCount64;
                    if (!budget.Allow(count, now)) break;
                    if (count == 32)
                    {
                        if (CryptographicOperations.FixedTimeEquals(buffer.AsSpan(0, count), _peerProbe))
                        {
                            if (now - lastReply < 20) continue;
                            lastReply = now;
                            await SendProbeAsync(_reply, stop.Token).ConfigureAwait(false);
                            _health.Probe(now);
                        }
                        else if (CryptographicOperations.FixedTimeEquals(buffer.AsSpan(0, count), _peerReply))
                        {
                            _health.Reply(now);
                        }
                    }
                    else if (Ready && count is > 32 and <= 1350 &&
                             receiver.Accept(buffer.AsSpan(0, count), out var sequence) is { } frame)
                    {
                        Store(sequence, frame);
                    }
                }
            }
        }
        catch (Exception) { /* Losing the optional socket must not tear down the meeting. */ }
        finally
        {
            stop.Cancel();
            Dispose();
            await probes.ConfigureAwait(false);
        }
    }

    private async Task ProbeAsync(CancellationToken token)
    {
        long start = Environment.TickCount64;
        try
        {
            while (!token.IsCancellationRequested)
            {
                long now = Environment.TickCount64;
                if (!Ready)
                {
                    lock (_gate)
                    {
                        if (!Ready)
                        {
                            _waiting?.TrySetResult(null);
                            _frames.Clear();
                        }
                    }
                }
                await SendProbeAsync(_probe, token).ConfigureAwait(false);
                await Task.Delay(_health.Interval(start, now), token).ConfigureAwait(false);
            }
        }
        catch (Exception) { /* Cancellation or permanent socket failure. */ }
        finally { Dispose(); }
    }

    private static bool Transient(SocketException ex) => ex.SocketErrorCode is
        SocketError.NetworkDown or SocketError.NetworkUnreachable or SocketError.NetworkReset or
        SocketError.HostDown or SocketError.HostUnreachable or SocketError.ConnectionReset or
        SocketError.ConnectionRefused or SocketError.TimedOut or SocketError.NoBufferSpaceAvailable;

    private async ValueTask SendProbeAsync(byte[] packet, CancellationToken token)
    {
        try { await SendPacketAsync(packet, token).ConfigureAwait(false); }
        catch (SocketException ex) when (Transient(ex)) { /* Retry on the next heartbeat. */ }
    }

    private async ValueTask SendPacketAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        if (await _socket.SendAsync(data, SocketFlags.None, token).ConfigureAwait(false) != data.Length)
            throw new IOException("画面数据包发送不完整。");
    }

    internal async Task<bool> SendAsync(long sequence, byte[] jpeg, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Ready || _sender == null || sequence <= _sent ||
            jpeg is not { Length: > 0 } || jpeg.Length > ScreenProfile.MaxFrameBytes)
            return false;
        _sent = sequence;
        try
        {
            // A fast socket can complete every fragment synchronously.
            if (SynchronizationContext.Current != null)
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            await _sender.SendAsync(sequence, jpeg, SendPacketAsync, token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (SocketException ex) when (Transient(ex)) { return false; }
        catch (Exception)
        {
            Dispose();
            return false;
        }
    }

    private void Store(long sequence, byte[] frame)
    {
        lock (_gate)
        {
            if (_closed || sequence <= _newest || sequence < _requested) return;
            _newest = sequence;
            _waiting?.TrySetResult(sequence == _requested ? frame : null);
            if (sequence == _requested) return; // Delivered directly or already timed out.
            if (_frames.Count == ScreenFlow.MaxSlots) _frames.Dequeue();
            _frames.Enqueue((sequence, frame));
        }
    }

    internal async Task<byte[]?> TakeAsync(long sequence, TimeSpan maxWait, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        TaskCompletionSource<byte[]?> wait;
        lock (_gate)
        {
            if (!Ready || sequence <= _requested || _waiting != null) return null;
            _requested = sequence;
            while (_frames.TryPeek(out var next) && next.Sequence <= sequence)
            {
                _frames.Dequeue();
                if (next.Sequence == sequence) return next.Frame;
            }
            if (_newest >= sequence || maxWait <= TimeSpan.Zero) return null;
            wait = _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try { return await wait.Task.WaitAsync(maxWait, token).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }
        finally { lock (_gate) _waiting = null; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _waiting?.TrySetResult(null);
            _frames.Clear();
            _socket.Dispose();
            _sender?.Dispose();
            Interlocked.Exchange(ref _receiver, null)?.Dispose();
        }
    }

    // A fresh probe AND acknowledgement are required after an interruption.
    // Keep the same socket, codec and sequence space while TLS carries the video.
    internal sealed class ProbeWindow
    {
        private const int TimeoutMs = 4000;
        private long _probe = -TimeoutMs, _reply = -TimeoutMs;

        internal void Probe(long now) => Volatile.Write(ref _probe, now);
        internal void Reply(long now) => Volatile.Write(ref _reply, now);
        internal bool Ready(long now) =>
            now - Math.Min(Volatile.Read(ref _probe), Volatile.Read(ref _reply)) < TimeoutMs;

        internal int Interval(long start, long now) => Ready(now) ? 1000 :
            now - start < 300 ? 35 : now - start < TimeoutMs ? 250 : 2000;
    }

    // Count a rolling second, including the oldest partial bucket. Charge tiny
    // datagrams a minimum cost so empty packets cannot cause an unbounded loop.
    internal sealed class ReceiveBudget(bool highRate = false)
    {
        private readonly int _limit = ScreenBudget.DatagramLimit(highRate);
        private readonly int[] _buckets = new int[21];
        private long _tick;
        private int _bytes;

        internal bool Allow(int length, long now)
        {
            long tick = now / 50;
            _tick = Math.Max(_tick, tick - _buckets.Length);
            while (_tick < tick)
            {
                ref int oldest = ref _buckets[++_tick % _buckets.Length];
                _bytes -= oldest;
                oldest = 0;
            }
            int cost = Math.Max(64, length);
            if (cost > _limit - _bytes) return false;
            _bytes += cost;
            _buckets[tick % _buckets.Length] += cost;
            return true;
        }
    }
}
