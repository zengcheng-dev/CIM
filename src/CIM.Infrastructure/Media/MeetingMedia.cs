using System.Diagnostics;
using System.Runtime.InteropServices;
using CIM.Core;
using Microsoft.Win32.SafeHandles;
using NAudio.Wave;

namespace CIM.Infrastructure;

/// <summary>One attended meeting. No input is opened until the corresponding local start action.</summary>
public sealed class MeetingMedia : IDisposable
{
    private readonly Lock _gate = new();
    private CancellationTokenSource? _screen;
    private ScreenProfile? _activeProfile;
    internal string ActiveCodec { get; private set; } = "";
    private WaveInEvent? _microphone;
    private WaveOutEvent? _speaker;
    private VoiceMixer? _mixer;
    private long _retryAfter;
    private bool _disposed;

    public static bool CanShare => OperatingSystem.IsWindows();
    public static bool CanTalk => OperatingSystem.IsWindows();
    public bool IsSharing { get { lock (_gate) return _screen != null; } }
    public ScreenProfile? ActiveScreenProfile { get { lock (_gate) return _activeProfile; } }
    public bool IsTalking { get { lock (_gate) return _microphone != null; } }
    public event Action<byte[]>? FrameCaptured;
    public event Action<byte[]>? MicrophoneCaptured;
    public event Action<string>? Warning;

    public void StartScreen(Func<ScreenProfile>? selectProfile = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!CanShare) throw new InvalidOperationException("当前系统暂不支持发起屏幕共享。");
            if (_screen != null) return;
            var session = _screen = new CancellationTokenSource();
            _ = Task.Factory.StartNew(() => CaptureLoop(session, selectProfile), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    private void CaptureLoop(CancellationTokenSource session, Func<ScreenProfile>? selectProfile)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            using var frames = new ScreenFrames();
            frames.Run(frames.Capture, selectProfile, (profile, frame) =>
            {
                lock (_gate)
                {
                    if (!OperatingSystem.IsWindows() || _screen != session) return;
                    _activeProfile = profile;
                    ActiveCodec = frames.Codec switch
                    {
                        "hevc_amf" => "H.265 · AMD AMF 硬编",
                        "hevc_nvenc" => "H.265 · NVIDIA NVENC 硬编",
                        "hevc_qsv" => "H.265 · Intel QSV 硬编",
                        _ => "JPEG"
                    };
                    FrameCaptured?.Invoke(frame);
                }
            }, session.Token);
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (_screen != session) return;
                _screen = null;
                _activeProfile = null;
            }
            Warning?.Invoke("屏幕共享已停止。" + ex.Message);
        }
        finally { lock (_gate) session.Dispose(); }
    }

    public void StopScreen()
    {
        lock (_gate)
        {
            var session = _screen;
            _screen = null;
            _activeProfile = null;
            session?.Cancel();
        }
    }

    public void StartMicrophone()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!CanTalk) throw new InvalidOperationException("当前系统暂不支持麦克风。");
            if (_microphone != null) return;
            if (WaveInEvent.DeviceCount == 0) throw new InvalidOperationException("未检测到麦克风。");
            var input = new WaveInEvent
            {
                DeviceNumber = -1, WaveFormat = new WaveFormat(VoiceMixer.Rate, 16, 1),
                BufferMilliseconds = 40, NumberOfBuffers = 3
            };
            input.DataAvailable += OnAudio;
            input.RecordingStopped += OnInputStopped;
            _microphone = input;
            try { input.StartRecording(); }
            catch (Exception ex)
            {
                _microphone = null;
                input.Dispose();
                throw new InvalidOperationException("无法打开麦克风，请检查设备和系统权限。" + ex.Message, ex);
            }
        }
    }

    private void OnAudio(object? sender, WaveInEventArgs args)
    {
        lock (_gate)
        {
            if (_microphone == sender && args.BytesRecorded > 0)
                MicrophoneCaptured?.Invoke(args.Buffer.AsSpan(0, args.BytesRecorded).ToArray());
        }
    }

    private void OnInputStopped(object? sender, StoppedEventArgs e)
    {
        var input = (WaveInEvent)sender!;
        bool unexpected;
        lock (_gate)
        {
            unexpected = _microphone == input;
            if (unexpected) _microphone = null;
        }
        input.Dispose();
        if (unexpected) Warning?.Invoke("麦克风已停止，请检查设备。" + e.Exception?.Message);
    }

    public void StopMicrophone()
    {
        lock (_gate)
        {
            var input = _microphone;
            _microphone = null;
            // RecordingStopped releases the device after its last callback.
            try { input?.StopRecording(); }
            catch (NAudio.MmException ex) { Warning?.Invoke("关闭麦克风时设备异常。" + ex.Message); }
        }
    }

    public void Play(string senderId, byte[] pcm)
    {
        if (!CanTalk || pcm.Length is 0 or > 8192 || (pcm.Length & 1) != 0) return;
        lock (_gate)
        {
            if (_disposed || Environment.TickCount64 < _retryAfter) return;
            if (_mixer != null)
            {
                _mixer.Add(senderId, pcm);
                return;
            }

            var player = new WaveOutEvent { DesiredLatency = 80, NumberOfBuffers = 3 };
            try
            {
                var mixer = new VoiceMixer();
                mixer.Add(senderId, pcm);
                player.Init(mixer);
                player.PlaybackStopped += OnOutputStopped;
                _speaker = player;
                _mixer = mixer;
                player.Play();
            }
            catch (Exception ex)
            {
                _speaker = null;
                _mixer = null;
                _retryAfter = Environment.TickCount64 + 10_000;
                player.Dispose();
                Warning?.Invoke("无法播放会议语音，请检查音频输出。" + ex.Message);
            }
        }
    }

    private void OnOutputStopped(object? sender, StoppedEventArgs e)
    {
        var output = (WaveOutEvent)sender!;
        bool unexpected;
        lock (_gate)
        {
            unexpected = _speaker == output;
            if (unexpected)
            {
                _speaker = null;
                _mixer = null;
                _retryAfter = Environment.TickCount64 + 10_000;
            }
        }
        output.Dispose();
        if (unexpected) Warning?.Invoke("会议语音播放中断，请检查音频输出。" + e.Exception?.Message);
    }

    public void DisablePlayback()
    {
        lock (_gate)
        {
            var output = _speaker;
            _speaker = null;
            _mixer = null;
            _retryAfter = 0;
            try { output?.Stop(); }
            catch (NAudio.MmException ex) { Warning?.Invoke("关闭扬声器时设备异常。" + ex.Message); }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopScreen();
            StopMicrophone();
            DisablePlayback();
        }
    }
}

// Local load may reduce JPEG quality, never capture cadence or resolution.
internal sealed class CaptureLoad
{
    private int _cpuLevel, _busy, _cool, _lastLevel = -1;

    internal ScreenProfile Select(ScreenProfile ceiling) =>
        _cpuLevel <= ceiling.Level ? ceiling : ScreenProfile.AtLevel(_cpuLevel, ceiling.PreferDetail);

    internal void Observe(ScreenProfile profile, TimeSpan work)
    {
        int level = profile.Level;
        if (_lastLevel != level)
        {
            _lastLevel = level;
            _busy = _cool = 0;
        }
        var fraction = work.TotalSeconds * profile.Fps;
        _busy = fraction > 0.94 ? _busy + 1 : Math.Max(0, _busy - 1);
        // Require sustained headroom, but do not restart a four-second
        // recovery on every occasional expensive capture or scheduler pause.
        _cool = fraction < 0.62 ? _cool + 1 : Math.Max(0, _cool - (fraction > 0.94 ? 4 : 1));
        if (_busy >= Math.Max(3, profile.Fps / 4))
        {
            // Dropping below the third step saves little encoding time on large
            // displays, but makes desktop text unreadable even on a fast link.
            _cpuLevel = Math.Min(_cpuLevel + 1, 2);
            _busy = _cool = 0;
        }
        else if (_cool >= profile.Fps * 4)
        {
            _cpuLevel = Math.Max(0, _cpuLevel - 1);
            _cool = 0;
        }
    }
}

// A private waitable timer avoids a process-wide change to the Windows system timer resolution.
internal sealed class ScreenPacer : WaitHandle
{
    private readonly CancellationToken _token;
    private readonly WaitHandle[] _waits;

    internal ScreenPacer(CancellationToken token)
    {
        _token = token;
        SafeWaitHandle = CreateWaitableTimerExW(0, 0, 2, 0x100002); // High resolution, synchronize + modify
        _waits = [token.WaitHandle, this];
    }

    internal bool TryArm(double delayMs)
    {
        long due = -Math.Max(1, (long)(delayMs * TimeSpan.TicksPerMillisecond));
        return !SafeWaitHandle.IsInvalid && SetWaitableTimer(SafeWaitHandle, ref due, 0, 0, 0, false);
    }

    internal void WaitUntil(long timestamp)
    {
        while (true)
        {
            _token.ThrowIfCancellationRequested();
            var remaining = timestamp - Stopwatch.GetTimestamp();
            if (remaining <= 0) return;
            long due = -Math.Max(1, remaining * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
            if (!SafeWaitHandle.IsInvalid && SetWaitableTimer(SafeWaitHandle, ref due, 0, 0, 0, false))
                WaitAny(_waits);
            else // Systems without high-resolution timers still honor cancellation.
                _token.WaitHandle.WaitOne((int)Math.Ceiling(remaining * 1000d / Stopwatch.Frequency));
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, nint callback, nint arg, bool resume);
}
