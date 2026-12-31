using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LibVLCSharp.Shared;

namespace CIM.Desktop;

public partial class VideoPreviewWindow : Window
{
    public static bool IsSupported { get; } = OperatingSystem.IsWindows() &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64", "libvlc.dll"));
    public static bool IsVideoName(string name) => LocalVideo.IsVideoName(name);

    public static bool CanPreview(string path)
    {
        if (!IsSupported) return false;
        try { using var file = LocalVideo.Open(path); return true; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException) { return false; }
    }

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private VideoPlayer? _player;
    private WriteableBitmap? _frame;
    private long _opening, _seekDue;
    private int _posted;
    private bool _updating, _started, _paused, _closed;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly bool _shared;

    public VideoPreviewWindow() => InitializeComponent();

    public VideoPreviewWindow(string path) : this(path, null) { }

    internal VideoPreviewWindow(string path, Func<CancellationToken, Task<Stream>>? openShare,
        TimeSpan? startupTimeout = null) : this()
    {
        _shared = openShare != null;
        Title = Path.GetFileName(path) + (_shared ? " · 局域网共享 · CIM" : " · CIM");
        if (_shared) Loading.Text = "正在从共享设备读取视频…";
        Opened += async (_, _) =>
        {
            VideoPlayer player;
            try
            {
                var token = _lifetime.Token;
                // Bound the entire remote startup, including metadata seeks. Per-range
                // timeouts alone do not help if a slow peer answers one range at a time.
                if (_shared) _lifetime.CancelAfter(startupTimeout ?? TimeSpan.FromSeconds(20));
                player = await Task.Run(async () =>
                {
                    if (openShare == null) return new VideoPlayer(path);
                    var stream = await openShare(token).ConfigureAwait(false);
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        LocalVideo.Validate(stream, Path.GetExtension(path).ToLowerInvariant());
                        stream.Position = 0;
                        token.ThrowIfCancellationRequested();
                    }
                    catch { stream.Dispose(); throw; }
                    return new VideoPlayer(stream);
                }, token);
            }
            catch (Exception ex) { if (!_closed) Fail(ex); return; }
            if (_closed) { player.Dispose(); return; }
            Run(() =>
            {
                _player = player;
                player.FrameReady += PostFrame;
                // LibVLC state notifications run on a decoder thread. Never call back
                // into the engine until that notification has returned.
                player.StateChanged += () => Dispatcher.UIThread.Post(() => Run(Update));
                _opening = Environment.TickCount64;
                player.Play();
                _timer.Start();
            });
        };
        _timer.Tick += (_, _) => Run(Update);
        SeekBar.ValueChanged += (_, _) =>
        {
            if (_updating || !SeekBar.IsEnabled) return;
            _seekDue = Environment.TickCount64 + 75;
            ShowClock(SeekBar.Value);
        };
        Volume.ValueChanged += (_, _) => Run(() => _player?.SetVolume(Volume.Value));
        Closed += (_, _) => { _closed = true; ReleasePlayer(); _lifetime.Dispose(); };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
            else if (e.Key == Key.Space && ToggleButton.IsEnabled && !e.Handled)
            {
                e.Handled = true;
                Toggle(this, e);
            }
        };
    }

    private void PostFrame()
    {
        if (Interlocked.Exchange(ref _posted, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _posted, 0);
            Run(() =>
            {
                if (_player?.CopyLatest(ref _frame) != true) return;
                if (_shared && Loading.IsVisible) _lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
                Surface.Source = _frame;
                Surface.InvalidateVisual();
                Loading.IsVisible = false;
            });
        }, DispatcherPriority.Render);
    }

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception ex) { Fail(ex); }
    }

    private void Fail(Exception ex)
    {
        ReleasePlayer();
        Loading.IsVisible = SeekBar.IsEnabled = ToggleButton.IsEnabled = Volume.IsEnabled = false;
        Clock.Text = "无法播放";
        Error.Text = ex switch
        {
            InvalidDataException => ex.Message,
            _ when _shared && ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException
                => "无法读取共享视频。请确认对方仍在线、文件未变更且共享仍开启。",
            FileNotFoundException or DirectoryNotFoundException => "本地视频已移动或删除，请检查文件保存位置。",
            UnauthorizedAccessException => "没有权限读取本地视频，请检查文件访问权限。",
            DllNotFoundException or TypeInitializationException or VLCException => "内置播放器加载失败，请用完整的 CIM 安装包修复安装。",
            _ => "无法解码视频，请确认文件下载完整，或请对方重新发送。"
        };
        Error.IsVisible = true;
    }

    private void Update()
    {
        if (_player is not { } player) return;
        if (player.ReadFailed) throw new IOException();
        var state = player.State;
        if (state == VLCState.Error || (_frame == null &&
            (state == VLCState.Ended || Environment.TickCount64 - _opening > 12000))) throw new IOException();
        if (!_started && state == VLCState.Playing)
        {
            player.SetVolume(Volume.Value);
            _started = true;
        }
        bool ended = state == VLCState.Ended;
        ToggleButton.IsEnabled = state is VLCState.Playing or VLCState.Paused or VLCState.Ended;
        ToggleButton.Content = ended ? "重播" : _paused ? "播放" : "暂停";
        if (_seekDue != 0)
        {
            if (Environment.TickCount64 >= _seekDue) CommitSeek(player);
            return;
        }
        _updating = true;
        try
        {
            SeekBar.Maximum = Math.Max(1, player.Length / 1000d);
            SeekBar.IsEnabled = !ended && player.Length > 0 && player.Seekable;
            SeekBar.Value = ended ? SeekBar.Maximum : player.Time / 1000d;
        }
        finally { _updating = false; }
        ShowClock(SeekBar.Value);
    }

    private void CommitSeek(VideoPlayer player)
    {
        _seekDue = 0;
        player.Seek((long)(SeekBar.Value * 1000));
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
        // A paused seek can briefly report Playing while the decoder finds the next
        // frame. Apply the user's intended state rather than toggling that transient one.
        if (player.State == VLCState.Ended)
        {
            _paused = false;
            player.Play();
        }
        else player.SetPaused(_paused = !_paused);
    });

    private void ClosePreview(object? sender, RoutedEventArgs e) => Close();

    private void ReleasePlayer()
    {
        _timer.Stop();
        _lifetime.Cancel();
        if (_shared && _player != null)
            _ = Task.Run(_player.Dispose);
        else _player?.Dispose();
        _player = null;
        Surface.Source = null;
        _frame?.Dispose();
        _frame = null;
    }
}
