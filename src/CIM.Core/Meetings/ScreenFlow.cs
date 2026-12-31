using System.Diagnostics;

namespace CIM.Core;

// One instance per direction of a TLS connection. MeetingLink serializes calls under
// its screen lock. Timings are measured locally, so no shared clock is required.
internal sealed class ScreenFlow
{
    private readonly Queue<(long Sequence, long Started)> _outstanding = new(2);
    private long _serial;
    private int _level, _remoteLevel;
    private int _replaced, _samples, _stableSamples;
    private long _window = -1, _totalTime, _stableTime, _promotedAt = -1;
    private int _recoveryMs = 1800;

    public static long Now => (long)(Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency));
    public int Level => Math.Max(_level, _remoteLevel);
    public bool HasCredit => _outstanding.Count < 2;

    public void Reset()
    {
        // Keep the sequence monotonic across presenter changes. Ignore any old replies.
        _outstanding.Clear();
        _level = _remoteLevel = _stableSamples = 0;
        _stableTime = 0;
        _recoveryMs = 1800;
        _promotedAt = -1;
        StartWindow(-1);
    }

    public void ReplacePending() => _replaced++;

    public long Begin(long now)
    {
        if (!HasCredit) throw new InvalidOperationException("屏幕发送窗口已满。");
        if (_window < 0) StartWindow(now);
        _outstanding.Enqueue((++_serial, now));
        return _serial;
    }

    public bool Complete(long sequence, long now, int relayLevel, bool hasFeedback)
    {
        // A reliable ordered stream returns one receipt per transmitted JPEG, including
        // frames superseded before rendering. A duplicate cannot open another send slot.
        if ((uint)relayLevel >= ScreenProfile.Levels.Count ||
            !_outstanding.TryPeek(out var next) || next.Sequence != sequence) return false;
        _outstanding.Dequeue();
        _remoteLevel = relayLevel;
        _totalTime += Math.Max(0, now - next.Started);
        _samples++;
        var elapsed = now - _window;
        if (elapsed < 450) return true;

        // With two slots, a round trip approaching two frame intervals leaves no headroom.
        // A peer without receipt support is judged by the duration of the actual write.
        var interval = 1000d / ScreenProfile.Levels[Level].Fps;
        var ratio = _totalTime / (_samples * interval);
        var losses = (double)_replaced / (_replaced + _samples);
        var congested = ratio > (hasFeedback ? 1.55 : 0.95) || (_replaced >= 2 && losses >= 0.15);
        if (congested)
        {
            if (_promotedAt >= 0 && now - _promotedAt < 2000)
                _recoveryMs = Math.Min(7200, _recoveryMs * 2);
            _promotedAt = -1;
            int steps = ratio > 3 || losses > 0.5 ? 2 : 1;
            _level = Math.Min(ScreenProfile.Levels.Count - 1, Level + steps);
            _stableSamples = 0;
            _stableTime = 0;
        }
        else if (_level > 0 && ratio < (hasFeedback ? 0.95 : 0.6) && _replaced == 0)
        {
            _stableTime += Math.Min(elapsed, 1000);
            _stableSamples += _samples;
            if (_stableTime >= _recoveryMs && _stableSamples >= 3)
            {
                if (_promotedAt >= 0) _recoveryMs = 1800;
                _promotedAt = now;
                _level--;
                _stableSamples = 0;
                _stableTime = 0;
            }
        }
        else
        {
            _stableTime = 0;
            _stableSamples = 0;
        }
        StartWindow(now);
        return true;
    }

    private void StartWindow(long now)
    {
        _window = now;
        _samples = _replaced = 0;
        _totalTime = 0;
    }
}
