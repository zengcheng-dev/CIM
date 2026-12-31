using System.Diagnostics;
using System.Threading.Channels;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CIM.Infrastructure;
using CIM.Core;

namespace CIM.Desktop;

public partial class MeetingWindow
{
    private long _requestedUntil;
    internal bool IsPresenting => _requestedUntil != 0 || _media.IsSharing;
    internal event Action? SharingRequested;
    private SharingToolbar? _sharingBar;
    private volatile bool _audioEnabled = MeetingMedia.CanTalk;
    private Bitmap? _image;
    private readonly ScreenSurfaces _surfaces = new();
    internal Action<ScreenPicture>? FramePresented { get; set; }

    internal sealed class ScreenPicture(byte[] data, long arrived)
    {
        public readonly byte[] Data = data;
        public bool IsVideo => ScreenHevc.IsPacket(Data);
        public bool Buffered;
        public string Codec = "JPEG";
        public volatile bool Displayed;
        public readonly double ReceivedMs = NowMs;
        internal double DecodeStartedMs, DecodedMs, DecodeWorkMs;
        private long _arrival = arrived;

        // Age from reception, not decoding. A stalled decoder must not renew a grant.
        public long Remaining(long now) => Displayed ? Math.Max(0, Interlocked.Read(ref _arrival) + 4_000 - now) : 0;

        public bool Repeat(byte[] next, long now)
        {
            if (Remaining(now) == 0 || IsVideo || !Data.AsSpan().SequenceEqual(next)) return false;
            Interlocked.Exchange(ref _arrival, now);
            return true;
        }
    }

    private sealed class ScreenFeed(string sender)
    {
        public string Sender { get; } = sender;
        public volatile ScreenPicture? Latest, Showing;
        public readonly ScreenFrameRate Fps = new();
        public byte[]? LastCapture;
    }

    private sealed record DecodedFrame(ScreenFeed Feed, ScreenPicture Picture, Bitmap Image) : IDisposable
    {
        public void Dispose() => Image.Dispose();
    }

    private static double NowMs => Stopwatch.GetElapsedTime(0).TotalMilliseconds;
    private readonly ScreenPlayout<DecodedFrame> _playout = new();
    private const string DecodeWarning = "无法显示共享画面，正在等待下一帧。";
    private bool _scheduled, _posted;
    private ScreenPlaybackAlarm? _wake;
    private double _lastPresentation;
    private readonly Lock _feedLock = new();
    private volatile ScreenFeed? _incoming;
    private ScreenFeed? _displayFeed;
    private volatile bool _watching;
    private readonly Channel<(ScreenFeed Feed, ScreenPicture Picture)> _pictures =
        Channel.CreateBounded<(ScreenFeed, ScreenPicture)>(new BoundedChannelOptions(12)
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
        SetupScreenView();
        ObservePresenter();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty) UpdateViewing();
        };
        if (!Session.IsAssistance)
        {
            _media.MicrophoneCaptured += Session.SendCapturedAudio;
            Session.AudioReceived += PlayAudio;
        }
        _media.FrameCaptured += SendFrame;
        _ = Task.Run(DecodeFramesAsync);
        _media.Warning += Warning;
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
        _media.FrameCaptured -= SendFrame;
        _pictures.Writer.TryComplete();
        _wake?.Dispose();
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
        if (Session.IsAssistance) return;
        _audioEnabled = !_audioEnabled;
        if (!_audioEnabled) _media.DisablePlayback();
        SoundLabel.Text = _audioEnabled ? "关闭声音" : "开启声音";
        SoundButton.Classes.Set("stop", !_audioEnabled);
    }

    private void ToggleMic(object? sender, RoutedEventArgs e)
    {
        if (Session.IsAssistance) return;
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
        if (!MeetingMedia.CanShare || (Session.IsAssistance && IsHost)) return;
        if (_requestedUntil != 0) { StopPresenting(); return; }
        if (Session.PresenterId != null) { Notify("请等待当前成员停止共享。"); return; }
        Ask("共享整个主屏幕", Session.IsAssistance
            ? "对方将看到主屏幕上的所有窗口和通知。只有你在屏幕顶部选定窗口并允许后，对方才能操作该窗口。"
            : "当前和稍后加入的参会者都能看到主屏幕上的窗口和通知。请先关闭敏感内容。共享默认仅供观看，可在屏幕顶部随时停止。", "开始共享", () =>
        {
            if (Session.IsClosed || Session.PresenterId != null) { Notify("当前无法共享，请重试。"); return; }
            _requestedUntil = Environment.TickCount64 + 15_000;
            AssistShareButton.IsEnabled = false;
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
        if (changed)
        {
            _watching = false;
            ClearFrame();
        }
        _displayFeed = feed;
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
        var wasWatching = _watching;
        _watching = !_closed && IsVisible && WindowState != WindowState.Minimized &&
            ScreenView.IsVisible && _displayFeed != null && _displayFeed.Sender != _self;
        if (_watching && wasWatching) return;
        if (_displayFeed?.Sender != _self) _displayFeed?.Fps.Clear();
        if (!_watching) ClearFrame();
        else if (_displayFeed is { Latest: { } latest } feed)
        {
            if (latest.IsVideo) Session.RequestHevcRefresh();
            else _pictures.Writer.TryWrite((feed, latest));
        }
        RefreshScreenMetrics();
        RefreshControl();
    }

    private void SendFrame(byte[] frame)
    {
        if (_incoming is { } feed && feed.Sender == _self && !ReferenceEquals(feed.LastCapture, frame))
        {
            feed.LastCapture = frame;
            feed.Fps.Record(Environment.TickCount64);
        }
        Session.SendCapturedScreen(frame);
    }

    private void RefreshScreenMetrics()
    {
        var feed = _displayFeed;
        ScreenMetrics.IsVisible = !_closed && feed != null && feed == _incoming &&
            (feed.Sender == _self ? _media.IsSharing : _watching && _image != null);
        if (ScreenMetrics.IsVisible)
        {
            ScreenQuality.Text = $"{feed!.Fps.Read(Environment.TickCount64)} FPS";
            string? codec = feed.Sender == _self ? _media.ActiveCodec : feed.Showing?.Codec;
            var profile = feed.Sender == _self ? _media.ActiveScreenProfile : null;
            var width = profile?.Width ?? _image?.PixelSize.Width;
            var height = profile?.Height ?? _image?.PixelSize.Height;
            string tip = $"{width} × {height}   {Session.ScreenRoute}   {codec}";
            if (!Equals(ToolTip.GetTip(ScreenMetrics), tip)) ToolTip.SetTip(ScreenMetrics, tip);
        }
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
        lock (_feedLock) _playout.Clear();
        ResetScreenView();
        DisplayFrame.Source = null;
        _image?.Dispose();
        _image = null;
        _surfaces.Dispose();
        ScreenHint.IsVisible = true;
        ScreenMetrics.IsVisible = false;
    }

    private long VisibleFrameRemaining => _watching && _image != null && _displayFeed == _incoming &&
        _displayFeed?.Showing is { } shown ? shown.Remaining(Environment.TickCount64) : 0;

    private void ShowFrame(string sender, byte[] frame)
    {
        var feed = _incoming;
        if (feed == null || sender != feed.Sender) return;
        var now = Environment.TickCount64;
        // Static screens repeat the same JPEG so late joiners can see it. Avoid decoding it again.
        if (feed.Latest?.Repeat(frame, now) == true) return;
        var picture = feed.Latest = new ScreenPicture(frame, now);
        if (_watching) _pictures.Writer.TryWrite((feed, picture));
    }

    private void OnFrameReady()
    {
        lock (_feedLock) _posted = false;
        if (!_closed && _watching) PresentReadyFrame();
    }

    private void PresentFrame()
    {
        _scheduled = false;
        if (!_closed && _watching) PresentReadyFrame();
    }

    private void PresentReadyFrame()
    {
        double now = NowMs;
        // Present the first frame, a recovered feed and isolated slide changes
        // immediately. An idle compositor need not tick to reveal a still image.
        DecodedFrame? frame;
        double delay;
        lock (_feedLock)
        {
            // A pipelined GPU picture has already waited for the next frame.
            // Do not add a second one-frame jitter buffer in front of the UI.
            frame = _playout.Take(now, _playout.First?.Picture.Buffered == true ||
                Session.IsAssistance || _image == null || now - _lastPresentation > 100);
            delay = _playout.Pending ? _playout.Delay(now) : -1;
        }
        if (!_scheduled && delay >= 0)
        {
            _scheduled = true;
            _wake ??= new(() => Dispatcher.UIThread.Post(PresentFrame, DispatcherPriority.Render));
            _wake.Schedule(delay);
        }
        if (frame == null) return;
        if (frame.Feed != _incoming || frame.Feed != _displayFeed)
        {
            frame.Dispose();
            return;
        }
        _lastPresentation = now;
        if (NoticeBox.IsVisible && NoticeText.Text == DecodeWarning) NoticeBox.IsVisible = false;
        var stale = VisibleFrameRemaining == 0;
        if (stale && (_viewControl != null || _requestedControl)) EndStaleControl();
        var old = _image;
        bool videoChanged = frame.Feed.Showing?.IsVideo != frame.Picture.IsVideo;
        DisplayFrame.Source = _image = frame.Image;
        FramePresented?.Invoke(frame.Picture);
        frame.Feed.Showing = frame.Picture;
        frame.Picture.Displayed = true;
        ScreenHint.IsVisible = false;
        frame.Feed.Fps.Record(Environment.TickCount64);
        var resized = old?.PixelSize != _image.PixelSize;
        if (resized && old != null && (_viewControl != null || _requestedControl))
        {
            EndViewControl();
            Notify("对方屏幕尺寸已更改，请重新申请控制。");
        }
        _surfaces.Retire(old);
        if (resized) RefreshScreenSize();
        else if (videoChanged) LayoutScreen();
        if (stale || resized) { RefreshScreenMetrics(); RefreshControl(); }
    }

    private async Task DecodeFramesAsync()
    {
        // JPEG can skip straight to the latest image. Video reference frames
        // must be decoded in order, even if playout discards the rendered result.
        using var decoder = new ScreenDecoder(_surfaces);
        ScreenFeed? decoding = null;
        bool rejected = false;
        long nextRefresh = 0;
        int stalls = 0;
        long recoveryWindow = 0;
        long nextWarning = 0;
        ScreenPicture? pending = null;
        var reader = _pictures.Reader;
        while (true)
        {
            bool flush = false;
            if (!reader.TryRead(out var next))
            {
                if (pending == null)
                {
                    if (!await reader.WaitToReadAsync().ConfigureAwait(false)) break;
                    continue;
                }
                // A continuous stream overlaps the previous GPU copy with the
                // next decode. A pause must still deliver its final picture.
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(32));
                try
                {
                    if (!await reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false)) break;
                    continue;
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    next = (decoding!, pending);
                    flush = true;
                }
            }
            var (feed, picture) = next;
            if (!_watching || feed != _incoming || (!picture.IsVideo && picture != feed.Latest) || picture.Displayed)
            {
                if (flush) { decoder.DiscardPending(); pending = null; }
                continue;
            }
            if (decoding != feed)
            {
                decoder.ResetVideo();
                pending = null;
                decoding = feed;
                rejected = false;
                nextRefresh = 0;
                stalls = 0;
            }
            Bitmap? image = null;
            try
            {
                double started = FramePresented != null ? NowMs : 0;
                if (!flush) picture.DecodeStartedMs = started;
                if (flush)
                {
                    image = decoder.FlushVideo();
                    pending = null;
                    picture.Codec = decoder.Codec;
                }
                else if (picture.IsVideo)
                {
                    if (rejected) continue;
                    bool behind = picture != feed.Latest && NowMs - picture.ReceivedMs >
                        ScreenPlayout<DecodedFrame>.FrameMs * (decoder.HasPending ? 2 : 1);
                    image = decoder.DecodeVideo(picture.Data, out var refresh, behind, buffered: true);
                    var previous = pending;
                    pending = decoder.HasPending ? picture : null;
                    picture.Buffered = pending != null;
                    if (refresh && Environment.TickCount64 >= nextRefresh)
                    {
                        long now = Environment.TickCount64;
                        nextRefresh = now + 250;
                        if (now - recoveryWindow > 3_000)
                        {
                            recoveryWindow = now;
                            stalls = 0;
                        }
                        if (++stalls > 4) throw new InvalidOperationException("观看设备无法持续解码当前分辨率。");
                        Session.RequestHevcRefresh();
                    }
                    if (image == null) continue;
                    // Timing, staleness checks and control grants must follow
                    // the image actually on screen, not a newer queued one.
                    if (pending != null) picture = previous ?? throw new InvalidDataException();
                    picture.Codec = decoder.Codec;
                }
                else
                {
                    pending = null;
                    image = decoder.Decode(picture.Data);
                    if (Session.CanReceiveHevc) decoder.PrepareVideo(image.PixelSize);
                }
                if (FramePresented != null)
                {
                    picture.DecodedMs = NowMs;
                    picture.DecodeWorkMs = picture.DecodedMs - started;
                }
                // Do not serialize the next decode behind painting. At most one
                // dispatcher message and two decoded images can be outstanding.
                lock (_feedLock)
                {
                    if (!_watching || feed != _incoming) continue;
                    _playout.Add(new(feed, picture, image), picture.ReceivedMs);
                    image = null;
                    if (_posted) continue;
                    _posted = true;
                }
                Dispatcher.UIThread.Post(OnFrameReady, DispatcherPriority.Render);
            }
            catch (Exception)
            {
                if (Session.IsClosed) return;
                if (picture.IsVideo && feed == _incoming)
                {
                    pending = null;
                    rejected = true;
                    decoder.ResetVideo();
                    Session.RejectHevc();
                }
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
                    if (!assisting && !picture.IsVideo) Notify(DecodeWarning);
                }, DispatcherPriority.Send);
            }
            finally { image?.Dispose(); }
        }
    }
}
