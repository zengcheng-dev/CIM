using System.Diagnostics;
using System.Runtime.Versioning;
using CIM.Core;
using SkiaSharp;

namespace CIM.Infrastructure;

// A small change needs neither a GPU session nor a full desktop video stream.
// Stay in video through short pauses. The first still after motion always
// rebuilds the entire JPEG so its strips can never refer to a pre-video image.
[SupportedOSPlatform("windows")]
internal sealed class ScreenMotion : IDisposable
{
    private Task<HevcEncoder?>? _opening;
    private HevcEncoder? _encoder;
    private (int Width, int Height) _size;
    private int _largeChanges, _empty, _refresh, _recoveries;
    private long _lastLarge, _lastChange, _lastKey, _recoveryStart;
    private uint _sequence;
    private int _timed, _discard, _rate, _candidate;
    private bool _keySubmitted;
    private long _candidateSince, _openedAt;
    private long _work;
    private bool _failed, _running, _needKey = true;
    internal string? Name => _running ? _encoder?.Name : null;
    internal bool Active => _running;

    internal static bool Suitable(ScreenProfile profile, int width, int height) =>
        profile.AllowHevc && width >= 640 && height >= 360 && ((width | height) & 1) == 0 &&
        profile.SizeFor(width, height) == (width, height);

    internal static int Bitrate(int width, int height, ScreenProfile profile)
    {
        // Reserve room for intra frames and packet overhead. The transport
        // enforces its own hard sustained and per-frame budgets independently.
        var normal = Math.Clamp(width * height * 10, 5_000_000, 48_000_000);
        return Math.Min(profile.MotionBytesPerSecond * 6, (int)((long)normal * (100 - profile.Level * 10) / 100));
    }

    // true with no packet means a short encoder pipeline delay. Never splice
    // a JPEG into the middle of a reference chain to fill such a gap.
    internal bool TryEncode(SKPixmap source, ScreenProfile network, ScreenBand change, long now, out byte[]? packet)
    {
        packet = null;
        if (_size != (source.Width, source.Height))
        {
            Dispose();
            _size = (source.Width, source.Height);
            _failed = false;
        }
        if (_failed || !Suitable(network, source.Width, source.Height) || !ScreenCodecs.Available)
        {
            if (_encoder != null || _opening != null) Dispose();
            return false;
        }
        if (change != default) _lastChange = now;
        if (change.Bottom - change.Top > source.Height / 3)
        {
            _largeChanges = now - _lastLarge > ScreenFrames.SettleMs ? 1 : Math.Min(3, _largeChanges + 1);
            _lastLarge = now;
        }
        if (now - _lastLarge >= 280 || now - _lastChange >= ScreenFrames.SettleMs)
        {
            _largeChanges = 0;
            _running = false;
            RequireKey();
            if (now - _lastLarge > 10_000) Dispose();
            return false;
        }
        if (_largeChanges < 3 && !_running) return false;

        try
        {
            int width = source.Width, height = source.Height;
            int rate = Bitrate(width, height, network);
            if (_encoder != null && NeedsNewRate(rate, now))
            {
                // Some devices only support changing the rate on a new session.
                // Keep the JPEG path live while the replacement starts.
                Dispose();
                _largeChanges = 3;
            }
            if (_encoder == null)
            {
                if (_opening == null)
                {
                    _rate = rate;
                    _opening = Task.Run(() => HevcEncoder.TryCreate(width, height, rate));
                }
                if (!_opening.IsCompleted) return false;
                _encoder = _opening.GetAwaiter().GetResult();
                _opening = null;
                if (_encoder == null) return Disable();
                _openedAt = now;
                _candidate = 0;
                _refresh = network.HevcRefresh;
            }

            if (_refresh != network.HevcRefresh)
            {
                _refresh = network.HevcRefresh;
                if (now - _recoveryStart > 2_000) { _recoveryStart = now; _recoveries = 0; }
                // A path that repeatedly loses references works better with
                // independently decodable JPEGs than continuous IDR requests.
                if (++_recoveries > 6) return Disable();
                RequireKey();
            }
            bool force = !_keySubmitted && (_needKey || now - _lastKey >= 1200);
            if (_running && change == default && !_needKey && _encoder.Pending == 0)
                return true;
            if (force) _keySubmitted = true;
            long start = Stopwatch.GetTimestamp();
            var data = _encoder.Encode(source, force, out var key);
            if (data != null && _discard > 0)
            {
                _discard--;
                data = null;
            }
            // Drivers sometimes expose an encoder that cannot sustain this
            // display's resolution. Ignore startup and IDR spikes. Do not let
            // persistent GPU stalls starve the capture clock.
            if (data != null && !key)
            {
                _work += Stopwatch.GetTimestamp() - start;
                if (++_timed == ScreenProfile.TargetFps)
                {
                    if (Stopwatch.GetElapsedTime(0, _work).TotalSeconds > 1.5) return Disable();
                    _timed = 0;
                    _work = 0;
                }
            }
            if (data == null || (_needKey && !key))
            {
                if (++_empty > 8) return Disable();
                _running = true;
                return true;
            }
            _empty = 0;
            if (key)
            {
                _lastKey = now;
                _keySubmitted = _needKey = false;
            }
            packet = ScreenHevc.Pack(data, source.Width, source.Height, ++_sequence, key);
            _running = true;
            return true;
        }
        catch (Exception) { return Disable(); }
    }

    private void RequireKey()
    {
        _needKey = true;
        _keySubmitted = false;
        _empty = 0;
        // The encoder has no B frames. Any pictures already submitted at
        // this boundary predate the current refresh (even if one is an IDR).
        _discard = _encoder?.Pending ?? 0;
    }

    private bool NeedsNewRate(int rate, long now)
    {
        if (_candidate != rate)
        {
            _candidate = rate;
            _candidateSince = now;
        }
        // Don't reopen the GPU for a single feedback sample or minor changes.
        return Math.Abs(rate - _rate) >= _rate / 5 && now - _openedAt >= 5000 &&
            now - _candidateSince >= (rate < _rate ? 1000 : 3000);
    }

    private bool Disable()
    {
        _failed = true;
        Dispose();
        return false;
    }

    public void Dispose()
    {
        if (_opening is { } pending)
        {
            _opening = null;
            _ = pending.ContinueWith(result =>
            {
                if (result.IsCompletedSuccessfully) result.Result?.Dispose();
                else _ = result.Exception;
            }, TaskScheduler.Default);
        }
        _encoder?.Dispose();
        _encoder = null;
        _running = false;
        RequireKey();
        _work = 0;
        _timed = _empty = _largeChanges = _recoveries = 0;
    }
}
