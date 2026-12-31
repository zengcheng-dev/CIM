using System.Threading.Channels;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CIM.Infrastructure;

namespace CIM.Desktop;

public partial class MeetingWindow
{
    private long _requestedUntil;
    internal bool IsPresenting => _requestedUntil != 0 || _media.IsSharing;
    internal event Action? SharingRequested;
    private SharingToolbar? _sharingBar;
    private volatile bool _audioEnabled = MeetingMedia.CanTalk;
    private Bitmap? _image;

    internal sealed class ScreenPicture(byte[] jpeg, long arrived)
    {
        public readonly byte[] Jpeg = jpeg;
        public volatile bool Displayed;
        private long _arrival = arrived;

        // Age from reception, not decoding. A stalled decoder must not renew a grant.
        public long Remaining(long now) => Displayed ? Math.Max(0, Interlocked.Read(ref _arrival) + 4_000 - now) : 0;

        public bool Repeat(byte[] next, long now)
        {
            if (Remaining(now) == 0 || !Jpeg.AsSpan().SequenceEqual(next)) return false;
            Interlocked.Exchange(ref _arrival, now);
            return true;
        }
    }

    private sealed class ScreenFeed(string sender)
    {
        public string Sender { get; } = sender;
        public volatile ScreenPicture? Latest, Showing;
        public volatile bool Repeated;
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
        CloseSharingBar();
        _media.Dispose();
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
        Ask("共享整个主屏幕", "当前和稍后加入的参会者都能看到主屏幕上的窗口和通知。请先关闭敏感内容。共享默认仅供观看，可在屏幕顶部随时停止。", "开始共享", () =>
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
        CloseSharingBar();
        _media.StopScreen();
        if (_displayFeed?.Sender == _self) ScreenMetrics.IsVisible = false;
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
            var nickname = _roster.FirstOrDefault(m => m.Id == presenter)?.Name ?? "参会者";
            ScreenStatus.Text = presenter == null ? "暂时没有人共享屏幕" :
                (_node?.DisplayName(presenter, nickname) ?? nickname) + " 正在共享屏幕";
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
        if (!_watching && _image != null) ClearFrame();
        else if (_watching && _displayFeed is { Latest: not null } feed) _pictures.Writer.TryWrite(feed);
        RefreshScreenMetrics();
        RefreshControl();
    }

    private void RefreshScreenMetrics()
    {
        if (_displayFeed == null || _displayFeed != _incoming || _closed)
        {
            ScreenMetrics.IsVisible = false;
            return;
        }
        string route = Session.ScreenRoute;
        if (route.Length == 0) route = "自适应";
        if (_displayFeed.Sender == _self && _media.IsSharing)
        {
            var target = _media.ActiveScreenProfile ?? Session.ScreenTarget;
            ScreenQuality.Text = $"{route}  ·  目标 {target.Width}×{target.Height}  ·  {target.Fps} FPS";
        }
        else if (_watching && _image != null)
        {
            var size = _image.PixelSize;
            var now = Environment.TickCount64;
            var elapsed = now - _sampleStart;
            var status = VisibleFrameRemaining == 0 ? "等待更新" :
                _displayFeed.Repeated ? "静态画面" :
                elapsed >= 750 && _framesShown > 2 ? $"{Math.Round(1000d * _framesShown / elapsed)} FPS" : "按需刷新";
            ScreenQuality.Text = $"{route}  ·  {size.Width}×{size.Height}  ·  {status}";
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
        var bar = new SharingToolbar(Session, _self, () => !_closed && _media.IsSharing && _requestedUntil != 0,
            StopPresenting, Notify);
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
        if (_displayFeed?.Showing is { } shown)
        {
            shown.Displayed = false;
            _displayFeed.Showing = null;
        }
        DisplayFrame.Source = null;
        _image?.Dispose();
        _image = null;
        ScreenHint.IsVisible = true;
        ScreenMetrics.IsVisible = false;
    }

    private long VisibleFrameRemaining => _watching && _image != null && _displayFeed == _incoming &&
        _displayFeed?.Showing is { } shown ? shown.Remaining(Environment.TickCount64) : 0;

    private void ShowFrame(string sender, byte[] jpeg)
    {
        var feed = _incoming;
        if (feed == null || sender != feed.Sender) return;
        var now = Environment.TickCount64;
        // Static screens repeat the same JPEG so late joiners can see it. Avoid decoding it again.
        if (feed.Latest?.Repeat(jpeg, now) == true)
        {
            feed.Repeated = true;
            return;
        }
        feed.Repeated = false;
        feed.Latest = new ScreenPicture(jpeg, now);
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
                image = ScreenDecoder.Decode(picture.Jpeg);
                if (!_watching || feed != _incoming) continue;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_closed || !_watching || feed != _incoming || feed != _displayFeed) return;
                    var stale = VisibleFrameRemaining == 0;
                    if (stale && (_viewControl != null || _requestedControl)) EndStaleControl();
                    var old = _image;
                    DisplayFrame.Source = _image = image;
                    image = null;
                    feed.Showing = picture;
                    picture.Displayed = true;
                    ScreenHint.IsVisible = false;
                    _framesShown++;
                    if (stale) { RefreshScreenMetrics(); RefreshControl(); }
                    old?.Dispose();
                }, DispatcherPriority.Render);
            }
            catch (Exception)
            {
                if (Session.IsClosed) return;
                // Invalidate before posting so queued input cannot target the old picture.
                if (feed.Showing is { } shown) shown.Displayed = false;
                else if (Environment.TickCount64 < nextWarning) continue;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_closed || !_watching || feed != _displayFeed || feed != _incoming) return;
                    bool assisting = _viewControl != null || _requestedControl;
                    ClearFrame();
                    RefreshControl();
                    if (Environment.TickCount64 < nextWarning) return;
                    nextWarning = Environment.TickCount64 + 5_000;
                    if (!assisting) Notify("无法显示共享画面，正在等待下一帧。");
                }, DispatcherPriority.Send);
            }
            finally { image?.Dispose(); }
        }
    }
}
