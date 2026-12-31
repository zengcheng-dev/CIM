using System.Runtime.InteropServices;

namespace CIM.Desktop;

// All calls, including shutdown, run on the owning window's STA thread.
internal sealed class MediaFoundationPlayer : IDisposable
{
    private readonly FileStream _file;
    private readonly bool _audioOnly;
    private IPlayer? _player;
    private bool _initialized;
    private IPlayer Player => _player ?? throw new ObjectDisposedException(nameof(MediaFoundationPlayer));

    internal MediaFoundationPlayer(string path, nint window)
        : this(OperatingSystem.IsWindows() && window != 0
            ? LocalVideo.Open(path) : throw new PlatformNotSupportedException(), window) { }

    // MFPlay needs no video window for audio. Take ownership of the verified local file,
    // including when creating the COM player fails.
    internal static MediaFoundationPlayer OpenAudio(FileStream validatedFile) => new(validatedFile, 0);

    private MediaFoundationPlayer(FileStream file, nint window)
    {
        _audioOnly = window == 0;
        _file = file;
        try
        {
            Marshal.ThrowExceptionForHR(CoInitializeEx(0, 2)); // COINIT_APARTMENTTHREADED
            _initialized = true;
            // Only pass the verified local file. MFPlay owns MFStartup/MFShutdown.
            // MFPlay accepts fully qualified Unicode paths. Escaping Chinese filenames into
            // a file URI can make the byte stream resolver look for a literal percent sign.
            Marshal.ThrowExceptionForHR(MFPCreateMediaPlayer(_file.Name,
                false, 0, 0, window, out _player));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public enum State { Empty, Stopped, Playing, Paused, Shutdown }
    public State PlaybackState { get { Player.GetState(out var state); return state; } }
    public TimeSpan Duration { get; private set; }
    public TimeSpan Position => Player.GetPosition(Guid.Empty, out var time) >= 0
        ? TimeSpan.FromTicks(Math.Clamp(time.Ticks, 0, Duration.Ticks)) : TimeSpan.Zero;

    public bool Prepare()
    {
        // Opening is asynchronous. Wait until the media item is queued before accessing its properties.
        if (PlaybackState == State.Empty || Player.GetDuration(Guid.Empty, out var duration) < 0) return false;
        if (duration.Ticks <= 0) throw new InvalidDataException("无法读取媒体时长。");
        Duration = TimeSpan.FromTicks(duration.Ticks);
        if (_audioOnly) return true;
        Player.SetAspectRatioMode(1); // MFVideoARMode_PreservePicture
        Player.SetBorderColor(0x001E1610);
        return true;
    }

    public void Play() => Player.Play();
    public void Pause() => Player.Pause();
    public void Refresh() => _ = Player.UpdateVideo();
    public bool SetVolume(double value) => Player.SetVolume((float)Math.Clamp(value, 0, 1)) >= 0;

    public void Seek(TimeSpan position)
    {
        // MFP_POSITIONTYPE_100NS is GUID_NULL. Both MF and TimeSpan use 100 ns units.
        var time = new PropVariant { Type = 20, Ticks = Math.Clamp(position.Ticks, 0, Duration.Ticks - 1) };
        Player.SetPosition(Guid.Empty, time);
    }

    public void Dispose()
    {
        try
        {
            if (_player is { } player && OperatingSystem.IsWindows())
            {
                _player = null;
                try { _ = player.Shutdown(); }
                finally { Marshal.FinalReleaseComObject(player); }
            }
        }
        finally
        {
            if (_initialized) CoUninitialize();
            _initialized = false;
            _file.Dispose();
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void CoUninitialize();
    [DllImport("mfplay.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MFPCreateMediaPlayer(string url, [MarshalAs(UnmanagedType.Bool)] bool play,
        uint options, nint callback, nint window, [MarshalAs(UnmanagedType.Interface)] out IPlayer player);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public long Ticks;
    }

    // IMFPMediaPlayer, in Windows SDK mfplay.h vtable order. Unused pointer arguments are opaque.
    [ComImport, Guid("A714590A-58AF-430A-85BF-44F5EC838D85"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPlayer
    {
        void Play();
        void Pause();
        void Stop();
        [PreserveSig] int FrameStep();
        void SetPosition(in Guid type, in PropVariant time);
        [PreserveSig] int GetPosition(in Guid type, out PropVariant value);
        [PreserveSig] int GetDuration(in Guid type, out PropVariant value);
        void SetRate(float rate);
        void GetRate(out float rate);
        void GetSupportedRates(int forward, out float slow, out float fast);
        void GetState(out State state);
        void CreateMediaItemFromURL(nint url, int sync, nuint data, nint item);
        void CreateMediaItemFromObject(nint source, int sync, nuint data, nint item);
        void SetMediaItem(nint item);
        void ClearMediaItem();
        void GetMediaItem(nint item);
        void GetVolume(out float value);
        [PreserveSig] int SetVolume(float value);
        void GetBalance(out float value);
        void SetBalance(float value);
        void GetMute(out int mute);
        void SetMute(int mute);
        void GetNativeVideoSize(nint size, nint aspect);
        void GetIdealVideoSize(nint min, nint max);
        void SetVideoSourceRect(nint rect);
        void GetVideoSourceRect(nint rect);
        [PreserveSig] int SetAspectRatioMode(uint mode);
        void GetAspectRatioMode(out uint mode);
        void GetVideoWindow(out nint window);
        [PreserveSig] int UpdateVideo();
        [PreserveSig] int SetBorderColor(uint color);
        void GetBorderColor(out uint color);
        void InsertEffect(nint effect, int optional);
        void RemoveEffect(nint effect);
        void RemoveAllEffects();
        [PreserveSig] int Shutdown();
    }
}
