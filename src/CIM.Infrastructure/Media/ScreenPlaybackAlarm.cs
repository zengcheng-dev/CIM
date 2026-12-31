namespace CIM.Infrastructure;

// One reusable wakeup per active viewer. Do not wake a stationary meeting or
// impose the compositor's next full refresh interval on almost-due frames.
public sealed class ScreenPlaybackAlarm : IDisposable
{
    private readonly Timer _fallback;
    private readonly ScreenPacer? _pacer;
    private readonly RegisteredWaitHandle? _wait;

    public ScreenPlaybackAlarm(Action onDue)
    {
        _fallback = new Timer(_ => onDue(), null, Timeout.Infinite, Timeout.Infinite);
        if (!OperatingSystem.IsWindows()) return;
        _pacer = new(CancellationToken.None);
        if (!_pacer.SafeWaitHandle.IsInvalid)
            _wait = ThreadPool.RegisterWaitForSingleObject(_pacer, (_, _) => onDue(), null, Timeout.Infinite, false);
    }

    public void Schedule(double delayMs)
    {
        if (_wait != null && _pacer!.TryArm(delayMs)) return;
        _fallback.Change(Math.Max(1, (int)Math.Ceiling(delayMs)), Timeout.Infinite);
    }

    public void Dispose()
    {
        _wait?.Unregister(null);
        _pacer?.Dispose();
        _fallback.Dispose();
    }
}
