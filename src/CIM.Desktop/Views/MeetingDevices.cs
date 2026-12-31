using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CIM.Infrastructure;

namespace CIM.Desktop;

public partial class MeetingWindow
{
    private long _requestedUntil;
    internal bool IsPresenting => _requestedUntil != 0 || _media.IsSharing;
    internal event Action? SharingRequested;
    private Window? _sharingBar;
    private volatile bool _audioEnabled = MeetingMedia.CanTalk;
    private Bitmap? _image;

    private sealed class ScreenPicture(byte[] jpeg)
    {
        public readonly byte[] Jpeg = jpeg;
        public volatile bool Displayed;
    }

    private sealed class ScreenFeed(string sender)
    {
        public string Sender { get; } = sender;
        public volatile ScreenPicture? Latest;
        public volatile bool Repeated;
        public long LastArrival;
    }

    private readonly Lock _feedLock = new();
    private volatile ScreenFeed? _incoming;
    private ScreenFeed? _displayFeed;
    private volatile bool _watching;
    private long _sampleStart;
    private int _framesShown;
    private readonly Channel<ScreenFeed> _pictures =
        Channel.CreateBounded<ScreenFeed>(new BoundedChannelOptions(1)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
        });

    private void SetupMedia()
    {
        MicButton.IsEnabled = SoundButton.IsEnabled = MeetingMedia.CanTalk;
        ShareButton.IsEnabled = MeetingMedia.CanShare;
        if (!MeetingMedia.CanTalk)
        {
            MicLabel.Text = "语音仅支持 Windows";
            SoundButton.IsVisible = false;
        }
        if (!MeetingMedia.CanShare) ShareLabel.Text = "仅可观看";
        ObservePresenter();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty) UpdateViewing();
        };
        _media.MicrophoneCaptured += Session.SendCapturedAudio;
        _media.FrameCaptured += Session.SendCapturedScreen;
        _ = Task.Run(DecodeFramesAsync);
        _media.Warning += Warning;
        Session.AudioReceived += PlayAudio;
        Session.ScreenReceived += ShowFrame;
    }

    private void ShutdownMedia()
    {
        _audioEnabled = false;
        _watching = false;
        _incoming = _displayFeed = null;
        Session.ScreenReceived -= ShowFrame;
        Session.AudioReceived -= PlayAudio;
        _media.Warning -= Warning;
        _media.MicrophoneCaptured -= Session.SendCapturedAudio;
        _media.FrameCaptured -= Session.SendCapturedScreen;
        _pictures.Writer.TryComplete();
        _media.Dispose();
        CloseSharingBar();
        ClearFrame();
    }

    private void Warning(string message) => Dispatcher.UIThread.Post(() =>
    {
        if (_closed) return;
        if (!_media.IsSharing && _requestedUntil != 0) StopPresenting();
        UpdateMic();
        Notify(message);
    });

    private void PlayAudio(string sender, byte[] data)
    {
        if (_audioEnabled) _media.Play(sender, data);
    }

    private void ToggleOutput(object? sender, RoutedEventArgs e)
    {
        _audioEnabled = !_audioEnabled;
        if (!_audioEnabled) _media.DisablePlayback();
        SoundLabel.Text = _audioEnabled ? "关闭声音" : "开启声音";
        SoundButton.Classes.Set("stop", !_audioEnabled);
    }

    private void ToggleMic(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_media.IsTalking) _media.StopMicrophone();
            else _media.StartMicrophone();
        }
        catch (Exception ex) { Notify(ex.Message); }
        UpdateMic();
    }

    private void UpdateMic()
    {
        if (!MeetingMedia.CanTalk) return;
        MicButton.Classes.Set("active", _media.IsTalking);
        MicLabel.Text = _media.IsTalking ? "关闭麦克风" : "开启麦克风";
        MicIcon.Kind = _media.IsTalking ? Glyph.Microphone : Glyph.Muted;
        MicIcon.InvalidateVisual();
    }

    private void ToggleShare(object? sender, RoutedEventArgs e)
    {
        if (_requestedUntil != 0) { StopPresenting(); return; }
        if (Session.PresenterId != null) { Notify("请等待当前成员停止共享。"); return; }
        Ask("共享整个主屏幕", "当前和稍后加入的参会者都能看到主屏幕上的窗口和通知。请先关闭敏感内容。共享仅供观看，屏幕顶部可随时停止。", "开始共享", () =>
        {
            if (Session.IsClosed || Session.PresenterId != null) { Notify("当前无法共享，请重试。"); return; }
            _requestedUntil = Environment.TickCount64 + 15_000;
            SharingRequested?.Invoke();
            ShareLabel.Text = "取消共享请求";
            Session.StartSharing();
        });
    }

    private void StopPresenting()
    {
        _requestedUntil = 0;
        _media.StopScreen();
        if (_displayFeed?.Sender == _self) ScreenMetrics.IsVisible = false;
        CloseSharingBar();
        Session.StopSharing();
        SetShareButton(false);
    }

    private void SetShareButton(bool sharing)
    {
        ShareButton.Classes.Set("active", !sharing);
        ShareButton.Classes.Set("stop", sharing);
        ShareLabel.Text = sharing ? "停止共享" : MeetingMedia.CanShare ? "共享屏幕" : "仅可观看";
    }

    private ScreenFeed? ObservePresenter()
    {
        lock (_feedLock)
        {
            var id = Session.PresenterId;
            if (_incoming?.Sender != id) _incoming = id == null ? null : new ScreenFeed(id);
            return _incoming;
        }
    }

    private void RefreshPresenter(ScreenFeed? feed)
    {
        var presenter = feed?.Sender;
        var previous = _displayFeed;
        var changed = previous != feed;
        _displayFeed = feed;
        if (changed) ClearFrame();
        LiveDot.IsVisible = presenter != null;
        if (presenter == _self)
        {
            if (!_media.IsSharing)
            {
                if (Environment.TickCount64 >= _requestedUntil || _requestedUntil == 0) { StopPresenting(); return; }
                try
                {
                    ShowSharingBar();
                    _media.StartScreen(() => Session.ScreenTarget);
                    SetShareButton(true);
                }
                catch (Exception ex) { StopPresenting(); Notify(ex.Message); return; }
            }
            ScreenStatus.Text = "你正在共享主屏幕";
            ScreenHelp.Text = "切换到要展示的窗口，参会者即可看到。";
        }
        else
        {
            if (_media.IsSharing || previous?.Sender == _self) StopPresenting();
            ScreenStatus.Text = presenter == null ? "暂时没有人共享屏幕" :
                (_roster.FirstOrDefault(m => m.Id == presenter)?.Name ?? "参会者") + " 正在共享屏幕";
            ScreenHelp.Text = presenter == null ? MeetingMedia.CanShare ? "点击下方的「共享屏幕」开始演示。" :
                "可观看 Windows 参会者共享的画面。" : "正在等待画面…";
        }
        if (changed) ChooseStage(presenter == null);
    }

    private void UpdateViewing()
    {
        _watching = !_closed && IsVisible && WindowState != WindowState.Minimized &&
            ScreenView.IsVisible && _displayFeed != null && _displayFeed.Sender != _self;
        _framesShown = 0;
        _sampleStart = Environment.TickCount64;
        if (!_watching && _image != null)
        {
            ClearFrame();
            if (_displayFeed?.Latest is { } latest) latest.Displayed = false;
        }
        else if (_watching && _displayFeed is { Latest: not null } feed) _pictures.Writer.TryWrite(feed);
        RefreshScreenMetrics();
    }

    private void RefreshScreenMetrics()
    {
        if (_displayFeed == null || _displayFeed != _incoming || _closed)
        {
            ScreenMetrics.IsVisible = false;
            return;
        }
        if (_displayFeed.Sender == _self && _media.IsSharing)
        {
            var target = _media.ActiveScreenProfile ?? Session.ScreenTarget;
            ScreenQuality.Text = $"自适应  ·  目标 {target.Width}×{target.Height}  ·  {target.Fps} FPS";
        }
        else if (_watching && _image != null)
        {
            var size = _image.PixelSize;
            var now = Environment.TickCount64;
            var elapsed = now - _sampleStart;
            var status = now - Interlocked.Read(ref _displayFeed.LastArrival) > 4_000 ? "等待更新" :
                _displayFeed.Repeated ? "静态画面" :
                elapsed >= 750 && _framesShown > 2 ? $"{Math.Round(1000d * _framesShown / elapsed)} FPS" : "按需刷新";
            ScreenQuality.Text = $"自适应  ·  {size.Width}×{size.Height}  ·  {status}";
            if (elapsed >= 750)
            {
                _framesShown = 0;
                _sampleStart = now;
            }
        }
        else
        {
            ScreenMetrics.IsVisible = false;
            return;
        }
        ScreenMetrics.IsVisible = true;
    }

    private void ShowSharingBar()
    {
        var stop = new Button { Content = "停止共享", Background = Brush.Parse("#FFECEF"),
            Foreground = Brush.Parse("#B2233A"), Padding = new(13,6) };
        var bar = new Window
        {
            Title = "CIM 正在共享主屏幕", Width = 270, Height = 48, Topmost = true, ShowInTaskbar = false,
            SystemDecorations = SystemDecorations.None, CanResize = false, ShowActivated = false,
            Background = Brushes.White, WindowStartupLocation = WindowStartupLocation.Manual,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14,
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
                Children = { new TextBlock { Text = "正在共享主屏幕", Foreground = Brush.Parse("#B2233A"),
                    VerticalAlignment = VerticalAlignment.Center }, stop } }
        };
        if (Screens.Primary is { } screen)
            bar.Position = new PixelPoint(screen.WorkingArea.X + (screen.WorkingArea.Width - (int)(bar.Width * screen.Scaling)) / 2,
                screen.WorkingArea.Y);
        stop.Click += (_, _) => StopPresenting();
        bar.Closed += (_, _) => { if (bar == _sharingBar) { _sharingBar = null; StopPresenting(); } };
        _sharingBar = bar;
        bar.Show();
    }

    private void CloseSharingBar()
    {
        var bar = _sharingBar;
        _sharingBar = null;
        bar?.Close();
    }

    private void ClearFrame()
    {
        DisplayFrame.Source = null;
        _image?.Dispose();
        _image = null;
        ScreenHint.IsVisible = true;
        ScreenMetrics.IsVisible = false;
    }

    private void ShowFrame(string sender, byte[] jpeg)
    {
        var feed = _incoming;
        if (feed == null || sender != feed.Sender) return;
        Interlocked.Exchange(ref feed.LastArrival, Environment.TickCount64);
        // Static screens repeat the same JPEG so late joiners can see it. Avoid decoding it again.
        if (feed.Latest is { } previous && previous.Jpeg.AsSpan().SequenceEqual(jpeg))
        {
            feed.Repeated = true;
            return;
        }
        feed.Repeated = false;
        feed.Latest = new ScreenPicture(jpeg);
        if (_watching) _pictures.Writer.TryWrite(feed);
    }

    private async Task DecodeFramesAsync()
    {
        // A notification carries no frame history. Decode only the newest JPEG when visible.
        long nextWarning = 0;
        await foreach (var feed in _pictures.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (!_watching || feed != _incoming || feed.Latest is not { Displayed: false } picture) continue;
            Bitmap? image = null;
            try
            {
                using var stream = new MemoryStream(picture.Jpeg, writable: false);
                image = new Bitmap(stream);
                if (!_watching || feed != _incoming) continue;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_closed || !_watching || feed != _incoming || feed != _displayFeed) return;
                    var old = _image;
                    DisplayFrame.Source = _image = image;
                    image = null;
                    picture.Displayed = true;
                    ScreenHint.IsVisible = false;
                    _framesShown++;
                    if (old == null) RefreshScreenMetrics();
                    old?.Dispose();
                }, DispatcherPriority.Render);
            }
            catch (Exception)
            {
                if (Session.IsClosed) return;
                if (Environment.TickCount64 < nextWarning) continue;
                nextWarning = Environment.TickCount64 + 5_000;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_closed && _watching && feed == _displayFeed) Notify("无法显示这一帧画面，正在等待下一帧。");
                });
            }
            finally { image?.Dispose(); }
        }
    }
}
