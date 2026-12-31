using System.Buffers.Binary;
using System.Threading.Channels;

namespace CIM.Core;

internal enum MeetingOp : byte
{
    Ping, Snapshot, Roster, Share, Stop, Busy, Screen, Audio, Stroke, Clear, BoardFull, ScreenAck,
    ControlOffer, ControlRequest, ControlGrant, ControlEnd, ControlPulse, ControlInput, ScreenTicket
}

// The first 37 bytes encode operation, payload length and source certificate fingerprint.
// A guest can only claim its own fingerprint. Only the starter can relay another guest's media.
internal sealed record MeetingFrame(MeetingOp Op, string Sender, byte[] Data)
{
    public const int MaxScreen = 1024 * 1024, MaxAudio = 8192;

    public static bool ValidJpeg(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 12 or > MaxScreen || data[0] != 255 || data[1] != 216 ||
            data[^2] != 255 || data[^1] != 217) return false;
        // Bound the decoded surface before handing any network image to the UI.
        bool hasSize = false;
        for (int i = 2; i + 4 < data.Length;)
        {
            if (data[i++] != 255) return false;
            var marker = data[i++];
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[i..]);
            if (length < 2 || i + length > data.Length - 2) return false;
            if (marker == 0xda) return hasSize;
            if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
            {
                if (hasSize || marker > 0xc2 || length < 8) return false;
                var height = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 3)..]);
                var width = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 5)..]);
                if (height is 0 or > 1920 || width is 0 or > 1920 || height * width > 1920 * 1080)
                    return false;
                hasSize = true;
            }
            i += length;
        }
        return false;
    }

    public async Task WriteAsync(Stream stream, byte[] header, CancellationToken token)
    {
        header[0] = (byte)Op;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), Data.Length);
        Convert.FromHexString(Sender, header.AsSpan(5), out _, out _);
        if (Data.Length <= header.Length - 37)
        {
            // A voice packet or whiteboard delta fits in a single TLS write.
            Data.CopyTo(header, 37);
            await stream.WriteAsync(header.AsMemory(0, 37 + Data.Length), token).ConfigureAwait(false);
            return;
        }
        await stream.WriteAsync(header.AsMemory(0, 37), token).ConfigureAwait(false);
        await stream.WriteAsync(Data, token).ConfigureAwait(false);
    }

    public static async Task<MeetingFrame> ReadAsync(Stream stream, byte[] header, string peer, bool fromHost, CancellationToken token)
    {
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var op = (MeetingOp)header[0];
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
        var sender = ReadSender(header.AsSpan(5, 32), peer);
        if (sender != peer && !(fromHost && op is MeetingOp.Screen or MeetingOp.Audio or MeetingOp.ScreenTicket))
            throw new InvalidDataException("会议来源无效。");
        var valid = op switch
        {
            MeetingOp.Snapshot => fromHost && length is > 0 and <= 1024 * 1024,
            MeetingOp.Roster => fromHost && length is > 0 and <= 16 * 1024,
            MeetingOp.Share or MeetingOp.Stop => !fromHost && length == 0,
            MeetingOp.Busy or MeetingOp.BoardFull or MeetingOp.Clear => fromHost && length == 0,
            MeetingOp.Screen => length is > 0 and <= MaxScreen,
            MeetingOp.ScreenAck => length == 9,
            MeetingOp.ScreenTicket => length == 8,
            MeetingOp.Audio => length is > 0 and <= MaxAudio && length % 2 == 0,
            MeetingOp.Stroke => length is > 0 and <= 32 * 1024,
            MeetingOp.ControlOffer or MeetingOp.ControlEnd => length == 16,
            MeetingOp.ControlRequest => length == 32,
            MeetingOp.ControlGrant => length == 40,
            MeetingOp.ControlPulse => length == 24,
            MeetingOp.ControlInput => length == RemoteInput.FrameSize,
            MeetingOp.Ping => length == 0,
            _ => false
        };
        if (!valid) throw new InvalidDataException("无效会议数据。");
        // Only publish a frame after ReadExactlyAsync overwrites the whole buffer.
        var data = length == 0 ? Array.Empty<byte>() : GC.AllocateUninitializedArray<byte>(length);
        if (length > 0) await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
        return new MeetingFrame(op, sender, data);
    }

    private static string ReadSender(ReadOnlySpan<byte> fingerprint, string peer)
    {
        // Most frames are from the connected peer. Only forwarded media needs a different string.
        Span<char> text = stackalloc char[64];
        if (!Convert.TryToHexString(fingerprint, text, out int length) || length != text.Length)
            throw new InvalidDataException("会议来源无效。");
        return text.SequenceEqual(peer) ? peer : new string(text);
    }
}

// Each connection has one reader and one writer. Slow viewers drop stale media before
// control traffic queues up. A viewer unable to keep up with the board must reconnect.
internal sealed class MeetingLink(string self, string peer, bool fromHost)
{
    private readonly Channel<MeetingFrame> _pending = Channel.CreateBounded<MeetingFrame>(
        new BoundedChannelOptions(64) { SingleReader = true });
    private readonly Lock _screenLock = new();
    private readonly ScreenFlow _flow = new();
    private readonly ScreenPath _path = new();
    private const byte Missed = 0x80;
    private volatile string _route = "";
    internal string Route => _route;
    private MeetingFrame? _latest;
    private long _latestAt;
    private MeetingFrame? _signal;
    private readonly CancellationTokenSource _abort = new();
    private volatile bool _disconnected;
    internal bool IsConnected => !_disconnected && !_abort.IsCancellationRequested;

    public int ScreenLevel { get { lock (_screenLock) return _flow.Level; } }

    public void ResetScreen()
    {
        lock (_screenLock)
        {
            _flow.Reset();
            _route = "";
            _latest = _signal = null;
        }
    }

    // One pending picture in addition to at most two already on the wire. While the
    // viewer is behind, allow speech, receipts and board traffic through immediately.
    private void ScheduleScreen()
    {
        if (_latest == null || _signal != null || !_flow.HasCredit) return;
        _signal = _latest with { Data = [] };
        if (!_pending.Writer.TryWrite(_signal)) _abort.Cancel();
    }

    public void Enqueue(MeetingFrame frame)
    {
        if (frame.Op == MeetingOp.Audio && _pending.Reader.Count >= 12) return;
        if (frame.Op is MeetingOp.Screen or MeetingOp.Roster or MeetingOp.Stop)
        {
            lock (_screenLock)
            {
                if (frame.Op == MeetingOp.Screen)
                {
                    if (_latest != null) _flow.ReplacePending();
                    _latest = frame;
                    _latestAt = ScreenFlow.Now;
                    ScheduleScreen();
                    return;
                }
                else _latest = _signal = null; // Never show an old presenter's frame after a switch.
            }
        }
        if (!_pending.Writer.TryWrite(frame)) _abort.Cancel();
    }

    internal bool TryDequeue(out MeetingFrame frame)
    {
        while (_pending.Reader.TryRead(out var queued))
        {
            if (queued.Op != MeetingOp.Screen) { frame = queued; return true; }
            lock (_screenLock)
            {
                if (!ReferenceEquals(_signal, queued) || _latest == null) continue;
                _signal = null;
                if (!_flow.HasCredit) continue;
                frame = _latest;
                _latest = null;
                return true;
            }
        }
        frame = null!;
        return false;
    }

    public async Task RunAsync(Stream stream, Action<MeetingFrame> receive, CancellationToken session,
        CancellationToken transport, bool feedback, Func<int>? downstream = null, ScreenChannel? channel = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(session, transport, _abort.Token);
        using var closed = stop.Token.Register(() => _disconnected = true);
        var media = channel?.RunAsync(stop.Token) ?? Task.CompletedTask;
        var reading = ReadAsync(stream, receive, stop.Token, feedback, downstream, channel);
        var writing = WriteAsync(stream, stop.Token, feedback, channel);
        var ping = PingAsync(stop.Token);
        await Task.WhenAny(reading, writing, ping).ConfigureAwait(false);
        _disconnected = true;
        await stop.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(reading, writing, ping, media).ConfigureAwait(false);
    }

    private async Task ReadAsync(Stream stream, Action<MeetingFrame> receive, CancellationToken token,
        bool feedback, Func<int>? downstream, ScreenChannel? channel)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        long start = Environment.TickCount64;
        long received = 0;
        var header = new byte[37];
        int frames = 0, bytes = 0, audio = 0, inputs = 0;
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(20));
            var frame = await MeetingFrame.ReadAsync(stream, header, peer, fromHost, idle.Token).ConfigureAwait(false);
            if (Environment.TickCount64 - start >= 1000)
            {
                start = Environment.TickCount64;
                frames = bytes = audio = inputs = 0;
            }
            bool lost = false;
            if (frame.Op == MeetingOp.ScreenTicket)
            {
                // Only the small ordered ticket goes over TLS. It binds the UDP frame to the
                // presenter and roster, so no late image can cross a stop or grant boundary.
                long id = BinaryPrimitives.ReadInt64BigEndian(frame.Data);
                if (channel == null || !feedback || id != received + 1) throw new InvalidDataException("无效的画面序号。");
                var jpeg = await channel.TakeAsync(id, TimeSpan.FromMilliseconds(32), idle.Token).ConfigureAwait(false);
                lost = jpeg == null;
                frame = new MeetingFrame(MeetingOp.Screen, frame.Sender, jpeg ?? []);
                if (!lost) _route = "UDP";
            }
            else if (frame.Op == MeetingOp.Screen) _route = "TCP";
            bytes += frame.Data.Length;
            bool excess = frame.Op == MeetingOp.ControlInput ? ++inputs > 100 : ++frames > (fromHost ? 1200 : 120);
            if (excess || bytes > 10 * 1024 * 1024)
                throw new InvalidDataException("会议发送过于频繁。");
            if (!fromHost && frame.Op == MeetingOp.Audio && (audio += frame.Data.Length) > 48 * 1024)
                continue;
            if (frame.Op == MeetingOp.ScreenAck)
            {
                int relay = frame.Data[8] & ~Missed;
                bool dropped = (frame.Data[8] & Missed) != 0;
                if (!feedback || (dropped && channel == null) || relay >= ScreenProfile.Levels.Count || (!fromHost && relay != 0))
                    throw new InvalidDataException("无效的画面回执。");
                CompleteScreen(BinaryPrimitives.ReadInt64BigEndian(frame.Data), relay, true, dropped);
                continue;
            }
            if (frame.Op == MeetingOp.Ping) continue;
            if (!lost) receive(frame);
            if (feedback && frame.Op == MeetingOp.Screen)
            {
                // Count only frames sent over this link, never the presenter's local captures.
                var ack = new byte[9];
                BinaryPrimitives.WriteInt64BigEndian(ack, ++received);
                ack[8] = (byte)((downstream?.Invoke() ?? 0) | (lost ? Missed : 0));
                Enqueue(new MeetingFrame(MeetingOp.ScreenAck, self, ack));
            }
        }
    }

    private void CompleteScreen(long sequence, int relayLevel, bool feedback, bool dropped = false)
    {
        lock (_screenLock)
        {
            var now = ScreenFlow.Now;
            if (_flow.Complete(sequence, now, relayLevel, feedback, _latest == null ? 0 : now - _latestAt))
            {
                _path.Report(dropped, now);
                ScheduleScreen();
            }
        }
    }

    private async Task WriteAsync(Stream stream, CancellationToken token, bool feedback, ScreenChannel? channel)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        var header = new byte[37 + 2048];
        while (await _pending.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            while (TryDequeue(out var frame))
            {
                idle.CancelAfter(TimeSpan.FromSeconds(12));
                long sequence = 0;
                if (frame.Op == MeetingOp.Screen)
                {
                    lock (_screenLock) sequence = _flow.Begin(ScreenFlow.Now);
                    if (channel is { Ready: true } && frame.Data.Length <= ScreenProfile.FullHd.MaxBytes &&
                        _path.TryUdp(ScreenFlow.Now) &&
                        await channel.SendAsync(sequence, frame.Data, idle.Token).ConfigureAwait(false))
                    {
                        var ticket = new byte[8];
                        BinaryPrimitives.WriteInt64BigEndian(ticket, sequence);
                        frame = new MeetingFrame(MeetingOp.ScreenTicket, frame.Sender, ticket);
                        _route = "UDP";
                    }
                    else _route = "TCP";
                }
                await frame.WriteAsync(stream, header, idle.Token).ConfigureAwait(false);
                if (!feedback && sequence != 0) CompleteScreen(sequence, 0, false);
            }
    }

    private async Task PingAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            Enqueue(new MeetingFrame(MeetingOp.Ping, self, []));
    }
}
