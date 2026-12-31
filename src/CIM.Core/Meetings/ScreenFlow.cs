using System.Diagnostics;

namespace CIM.Core;

// One instance per direction of a TLS connection. MeetingLink serializes calls under
// its screen lock. Timings are measured locally, so no shared clock is required.
internal sealed class ScreenFlow
{
    internal const int MaxSlots = 4;
    private readonly Queue<(long Sequence, long Started)> _outstanding = new(MaxSlots);
    private long _serial;
    private int _level, _remoteLevel;
    private int _replaced, _lossIntervals, _late, _samples, _stableSamples;
    private bool _lostSinceReceipt, _draining;
    private long _window = -1, _totalTime, _stableTime, _promotedAt = -1;
    private int _recoveryMs = 1800;
    private int _slots = 2;
    private long _previousReceipt = -1, _lastQuick = -1000, _retryHighRate, _probeAt;
    private int _fastReplies, _headroom;
    public bool HighRate { get; private set; }

    public static long Now => (long)(Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency));
    public int Level => Math.Max(_level, _remoteLevel);
    public bool HasCredit => _outstanding.Count < (_draining ? 1 : _slots);

    public void Reset()
    {
        // Keep the sequence monotonic across presenter changes. Ignore any old replies.
        _outstanding.Clear();
        _slots = 2;
        _draining = false;
        _level = _remoteLevel = _stableSamples = 0;
        _stableTime = 0;
        _recoveryMs = 1800;
        _promotedAt = -1;
        _previousReceipt = -1;
        _lastQuick = -1000;
        _probeAt = _retryHighRate = _headroom = 0;
        HighRate = false;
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

    public bool Complete(long sequence, long now, int relayLevel, bool hasFeedback, long pendingAge = 0,
        bool missing = false)
    {
        // A reliable ordered stream returns one receipt per transmitted picture, including
        // frames superseded before rendering. A duplicate cannot open another send slot.
        if ((uint)relayLevel >= ScreenProfile.Levels.Count ||
            !_outstanding.TryPeek(out var next) || next.Sequence != sequence) return false;
        _outstanding.Dequeue();
        _remoteLevel = relayLevel;
        var duration = Math.Max(0, now - next.Started);
        var profile = ScreenProfile.Levels[Level];
        var interval = 1000d / profile.Fps;
        var capacity = hasFeedback ? MaxSlots : 1;
        // A long round trip does not imply a slow link. Ordered receipts
        // arriving one frame apart show that pictures are still flowing.
        var gap = now - _previousReceipt;
        bool quickPair = hasFeedback && _previousReceipt >= 0 && gap <= interval * 1.1;
        if (quickPair) { _fastReplies++; _lastQuick = now; }
        _previousReceipt = now;
        if (duration > capacity * interval) _late++;
        // A 55 ms return trip needs four slots at 60 Hz. Start with two and
        // expand only when receipts show that the extra pipeline is useful.
        if (hasFeedback && duration <= MaxSlots * interval)
            _slots = Math.Max(_slots, (int)Math.Ceiling(duration / interval));
        else if (quickPair) _slots = MaxSlots;
        // While draining, let a fresh frame arrive before reopening the pipeline.
        if (_draining && duration <= MaxSlots * interval && pendingAge <= interval / 2) _draining = false;
        else if (_draining && now >= _probeAt && duration <= 150 && _outstanding.Count == 0)
        {
            // With just one slot we cannot observe a fast pair again. Probe
            // with two after the old backlog is gone, even on a long return path.
            _draining = false;
            _slots = 2;
        }
        else if (hasFeedback && _lostSinceReceipt && duration > MaxSlots * interval &&
            _outstanding.Count != 0 && now - _lastQuick >= 180 && (_samples >= 1 || duration > 150))
            Drain(now);
        _lostSinceReceipt = false;
        _totalTime += duration;
        _samples++;
        if (hasFeedback) ObserveHeadroom(now, duration, missing);
        // A settled desktop refreshes only once a second. Release the motion
        // penalty on an idle link instead of displaying blurred text for minutes.
        if (_level > 0 && hasFeedback && !missing && gap >= 800 && duration < 150 &&
            _outstanding.Count == 0 && pendingAge == 0 && _replaced == 0)
        {
            _level = _stableSamples = 0;
            _stableTime = 0;
            _draining = false;
            _slots = 2;
            StartWindow(now);
            return true;
        }
        var elapsed = now - _window;
        if (elapsed < 450) return true;

        // Require repeated missed deadlines or independent losses.
        var ratio = _totalTime / (_samples * interval);
        var losses = (double)_replaced / (_replaced + _samples);
        bool limitedByRtt = hasFeedback && _fastReplies >= 2 && _fastReplies * 4 >= _samples &&
            ratio > MaxSlots - 1 && ratio < 2 * MaxSlots;
        var congested = !limitedByRtt && ((_late >= 3 && _late * 2 >= _samples && ratio > capacity) ||
            (_lossIntervals >= 2 && losses >= 0.4) || (_lossIntervals >= 3 && losses >= 0.15));
        if (congested)
        {
            // A lower bitrate cannot dislodge an old large frame already in TCP.
            // Let it finish before submitting the most recent capture.
            if (hasFeedback && _outstanding.Count != 0) Drain(now);
            if (_promotedAt >= 0 && now - _promotedAt < 2000)
                _recoveryMs = Math.Min(7200, _recoveryMs * 2);
            _promotedAt = -1;
            int steps = ratio > 5 || losses > 0.5 ? 2 : 1;
            _level = Math.Min(ScreenProfile.Levels.Count - 1, Level + steps);
            BackOff(now);
            _stableSamples = 0;
            _stableTime = 0;
        }
        else if (_level > 0 && ((limitedByRtt && _lossIntervals <= 1) ||
            (ratio < (hasFeedback ? MaxSlots - 0.5 : 0.65) && _lossIntervals <= 1)))
        {
            // Probe a larger stream less often if its nominal bytes per second
            // would exceed observed headroom. RTT includes propagation, so still
            // allow a probe instead of permanently pinning a high-latency link.
            var nextProfile = ScreenProfile.Levels[_level - 1];
            var projected = ratio * nextProfile.MaxBytes / profile.MaxBytes;
            _stableTime += Math.Min(elapsed, 1000) / (projected > 1.1 && !limitedByRtt ? 4 : 1);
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

    private void Drain(long now)
    {
        if (!_draining) _probeAt = now + 900;
        _draining = true;
    }

    private void ObserveHeadroom(long now, long duration, bool missing)
    {
        if (missing || _draining || Level > 0 || duration >= 50) { BackOff(now); return; }
        if (now < _retryHighRate) return;
        _headroom = Math.Clamp(_headroom + (duration <= 16 ? 1 : -3), 0, 24);
        if (_headroom == 24) HighRate = true;
        else if (HighRate && _headroom <= 6) BackOff(now);
    }

    private void BackOff(long now)
    {
        HighRate = false;
        _headroom = 0;
        _retryHighRate = now + 5000;
    }

    private void StartWindow(long now)
    {
        _window = now;
        _lostSinceReceipt = false;
        _samples = _replaced = _lossIntervals = _late = _fastReplies = 0;
        _totalTime = 0;
    }
}
