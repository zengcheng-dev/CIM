namespace CIM.Core;

internal sealed partial class MeetingLink
{
    // All state is per authenticated connection, under _screenLock. Only
    // negotiated unicast connections pay for the dependency queue.
    private HevcStream? _hevc;
    private bool _refreshScheduled;
    private long _nextRequest;

    internal void EnableHevc()
    {
        lock (_screenLock) _hevc ??= new();
    }

    internal bool AllowsHevc { get { lock (_screenLock) return _hevc is { Disabled: false }; } }

    internal void RefreshHevc(bool lostKey)
    {
        lock (_screenLock) _hevc?.Refresh(lostKey);
    }

    internal void RequestHevcRefresh()
    {
        lock (_screenLock)
            if (_hevc?.Invalidate() == true) Enqueue(new MeetingFrame(MeetingOp.HevcRefresh, self, []));
    }

    private void RefreshAfterLoss(long? sequence)
    {
        if (_hevc is not { Disabled: false } video) return;
        // Explicit viewer requests have no receipt sequence. If a second
        // discontinuity follows a successful key picture immediately, coalesce
        // it rather than leaving the receiver waiting for the periodic key.
        if (sequence == null)
        {
            long now = ScreenFlow.Now;
            if (now < _nextRequest)
            {
                video.Deferred = true;
                if (!_refreshScheduled)
                {
                    _refreshScheduled = true;
                    _ = ResumeRefreshAsync((int)(_nextRequest - now));
                }
                return;
            }
            video.Deferred = false;
            _nextRequest = now + 250;
        }
        if (!video.NeedsRefresh(sequence, _latest)) return;
        _latest = _signal = null;
        _budgetHeld = false;
    }

    private async Task ResumeRefreshAsync(int delay)
    {
        await Task.Delay(delay).ConfigureAwait(false);
        lock (_screenLock)
        {
            _refreshScheduled = false;
            if (IsConnected && _hevc is { Deferred: true }) RefreshAfterLoss(null);
        }
    }

    internal void RejectHevc(bool notify)
    {
        lock (_screenLock)
        {
            if (_hevc is not { Disabled: false }) return;
            _hevc.Disabled = true;
            while (_latest != null && ScreenHevc.IsPacket(_latest.Data)) _latest = _hevc.Next(ref _latestAt);
            if (_latest == null) _signal = null;
            _hevc.Reset();
            if (notify) Enqueue(new MeetingFrame(MeetingOp.HevcOff, self, []));
        }
    }

    private enum QueueChange { Schedule, Buffered, Discard }

    private sealed class HevcStream
    {
        // One picture awaiting dispatch plus four dependent pictures. In
        // particular, a P picture must never overwrite its queued key picture.
        private readonly Queue<(MeetingFrame Frame, long At)> _following = new(4);
        private readonly Chain _sending = new(), _receiving = new();
        private int _refresh;
        private bool _requested, _waiting;
        private ScreenProfile? _basis, _cached;
        private long _lastIndependent, _nextReceive;
        internal bool Disabled, Deferred;

        private sealed class Chain
        {
            private uint _expected;
            private int _width, _height;

            public bool Active => _width != 0;
            public void Break() => _width = 0;

            public bool Accept(int w, int h, uint seq, bool key)
            {
                if (!key && (_width != w || _height != h || seq != _expected)) return false;
                _width = w;
                _height = h;
                _expected = unchecked(seq + 1);
                return true;
            }
        }

        internal ScreenProfile Target(ScreenProfile basis)
        {
            if (Disabled) return basis;
            if (!ReferenceEquals(_basis, basis) || _cached?.HevcRefresh != _refresh)
            {
                _basis = basis;
                _cached = basis with { AllowHevc = true, HevcRefresh = _refresh };
            }
            return _cached;
        }

        internal void Reset()
        {
            _following.Clear();
            _sending.Break();
            _receiving.Break();
            Deferred = _waiting = _requested = false;
            _lastIndependent = _nextReceive = 0;
        }

        internal void Refresh(bool lostKey = false)
        {
            Deferred = false;
            _sending.Break();
            if (!_requested || lostKey) _refresh++;
            _requested = true;
        }

        internal QueueChange Offer(MeetingFrame frame, MeetingFrame? pending, long now)
        {
            if (!ScreenHevc.IsPacket(frame.Data))
            {
                _sending.Break();
                _requested = false;
                _following.Clear();
                // A fresh JPEG supersedes all older dependent video. Leave
                // a pending key picture in place if it hasn't been sent yet.
                if (pending == null || !ScreenHevc.IsKey(pending.Data)) return QueueChange.Schedule;
                _following.Enqueue((frame, now));
                return QueueChange.Buffered;
            }
            if (Disabled || !ScreenHevc.TryRead(frame.Data, out int w, out int h, out uint seq, out bool key))
                return QueueChange.Discard;
            if (!_sending.Accept(w, h, seq, key))
            {
                Refresh();
                return QueueChange.Discard;
            }
            if (key)
            {
                // A new independent image can replace a stale chain.
                _requested = false;
                _following.Clear();
                return QueueChange.Schedule;
            }
            if (pending == null) return QueueChange.Schedule;
            if (_following.Count == 4)
            {
                Refresh();
                return QueueChange.Discard;
            }
            _following.Enqueue((frame, now));
            return QueueChange.Buffered;
        }

        internal MeetingFrame? Next(ref long at)
        {
            if (!_following.TryDequeue(out var next)) return null;
            at = next.At;
            return next.Frame;
        }

        internal void Sent(long sequence, byte[] data)
        {
            if (ScreenHevc.IsPacket(data) && !ScreenHevc.IsKey(data)) return;
            _lastIndependent = sequence;
            Deferred = false;
        }

        internal bool NeedsRefresh(long? sequence, MeetingFrame? pending)
        {
            // Ignore a late receipt from a superseded dependency chain.
            if (Disabled || sequence < _lastIndependent || pending != null &&
                (!ScreenHevc.IsPacket(pending.Data) || ScreenHevc.IsKey(pending.Data))) return false;
            _following.Clear();
            Refresh();
            return true;
        }

        internal bool Invalidate(bool missingPacket = false)
        {
            // Independent key pictures use TLS. A UDP loss with no video
            // reference belongs to JPEG and needs no encoder refresh.
            if (missingPacket && !_receiving.Active) return false;
            _receiving.Break();
            if (Disabled || _waiting) return false;
            _waiting = true;
            return true;
        }

        internal void Jpeg()
        {
            _receiving.Break();
            _waiting = false;
        }

        internal bool Receive(int width, int height, uint sequence, bool key)
        {
            long now = ScreenFlow.Now * ScreenProfile.TargetFps;
            if (Disabled || _nextReceive > now + 11_000 || !_receiving.Accept(width, height, sequence, key)) return false;
            _nextReceive = Math.Max(now, _nextReceive) + 1000;
            _waiting = false;
            return true;
        }
    }
}
