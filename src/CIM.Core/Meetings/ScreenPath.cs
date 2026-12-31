namespace CIM.Core;

// The receiver already repairs isolated missing packets. If whole pictures still
// disappear, use the TLS stream briefly and probe UDP again without rejoining.
internal sealed class ScreenPath
{
    private int _penalty;
    private long _retryAt;

    internal bool TryUdp(long now) => now >= Volatile.Read(ref _retryAt);

    internal void Report(bool missing, long now)
    {
        if (!missing)
        {
            if (_penalty > 0) _penalty--;
            return;
        }
        // Two consecutive misses or a sustained loss of one picture in four.
        _penalty += 4;
        if (_penalty < 8) return;
        Volatile.Write(ref _retryAt, now + 5_000);
        _penalty = 0;
    }
}
