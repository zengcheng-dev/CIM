using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;

namespace CIM.Desktop;

public sealed class VideoSurface : NativeControlHost
{
    internal nint WindowHandle { get; private set; }
    internal event Action? Destroying;

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var child = base.CreateNativeControlCore(parent);
        if (child.HandleDescriptor == "HWND") WindowHandle = child.Handle;
        return child;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        Destroying?.Invoke();
        WindowHandle = 0;
        base.DestroyNativeControlCore(control);
    }
}

public partial class VideoPreviewWindow : Window
{
    public static bool IsSupported { get; } = OperatingSystem.IsWindows() &&
        File.Exists(Path.Combine(Environment.SystemDirectory, "mfplay.dll"));
    public static bool IsVideoName(string name) => LocalVideo.IsVideoName(name);

    public static bool CanPreview(string path)
    {
        if (!IsSupported) return false;
        try { using var file = LocalVideo.Open(path); return true; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException) { return false; }
    }

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(125) };
    private MediaFoundationPlayer? _player;
    private long _opening, _seekDue;
    private bool _updating, _playing, _ended;

    public VideoPreviewWindow() => InitializeComponent();

    public VideoPreviewWindow(string path) : this()
    {
        Title = Path.GetFileName(path) + " · CIM";
        Opened += (_, _) => Run(() =>
        {
            _player = new MediaFoundationPlayer(path, Surface.WindowHandle);
            _opening = Environment.TickCount64;
            _timer.Start();
        });
        _timer.Tick += (_, _) => Run(Update);
        SeekBar.ValueChanged += (_, _) =>
        {
            if (_updating || !SeekBar.IsEnabled) return;
            _seekDue = Environment.TickCount64 + 75;
            ShowClock(SeekBar.Value);
        };
        Volume.ValueChanged += (_, _) => Run(() =>
        {
            if (_player != null) Volume.IsEnabled = _player.SetVolume(Volume.Value);
        });
        Surface.SizeChanged += (_, _) => Run(() => _player?.Refresh());
        Surface.Destroying += ReleasePlayer;
        Closed += (_, _) => ReleasePlayer();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        };
    }

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            ReleasePlayer();
            Surface.IsVisible = SeekBar.IsEnabled = ToggleButton.IsEnabled = Volume.IsEnabled = false;
            Clock.Text = "无法播放";
            Error.Text = ex is InvalidDataException ? ex.Message :
                "无法预览视频，请检查本机文件是否完整，以及 Windows 是否支持该视频编码。";
            Error.IsVisible = true;
        }
    }

    private void Update()
    {
        if (_player is not { } player) return;
        if (player.Duration == TimeSpan.Zero)
        {
            if (!player.Prepare())
            {
                if (Environment.TickCount64 - _opening > 8_000) throw new TimeoutException();
                return;
            }
            // A silent video remains playable even if the system exposes no volume control.
            Volume.IsEnabled = player.SetVolume(Volume.Value);
            SeekBar.Maximum = player.Duration.TotalSeconds;
            ToggleButton.IsEnabled = SeekBar.IsEnabled = true;
            // The user already pressed the play button on the video cover.
            player.Play();
        }
        if (_seekDue != 0)
        {
            // A drag can emit hundreds of changes. Seek once the pointer settles.
            if (Environment.TickCount64 >= _seekDue) CommitSeek(player);
            return;
        }
        var state = player.PlaybackState;
        if (_playing && state == MediaFoundationPlayer.State.Stopped) _ended = true;
        _playing = state == MediaFoundationPlayer.State.Playing;
        if (_playing) _ended = false;
        else player.Refresh();
        ToggleButton.Content = _playing ? "暂停" : _ended ? "重播" : "播放";
        _updating = true;
        try { SeekBar.Value = _ended ? SeekBar.Maximum : player.Position.TotalSeconds; }
        finally { _updating = false; }
        ShowClock(SeekBar.Value);
    }

    private void CommitSeek(MediaFoundationPlayer player)
    {
        _seekDue = 0;
        _ended = false;
        player.Seek(TimeSpan.FromSeconds(SeekBar.Value));
    }

    private void ShowClock(double position)
    {
        var format = SeekBar.Maximum >= 3600 ? @"hh\:mm\:ss" : @"mm\:ss";
        Clock.Text = TimeSpan.FromSeconds(position).ToString(format) + " / " +
            TimeSpan.FromSeconds(SeekBar.Maximum).ToString(format);
    }

    private void Toggle(object? sender, RoutedEventArgs e) => Run(() =>
    {
        if (_player is not { } player) return;
        if (_seekDue != 0) CommitSeek(player);
        if (player.PlaybackState == MediaFoundationPlayer.State.Playing) player.Pause();
        else
        {
            if (_ended) player.Seek(TimeSpan.Zero);
            player.Play();
        }
    });

    private void ClosePreview(object? sender, RoutedEventArgs e) => Close();

    private void ReleasePlayer()
    {
        _timer.Stop();
        var player = _player;
        _player = null;
        player?.Dispose();
    }
}
