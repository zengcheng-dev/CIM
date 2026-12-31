using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Desktop;

// An independent topmost window stays available when the chat or meeting is minimized.
// Its buttons never take keyboard focus away from the window being considered for access.
internal sealed class SharingToolbar : Window
{
    private const int Hotkey = 0x4349;
    private readonly MeetingSession _session;
    private readonly string _self;
    private readonly Func<bool> _sharing;
    private readonly Action<string> _notice;
    private readonly DispatcherTimer _check = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly TextBlock _title = new() { FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _hint = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _allow = new() { Classes = { "primary" }, Content = "允许控制",
        Focusable = false, Padding = new(13, 8) };
    private readonly Button _deny = new() { Focusable = false, Padding = new(12, 8),
        Background = Brushes.White, Foreground = Brush.Parse("#B2233A") };
    private readonly Button _stop = new() { Content = "停止共享", Background = Brush.Parse("#FFECEF"),
        Foreground = Brush.Parse("#B2233A"), Padding = new(12, 8), Focusable = false };
    private Guid? _request;
    private WindowsAssistance.AppWindow? _candidate;
    private WindowGrant? _grant;
    private long _stableFrom;
    private nint _hwnd;
    private readonly Lock _moves = new();
    private PendingMove? _tail;
    private sealed class PendingMove(Guid id, RemoteInput input, long time)
    {
        public Guid Grant => id;
        public RemoteInput Input = input;
        public long Queued = time;
    }
    private int _pending, _overloaded;
    private bool _registered, _closed;

    internal SharingToolbar(MeetingSession session, string self, Func<bool> sharing, Action stop, Action<string> notice)
    {
        _session = session;
        _self = self;
        _sharing = sharing;
        _notice = notice;
        Title = session.IsAssistance ? "CIM 远程协助 · 正在共享主屏幕" : "CIM 正在共享主屏幕";
        if (session.IsAssistance) _stop.Content = "结束协助";
        Topmost = true;
        ShowInTaskbar = false;
        SystemDecorations = SystemDecorations.None;
        CanResize = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3,
            Children = { _title, _hint } };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center, Children = { _allow, _deny, _stop } };
        Grid.SetColumn(actions, 1);
        Content = new Grid { ColumnDefinitions = new("*,Auto"), Margin = new(16, 0, 10, 0),
            Children = { text, actions } };
        _stop.Click += (_, _) => stop();
        _deny.Click += (_, _) => Revoke();
        _allow.Click += (_, _) => Approve();
        _check.Tick += (_, _) => RefreshControl();
        if (OperatingSystem.IsWindows())
        {
            Win32Properties.AddWindowStylesCallback(this, (style, exStyle) => (style, exStyle | 0x08000000u));
            Win32Properties.AddWndProcHookCallback(this, HandleMessage);
        }
        Opened += (_, _) =>
        {
            if (this.TryGetPlatformHandle() is { HandleDescriptor: "HWND" } handle) _hwnd = handle.Handle;
            if (_session.IsAssistance) _session.InputReceived += Receive;
            RefreshControl();
        };
        PropertyChanged += (_, e) =>
        {
            if (!_closed && ((e.Property == WindowStateProperty && WindowState == WindowState.Minimized) ||
                (e.Property == IsVisibleProperty && !IsVisible && _hwnd != 0)))
                stop();
        };
        Closing += (_, _) =>
        {
            _closed = true;
            _check.Stop();
            _session.InputReceived -= Receive;
            Release();
            _session.RevokeControl();
        };
        ResetView();
    }

    private void LayoutBar(bool expanded)
    {
        Width = expanded ? 704 : _session.IsAssistance ? 292 : 256;
        Height = expanded ? 66 : 48;
        if (Screens.Primary is not { } screen) return;
        var area = screen.WorkingArea;
        Width = Math.Min(Width, area.Width / screen.Scaling);
        Position = new PixelPoint(area.X + (area.Width - (int)(Width * screen.Scaling)) / 2, area.Y);
    }

    private void ResetView()
    {
        _request = null;
        _candidate = null;
        _allow.IsEnabled = _allow.IsVisible = _hint.IsVisible = _deny.IsVisible = false;
        _title.Text = _session.IsAssistance ? "协助中 · 共享主屏幕" : "正在共享主屏幕";
        _title.Foreground = Brush.Parse("#B2233A");
        Background = Brushes.White;
        _check.Stop();
        LayoutBar(false);
    }

    private nint HandleMessage(nint hwnd, uint msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == 0x0021) { handled = true; return 3; } // WM_MOUSEACTIVATE / MA_NOACTIVATE
        if (msg == 0x0312 && wParam == Hotkey && _registered)
        {
            handled = true;
            Revoke();
        }
        return 0;
    }

    private bool Ready => _hwnd != 0 && !_closed && IsVisible && Topmost && WindowState == WindowState.Normal &&
        _sharing() && !_session.IsClosed && _session.PresenterId == _self;

    private bool StopVisible => Ready && _deny.IsEffectivelyVisible && _deny.Bounds.Width > 0 &&
        WindowsAssistance.IsToolbarAt(_hwnd, _deny.PointToScreen(new Point(_deny.Bounds.Width / 2, _deny.Bounds.Height / 2)));

    private void Revoke()
    {
        Release();
        _session.RevokeControl();
        if (!_closed) ResetView();
    }

    private void Release()
    {
        _grant?.Dispose();
        _grant = null;
        if (_registered) UnregisterHotKey(_hwnd, Hotkey);
        _registered = false;
    }

    internal void RefreshControl()
    {
        if (_closed) return;
        if (_grant != null)
        {
            if (!_grant.Check(_session.ControlId, StopVisible))
            {
                Revoke();
                _notice("控制已结束，屏幕仍在共享。");
            }
            return;
        }
        if (_session.ControlRequestFrom is not { } peer || _session.ControlRequestId is not { } request)
        {
            if (_request.HasValue) ResetView();
            return;
        }
        if (!Ready)
        {
            _session.RejectControl(request);
            ResetView();
            return;
        }
        if (request != _request)
        {
            _request = request;
            _candidate = null;
            _allow.IsEnabled = false;
            _allow.IsVisible = _deny.IsVisible = _hint.IsVisible = true;
            _deny.Content = "拒绝";
            _title.Text = $"{PeerName(peer)} 申请使用鼠标和键盘 · 最多 10 分钟";
            _title.Foreground = Brush.Parse("#143C80");
            _hint.Foreground = Brush.Parse("#385986");
            Background = Brush.Parse("#ECF4FF");
            LayoutBar(true);
            if (Width < 560)
            {
                Revoke();
                _notice("屏幕可用宽度不足，无法完整显示授权提示。");
                return;
            }
            _check.Start();
        }
        var candidate = WindowsAssistance.Candidate();
        if (candidate != _candidate)
        {
            _candidate = candidate;
            _stableFrom = Environment.TickCount64;
        }
        _hint.Text = candidate is { } app ? $"仅限当前窗口，切换即停止  ·  {app.Name}" :
            "请切换到普通应用，系统窗口和管理员窗口无法授权";
        _allow.IsEnabled = candidate != null && Environment.TickCount64 - _stableFrom >= 600 && StopVisible;
    }

    private string PeerName(string peer)
    {
        var name = _session.Members.FirstOrDefault(m => m.Id == peer)?.Name ?? "好友";
        return $"「{(name.Length > 8 ? name[..8] + "…" : name)}」";
    }

    private void Approve()
    {
        if (_request is not { } request || _session.ControlRequestId != request ||
            !_allow.IsEnabled || !StopVisible || _candidate is not { } app || WindowsAssistance.Candidate() != app)
        {
            RefreshControl();
            return;
        }
        // Reserve an emergency stop before granting access. Never continue without it.
        _registered = RegisterHotKey(_hwnd, Hotkey, 0x4003, 0x79); // MOD_NOREPEAT | Ctrl | Alt, F10
        if (!_registered)
        {
            Revoke();
            _notice("紧急停止键 Ctrl + Alt + F10 被占用，已拒绝控制。");
            return;
        }
        if (!_session.AcceptControl(request) || _session.ControlId is not { } grant)
        {
            Revoke();
            _notice("申请已失效，请好友重新申请。");
            return;
        }
        _grant = new WindowGrant(grant, new WindowsAssistance(app, _hwnd));
        _request = null;
        _allow.IsVisible = false;
        _deny.Content = "停止控制";
        Background = Brush.Parse("#AE2139");
        _title.Foreground = _hint.Foreground = Brushes.White;
        _title.Text = $"{PeerName(_session.Room)} 正在控制 · {app.Name}";
        _hint.Text = "主屏幕共享中    Ctrl + Alt + F10 紧急停止控制";
    }

    private void Receive(Guid id, RemoteInput input)
    {
        var queued = Environment.TickCount64;
        // The reliable channel delivers in order. Only replace adjacent moves
        // within one grant, never a press, release, key or scroll event.
        PendingMove? move = null;
        lock (_moves)
        {
            if (input.Kind == RemoteInputKind.Move && _tail?.Grant == id)
            {
                _tail.Input = input;
                _tail.Queued = queued;
                return;
            }
            _tail = null;
            if (input.Kind == RemoteInputKind.Move && Volatile.Read(ref _pending) < 24)
                _tail = move = new(id, input, queued);
        }
        // Never queue an unbounded input history. Local stop clicks and hotkeys take priority.
        int count = Interlocked.Increment(ref _pending);
        if (count > 24)
        {
            Interlocked.Decrement(ref _pending);
            if (input.Kind != RemoteInputKind.Move && Interlocked.Exchange(ref _overloaded, 1) == 0)
                Dispatcher.UIThread.Post(() =>
                {
                    Interlocked.Exchange(ref _overloaded, 0);
                    if (_grant?.Id == id) Revoke();
                });
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Decrement(ref _pending);
            if (move != null)
            {
                lock (_moves)
                {
                    if (_tail == move) _tail = null;
                    input = move.Input;
                    queued = move.Queued;
                }
            }
            if (_closed || _grant is not { } grant || grant.Id != id) return;
            if (Environment.TickCount64 - queued > 500 || !grant.Deliver(_session.ControlId, StopVisible, input))
            {
                Revoke();
                _notice("操作窗口或连接已变化，已停止控制。");
            }
        }, DispatcherPriority.Background);
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hwnd, int id);
}
