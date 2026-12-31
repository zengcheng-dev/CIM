using System.Diagnostics;

namespace CIM.Core;

// One instance per direction of a TLS connection. MeetingLink serializes calls under
// its screen lock. Timings are measured locally, so no shared clock is required.
internal sealed class ScreenFlow
{
    private readonly Queue<(long Sequence, long Started)> _outstanding = new(2);
    private long _serial;
    private int _level, _remoteLevel;
    private int _replaced, _lossIntervals, _late, _samples, _stableSamples;
    private bool _lostSinceReceipt, _draining;
    private long _window = -1, _totalTime, _stableTime, _promotedAt = -1;
    private int _recoveryMs = 1800;

    public static long Now => (long)(Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency));
    public int Level => Math.Max(_level, _remoteLevel);
    public bool HasCredit => _outstanding.Count < (_draining ? 1 : 2);

    public void Reset()
    {
        // Keep the sequence monotonic across presenter changes. Ignore any old replies.
        _outstanding.Clear();
        _draining = false;
        _level = _remoteLevel = _stableSamples = 0;
        _stableTime = 0;
        _recoveryMs = 1800;
        _promotedAt = -1;
        StartWindow(-1);
    }

    public void ReplacePending()
    {
        _replaced++;
        // Ten captures superseded during one scheduling stall are one observation,
        // not ten independent signs of a slow link.
        if (!_lostSinceReceipt) _lossIntervals++;
        _lostSinceReceipt = true;
    }

    public long Begin(long now)
    {
        if (!HasCredit) throw new InvalidOperationException("屏幕发送窗口已满。");
        if (_window < 0) StartWindow(now);
        _outstanding.Enqueue((++_serial, now));
        return _serial;
    }

    public bool Complete(long sequence, long now, int relayLevel, bool hasFeedback, long pendingAge = 0)
    {
        // A reliable ordered stream returns one receipt per transmitted JPEG, including
        // frames superseded before rendering. A duplicate cannot open another send slot.
        if ((uint)relayLevel >= ScreenProfile.Levels.Count ||
            !_outstanding.TryPeek(out var next) || next.Sequence != sequence) return false;
        _outstanding.Dequeue();
        _remoteLevel = relayLevel;
        var duration = Math.Max(0, now - next.Started);
        var profile = ScreenProfile.Levels[Level];
        var interval = 1000d / profile.Fps;
        var capacity = hasFeedback ? 2 : 1;
        if (duration > capacity * interval) _late++;
        // Two JPEGs in flight normally hide round-trip latency. Once they take
        // several frame intervals and new captures are being dropped, stop
        // feeding the queue until it drains. Never interrupt an in-progress JPEG.
        // If the pending capture is nearly one frame old, opening the second slot
        // now would immediately put its successor behind it in the socket again.
        if (_draining && duration <= 2 * interval && pendingAge <= interval / 2) _draining = false;
        else if (hasFeedback && _lostSinceReceipt && duration > 3 * interval && _outstanding.Count != 0)
            _draining = true;
        _lostSinceReceipt = false;
        _totalTime += duration;
        _samples++;
        var elapsed = now - _window;
        if (elapsed < 450) return true;

        // A stable 55 ms RTT still sustains 30 fps with two slots. Require
        // repeated missed deadlines or independent losses, not just a high mean.
        var ratio = _totalTime / (_samples * interval);
        var losses = (double)_replaced / (_replaced + _samples);
        var congested = (_late >= 3 && _late * 2 >= _samples && ratio > capacity) ||
            (_lossIntervals >= 2 && losses >= 0.4) || (_lossIntervals >= 3 && losses >= 0.15);
        if (congested)
        {
            // A lower bitrate cannot dislodge an old large frame already in TCP.
            // Let it finish before submitting the most recent capture.
            if (hasFeedback && _outstanding.Count != 0) _draining = true;
            if (_promotedAt >= 0 && now - _promotedAt < 2000)
                _recoveryMs = Math.Min(7200, _recoveryMs * 2);
            _promotedAt = -1;
            int steps = ratio > 3 || losses > 0.5 ? 2 : 1;
            _level = Math.Min(ScreenProfile.Levels.Count - 1, Level + steps);
            _stableSamples = 0;
            _stableTime = 0;
        }
        else if (_level > 0 && ratio < (hasFeedback ? 1.75 : 0.65) && _lossIntervals <= 1)
        {
            // Probe a larger stream less often if its nominal bytes per second
            // would exceed observed headroom. RTT includes propagation, so still
            // allow a probe instead of permanently pinning a high-latency link.
            var nextProfile = ScreenProfile.Levels[_level - 1];
            var projected = ratio * nextProfile.MaxBytes * nextProfile.Fps / (profile.MaxBytes * profile.Fps);
            _stableTime += Math.Min(elapsed, 1000) / (projected > 1.1 ? 4 : 1);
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
        _lostSinceReceipt = false;
        _samples = _replaced = _lossIntervals = _late = 0;
        _totalTime = 0;
    }
}
