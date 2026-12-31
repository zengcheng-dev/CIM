using CIM.Core;

namespace CIM.Desktop;

// The caller serializes access. The queue owns each decoded image until
// it is presented or evicted. A stationary desktop needs no recurring timer.
internal sealed class ScreenPlayout<T> where T : class, IDisposable
{
    internal const double FrameMs = 1000d / ScreenProfile.TargetFps;
    private readonly Queue<T> _frames = new(2);
    private double _next;
    public bool Pending => _frames.Count != 0;
    public T? First => _frames.TryPeek(out var frame) ? frame : null;
    public double Delay(double nowMs) => Math.Clamp(_next - nowMs, 0, FrameMs * 2);

    public void Add(T frame, double receivedMs)
    {
        // Absorb short network jitter without accumulating additional video latency.
        // Keep the cadence through short gaps, restart it after an idle period.
        if (!Pending && (_next == 0 || receivedMs > _next + FrameMs))
            _next = receivedMs + FrameMs;
        if (_frames.Count == 2)
        {
            _frames.Dequeue().Dispose();
            _next = Math.Min(receivedMs, _next + FrameMs);
        }
        _frames.Enqueue(frame);
    }

    public T? Take(double nowMs, bool immediate)
    {
        if (!Pending || (!immediate && nowMs + 1 < _next)) return null;
        // After a stall, jump to the most recent complete frame. Never replay a backlog.
        if (immediate || nowMs - _next > FrameMs * 1.5)
        {
            while (_frames.Count > 1) _frames.Dequeue().Dispose();
            _next = nowMs;
        }
        // Spread a pair of nearly simultaneous decodes rather than showing
        // both in a single display refresh. Never try to catch up in a burst.
        _next = Math.Max(_next + FrameMs, nowMs + FrameMs * 0.65);
        return _frames.Dequeue();
    }

    public void Clear()
    {
        while (_frames.TryDequeue(out var frame)) frame.Dispose();
        _next = 0;
    }
}
