using System.Net;
using CIM.Core;
using CIM.Infrastructure;

namespace CIM.Mobile.Tests;

// Complete a real exchange but optionally release its result out of order. Cancellation
// alone cannot protect a UI against a reply already dispatched by the transport.
internal sealed class DelayedTransport(string directory) : IPeerTransport
{
    internal sealed class Reply
    {
        public readonly TaskCompletionSource Received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Transport _inner = new(directory);
    private Reply? _next;
    private int _count;
    public int Count => Volatile.Read(ref _count);
    internal Reply HoldNext() => _next = new Reply();
    public string Id => _inner.Id;
    public int Port => _inner.Port;
    public event Action<string>? Warning { add => _inner.Warning += value; remove => _inner.Warning -= value; }
    public Func<string, IPAddress, Stream, CancellationToken, Task>? Handler
    {
        get => _inner.Handler;
        set => _inner.Handler = value;
    }
    public void Start() => _inner.Start();
    public async Task ConnectAsync(Peer peer, Func<Stream, CancellationToken, Task> exchange,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _count);
        var hold = Interlocked.Exchange(ref _next, null);
        await _inner.ConnectAsync(peer, exchange, cancellationToken).ConfigureAwait(false);
        if (hold == null) return;
        hold.Received.TrySetResult();
        await hold.Release.Task.ConfigureAwait(false);
    }
    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}
