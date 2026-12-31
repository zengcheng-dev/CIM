namespace CIM.Core;

// Per link, independent of the chosen capture profile and any relay feedback.
// A token bucket lets a detailed slide go out immediately without allowing a
// burst to exhaust the entire second's allowance and freeze subsequent frames.
internal sealed class ScreenBudget
{
    internal const int MaxFrames = ScreenProfile.TargetFps + 12;
    internal static int StreamLimit(bool negotiated) =>
        (negotiated ? ScreenProfile.HighBytesPerSecond : ScreenProfile.BytesPerSecond) * 5 / 4;
    // UDP includes authentication tags, parity, and a partial rolling-window bucket.
    internal static int DatagramLimit(bool negotiated) => (negotiated ? 24 : 14) * 1024 * 1024;
    private const long Burst = ScreenProfile.MaxFrameBytes * 1000L;
    private long _at, _credit = Burst;

    // Credit is measured in thousandths of a byte. Charge only on success.
    internal int DelayOrSpend(int length, long now, bool highRate = false)
    {
        if ((uint)length > ScreenProfile.MaxFrameBytes) throw new InvalidDataException("共享画面超过单帧上限。");
        int rate = highRate ? ScreenProfile.HighBytesPerSecond : ScreenProfile.BytesPerSecond;
        _credit = Math.Min(Burst, _credit + Math.Clamp(now - _at, 0, 1000) * rate);
        _at = now;
        long cost = length * 1000L;
        if (cost > _credit) return (int)((cost - _credit + rate - 1) / rate);
        _credit -= cost;
        return 0;
    }
}
