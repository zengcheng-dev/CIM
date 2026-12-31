namespace CIM.Desktop;

// Per presenter, count actual frame changes in the last second. A retransmitted
// still image is a keepalive. It must not inflate a stationary desktop's FPS.
internal sealed class ScreenFrameRate
{
    private readonly long[] _times = new long[96];
    private int _end, _count;

    public void Record(long now)
    {
        lock (_times)
        {
            _times[_end] = now;
            _end = (_end + 1) % _times.Length;
            if (_count < _times.Length) _count++;
        }
    }

    public int Read(long now)
    {
        lock (_times)
        {
            while (_count > 0 && now - _times[(_end - _count + _times.Length) % _times.Length] >= 1000)
                _count--;
            return _count;
        }
    }

    public void Clear()
    {
        lock (_times) _count = 0;
    }
}
