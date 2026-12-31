using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CIM.Core;
using CIM.Desktop;
using SkiaSharp;

namespace CIM.Mobile;

// Receive-only. The system Back button, this view's back button and backgrounding
// all leave the session, including a join that completes after the view closed.
internal sealed class MobileScreenViewer : Grid, IDisposable
{
    private readonly ChatNode _node;
    private readonly Action<string?> _close;
    private readonly Image _screen = new() { Name = "SharedScreen", Stretch = Stretch.Uniform };
    private readonly TextBlock _status = MobileShell.Label("正在连接会议…", 16, "#DFE7F5");
    private readonly TextBlock _title = MobileShell.Label("", 14, "White");
    private readonly TextBlock _fps = MobileShell.Label("", 12, "White");
    private readonly ScreenFrameRate _rate = new();
    private readonly CancellationTokenSource _joining = new();
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Lock _gate = new();
    private MeetingSession? _session;
    private volatile bool _disposed;
    private string? _presenter;
    private int _generation;
    private bool _decoding;
    private byte[]? _pending, _displayed;
    private long _lastFrame;

    internal MobileScreenViewer(ChatNode node, Action<string?> close)
    {
        _node = node;
        _close = close;
        Name = "ScreenViewer";
        Background = Brush.Parse("#090F1B");
        _status.Name = "ScreenStatus";
        _status.HorizontalAlignment = HorizontalAlignment.Center;
        _fps.Name = "ScreenFps";
        _fps.HorizontalAlignment = HorizontalAlignment.Center;
        _fps.VerticalAlignment = VerticalAlignment.Bottom;
        _fps.Margin = new(0, 0, 0, 10);
        _fps.Padding = new(8, 4);
        _fps.Background = Brush.Parse("#B30B1424");
        _fps.IsVisible = false;
        var back = MobileShell.Tap("LeaveScreen", "退出观看", MobileIcon.Make("back", 22, "White"), () => close(null));
        _title.Margin = new(0, 0, 14, 0);
        var header = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            CornerRadius = new(22), Background = Brush.Parse("#B30B1424"), Margin = new(10),
            Child = new Grid { ColumnDefinitions = new("Auto,*"), Children = { back, MobileShell.Place(_title, 1) } }
        };
        Children.AddRange([_screen, _status, header, _fps]);
        _screen.Tapped += (_, _) => header.IsVisible = !header.IsVisible;
        _clock.Tick += (_, _) => UpdateRate();
    }

    internal async void Join(MeetingInvite invite)
    {
        _title.Text = _node.DisplayName(invite.HostId, invite.HostName) + " 的会议";
        try
        {
            var session = await _node.JoinMeetingAsync(invite, _joining.Token);
            if (_disposed) { session.Leave(); return; }
            _session = session;
            _status.Text = "等待成员共享屏幕";
            session.Changed += SessionChanged;
            session.ScreenReceived += Receive;
            _clock.Start();
            SessionChanged();
        }
        catch (Exception e)
        {
            if (!_disposed) _close(e is InvalidOperationException or TimeoutException ? e.Message : "无法加入会议，请稍后重试");
        }
    }

    private void SessionChanged()
    {
        var session = _session!;
        if (_disposed) return;
        if (session.IsClosed)
        {
            Dispatcher.UIThread.Post(() => { if (!_disposed) _close("会议已结束或连接已断开"); });
            return;
        }
        string? presenter = session.PresenterId;
        lock (_gate)
        {
            if (_presenter == presenter || _disposed) return;
            _presenter = presenter;
            _generation++;
            _pending = _displayed = null;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || presenter != session.PresenterId) return;
            ClearScreen(presenter == null ? "等待成员共享屏幕" : "正在接收共享画面…");
            if (presenter != null)
                _title.Text = _node.DisplayName(presenter, session.Members.FirstOrDefault(m => m.Id == presenter)?.Name)
                    + " 正在共享";
            else _title.Text = "观看共享";
        }, DispatcherPriority.Send);
    }

    private void Receive(string sender, byte[] jpeg)
    {
        lock (_gate)
        {
            if (_disposed || sender != _presenter) return;
            _pending = jpeg;
            if (_decoding) return;
            _decoding = true;
        }
        _ = Task.Run(DecodeLatest);
    }

    // At most one in flight and one pending. Do not enqueue a bitmap on the UI
    // dispatcher for every arriving packet while rendering or rotating the phone.
    private async Task DecodeLatest()
    {
        while (true)
        {
            byte[] jpeg;
            int generation;
            lock (_gate)
            {
                if (_disposed || _pending == null) { _decoding = false; return; }
                jpeg = _pending;
                _pending = null;
                generation = _generation;
                if (_displayed != null && jpeg.AsSpan().SequenceEqual(_displayed))
                {
                    _lastFrame = Environment.TickCount64;
                    continue;
                }
            }
            Bitmap? bitmap;
            try { bitmap = Decode(jpeg); }
            catch (Exception) { bitmap = null; }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                lock (_gate)
                {
                    if (_disposed || generation != _generation || _session!.IsClosed || _session.PresenterId != _presenter)
                    {
                        bitmap?.Dispose();
                        return;
                    }
                    _displayed = bitmap == null ? null : jpeg;
                    _lastFrame = Environment.TickCount64;
                }
                if (bitmap == null) { ClearScreen("无法显示画面，等待下一帧…"); return; }
                var old = _screen.Source as Bitmap;
                _screen.Source = bitmap;
                old?.Dispose();
                _status.IsVisible = false;
                _rate.Record(Environment.TickCount64);
                if (!_fps.IsVisible) UpdateRate();
            }, DispatcherPriority.Render);
        }
    }

    private static Bitmap Decode(byte[] jpeg)
    {
        if (jpeg.Length is 0 or > ScreenProfile.MaxFrameBytes) throw new InvalidDataException();
        using var stream = new MemoryStream(jpeg, writable: false);
        using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException();
        var source = codec.Info;
        if (codec.EncodedFormat != SKEncodedImageFormat.Jpeg ||
            source.Width is < 1 or > ScreenProfile.MaxDimension || source.Height is < 1 or > ScreenProfile.MaxDimension ||
            source.Width * source.Height > ScreenProfile.MaxPixels) throw new InvalidDataException();
        // Downsample large desktops in the JPEG decoder, before allocating a display surface.
        var size = codec.GetScaledDimensions(Math.Min(1f, 1920f / Math.Max(source.Width, source.Height)));
        if (size.Width <= 0 || size.Height <= 0 || (long)size.Width * size.Height > 4096 * 1024)
            throw new InvalidDataException();
        var image = new WriteableBitmap(new PixelSize(size.Width, size.Height), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Opaque);
        try
        {
            using var target = image.Lock();
            var info = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            if (codec.GetPixels(info, target.Address, target.RowBytes, SKCodecOptions.Default) != SKCodecResult.Success)
                throw new InvalidDataException();
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    private void UpdateRate()
    {
        if (_screen.Source == null) return;
        long now = Environment.TickCount64;
        lock (_gate)
        {
            if (now - _lastFrame > 5000)
            {
                _displayed = null;
                ClearScreen("等待恢复共享画面…");
                return;
            }
        }
        _fps.Text = $"{_rate.Read(now)} FPS";
        _fps.IsVisible = true;
    }

    private void ClearScreen(string message)
    {
        var old = _screen.Source as Bitmap;
        _screen.Source = null;
        old?.Dispose();
        _rate.Clear();
        _fps.IsVisible = false;
        _status.Text = message;
        _status.IsVisible = true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pending = _displayed = null;
        }
        _clock.Stop();
        _joining.Cancel();
        _joining.Dispose();
        if (_session != null)
        {
            _session.ScreenReceived -= Receive;
            _session.Changed -= SessionChanged;
            _session.Leave();
        }
        ClearScreen("");
    }
}
