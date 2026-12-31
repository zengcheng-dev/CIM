using System.Runtime.InteropServices;
using System.Text.Json;

namespace CIM.Desktop;

// The dispatcher owns this state. A burst across several rooms gets one sound, never a backlog.
internal sealed class NotificationSound
{
    private readonly string _path;
    private readonly Action? _play;
    private readonly TimeProvider _clock;
    private long? _last;
    public bool Enabled { get; private set; } = true;

    public NotificationSound(string profile, Action? play, TimeProvider clock)
    {
        _path = Path.Combine(profile, "message-sound.json");
        _play = play;
        _clock = clock;
        try
        {
            if (File.Exists(_path)) Enabled = JsonSerializer.Deserialize<bool>(File.ReadAllBytes(_path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
    }

    public void SetEnabled(bool enabled)
    {
        if (Enabled == enabled) return;
        var pending = _path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            File.WriteAllBytes(pending, JsonSerializer.SerializeToUtf8Bytes(enabled));
            File.Move(pending, _path, overwrite: true);
            Enabled = enabled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(pending); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            throw new InvalidOperationException("未能保存新消息提示音设置，请检查本机资料目录的写入权限。", ex);
        }
    }

    public void Notify()
    {
        if (!Enabled || _play == null) return;
        var now = _clock.GetTimestamp();
        if (_last is long previous && _clock.GetElapsedTime(previous, now) < TimeSpan.FromSeconds(1)) return;
        _last = now;
        try { _play(); }
        catch (Exception ex)
        {
            // Missing sound support must not interrupt delivery or opening a direct message.
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
    }

    internal static void PlaySystemSound()
    {
        if (OperatingSystem.IsWindows()) MessageBeep(0x40); // MB_ICONINFORMATION
        else if (OperatingSystem.IsMacOS()) NSBeep();
        else if (OperatingSystem.IsLinux())
        {
            var display = XOpenDisplay(0);
            if (display == 0) return;
            try { XBell(display, 0); } // Zero adjustment uses the user's bell volume.
            finally { XCloseDisplay(display); }
        }
    }

    [DllImport("user32.dll")] private static extern bool MessageBeep(uint type);
    [DllImport("/System/Library/Frameworks/AppKit.framework/AppKit")] private static extern void NSBeep();
    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint name);
    [DllImport("libX11.so.6")] private static extern int XBell(nint display, int percent);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint display);
}
