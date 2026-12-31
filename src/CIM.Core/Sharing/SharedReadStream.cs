using System.Buffers.Binary;

namespace CIM.Core;

// A single pinned TLS connection per open file. No temp file and no reads
// until the consumer asks for bytes. Each seek can start a new range.
internal sealed class SharedReadStream : Stream
{
    internal const int MaxRange = 256 * 1024;
    private const int HeaderSize = 12;
    private const int DownloadWindow = 4;
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _alive;
    private readonly ShareHandle? _local;
    private readonly bool _download;
    private readonly byte[] _headers;
    private byte[] _buffer = [];
    private readonly byte[] _marker = new byte[1];
    private Stream? _wire;
    private Task? _connection;
    private Task<bool>? _ready;
    private long _position, _start, _requestedUntil;
    private int _count, _busy, _disposed;

    internal SharedReadStream(long length, CancellationToken token, ShareHandle? local = null,
        CancellationToken sharing = default, bool download = false)
    {
        Length = length;
        _local = local;
        _download = download;
        _headers = local != null ? [] : new byte[HeaderSize * (download ? DownloadWindow : 1)];
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token, sharing);
        _alive = _stop.Token;
        if (local != null) _alive.Register(local.Dispose);
    }

    internal async Task ConnectAsync(IPeerTransport transport, Peer peer, Packet request)
    {
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _stop.CancelAfter(TimeSpan.FromSeconds(15));
        _connection = RunAsync();
        await opened.Task.ConfigureAwait(false);

        async Task RunAsync()
        {
            try
            {
                await transport.ConnectAsync(peer, async (stream, token) =>
                {
                    await Wire.WriteAsync(stream, request, token).ConfigureAwait(false);
                    var response = await Wire.ReadAsync(stream, token).ConfigureAwait(false);
                    if (response.Kind != "share-opened" || response.Id != request.Id || response.Size != Length)
                        throw ShareHandle.Denied();
                    _wire = stream;
                    if (!_download) _ready = WaitForRangeAsync();
                    _stop.CancelAfter(Timeout.Infinite);
                    opened.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                }, _alive).ConfigureAwait(false);
            }
            catch (Exception ex) { opened.TrySetException(ex); }
            finally
            {
                opened.TrySetException(ShareHandle.Denied());
                Stop();
            }
        }
    }

    // Keep a read pending even while the viewer is paused. EOF invalidates the cache.
    private async Task<bool> WaitForRangeAsync()
    {
        try
        {
            if (await _wire!.ReadAsync(_marker, _alive).ConfigureAwait(false) == 1 && _marker[0] == 1) return true;
        }
        catch (Exception) { }
        Stop();
        return false;
    }

    public override long Length { get; }
    public override long Position { get => Interlocked.Read(ref _position); set => Seek(value, SeekOrigin.Begin); }
    public override bool CanRead => !_alive.IsCancellationRequested;
    public override bool CanSeek => !_download && CanRead;
    public override bool CanWrite => false;
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private void Enter()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (_alive.IsCancellationRequested) throw new IOException("共享已停止或连接已断开。");
        if (Interlocked.Exchange(ref _busy, 1) != 0) throw new IOException("请等待上一次读取完成。");
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        if (_download) throw new NotSupportedException();
        Enter();
        try
        {
            long next = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(_position + offset),
                SeekOrigin.End => checked(Length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (next < 0 || next > Length) throw new IOException("读取位置超出文件范围。");
            return _position = next;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = ReadAsync(buffer.AsMemory(offset, count));
        return read.IsCompletedSuccessfully ? read.Result : read.AsTask().GetAwaiter().GetResult();
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
        ReadAsync(buffer.AsMemory(offset, count), token).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Enter();
        try
        {
            if (buffer.IsEmpty || _position == Length) return 0;
            if (_download)
            {
                // A save consumes the entire file in order. Fill the copy loop's pooled memory
                // directly, never crossing a range boundary (each one carries its own marker).
                int length = (int)Math.Min(Math.Min(buffer.Length, Length - _position), MaxRange - _position % MaxRange);
                await FetchAsync(buffer[..length], token).ConfigureAwait(false);
                _position += length;
                return length;
            }
            if (_position < _start || _position >= _start + _count)
            {
                int ahead = _count > 0 && _position == _start + _count ? 128 * 1024 : 4096;
                int wanted = (int)Math.Min(Length - _position, Math.Clamp(buffer.Length, ahead, MaxRange));
                if (_buffer.Length < wanted)
                    _buffer = GC.AllocateUninitializedArray<byte>((int)Math.Min(Length,
                        wanted <= 4096 ? 4096 : wanted <= 128 * 1024 ? 128 * 1024 : MaxRange));
                await FetchAsync(_buffer.AsMemory(0, wanted), token).ConfigureAwait(false);
                _start = _position;
                _count = wanted;
            }
            token.ThrowIfCancellationRequested();
            if (_alive.IsCancellationRequested) throw ShareHandle.Denied();
            int at = (int)(_position - _start);
            int n = Math.Min(buffer.Length, _count - at);
            _buffer.AsMemory(at, n).CopyTo(buffer);
            _position += n;
            return n;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private async ValueTask FetchAsync(Memory<byte> destination, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _alive);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        try
        {
            if (_local != null)
                await _local.ReadAsync(_position, destination, ct).ConfigureAwait(false);
            else if (_download)
            {
                if (_position % MaxRange == 0)
                {
                    if (_requestedUntil < Length && _requestedUntil - _position <= MaxRange)
                        await _wire!.WriteAsync(NextRequests(), ct).ConfigureAwait(false);
                    await _wire!.ReadExactlyAsync(_marker, ct).ConfigureAwait(false);
                    if (_marker[0] != 1) throw ShareHandle.Denied();
                }
                await _wire!.ReadExactlyAsync(destination, ct).ConfigureAwait(false);
            }
            else
            {
                WriteHeader(_headers, _position, destination.Length);
                await _wire!.WriteAsync(_headers, ct).ConfigureAwait(false);
                if (!await _ready!.WaitAsync(ct).ConfigureAwait(false)) throw ShareHandle.Denied();
                await _wire.ReadExactlyAsync(destination, ct).ConfigureAwait(false);
                _ready = WaitForRangeAsync();
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            Stop();
            token.ThrowIfCancellationRequested();
            throw new IOException("无法读取共享文件，文件可能已变化或对方已停止共享。", ex);
        }
    }

    // Pipeline unchanged 12-byte requests on the same TLS stream for explicit saves only.
    // A slow disk can leave at most four unconsumed ranges (1 MiB) in flight.
    private ReadOnlyMemory<byte> NextRequests()
    {
        int written = 0;
        while (_requestedUntil < Length && _requestedUntil - _position < DownloadWindow * MaxRange)
        {
            int count = (int)Math.Min(MaxRange, Length - _requestedUntil);
            WriteHeader(_headers.AsSpan(written), _requestedUntil, count);
            _requestedUntil += count;
            written += HeaderSize;
        }
        return _headers.AsMemory(0, written);
    }

    private static void WriteHeader(Span<byte> header, long offset, int count)
    {
        BinaryPrimitives.WriteInt64BigEndian(header, offset);
        BinaryPrimitives.WriteInt32BigEndian(header[8..], count);
    }

    private void Stop()
    {
        try { _stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Stop();
            _stop.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        Dispose();
        if (_connection != null) await _connection.ConfigureAwait(false);
        if (_ready != null) await _ready.ConfigureAwait(false);
    }
}
