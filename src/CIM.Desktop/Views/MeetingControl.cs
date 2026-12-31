using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Desktop;

public partial class MeetingWindow
{
    private Guid? _viewControl;
    private bool _requestedControl;
    private IPointer? _heldPointer;
    private RemoteInputKind _release;
    private readonly HashSet<int> _keys = [];
    private readonly DispatcherTimer _frameExpiry = new(DispatcherPriority.Input);
    private double _nextMove;
    private RemoteInput? _pendingMove;
    private readonly DispatcherTimer _motion = new(DispatcherPriority.Input);

    private void SetupControl()
    {
        // Check the displayed frame's deadline, even while the network is still active.
        // Re-arm only at the deadline instead of resetting a timer for every JPEG.
        _frameExpiry.Tick += (_, _) => { _frameExpiry.Stop(); RefreshControl(); };
        _motion.Tick += (_, _) => FlushMove();
        Closed += (_, _) => { _frameExpiry.Stop(); DropInput(); };
        DisplayFrame.PointerMoved += (_, e) => QueueMove(e);
        DisplayFrame.PointerPressed += (_, e) =>
        {
            if (_heldPointer != null || !CanSendInput()) return;
            var buttons = e.GetCurrentPoint(DisplayFrame).Properties;
            if (buttons.IsLeftButtonPressed == buttons.IsRightButtonPressed) return;
            var left = buttons.IsLeftButtonPressed;
            if (!SendPointer(e, left ? RemoteInputKind.LeftDown : RemoteInputKind.RightDown)) return;
            DisplayFrame.Focus();
            _release = left ? RemoteInputKind.LeftUp : RemoteInputKind.RightUp;
            _heldPointer = e.Pointer;
            _heldPointer.Capture(DisplayFrame);
        };
        DisplayFrame.PointerReleased += (_, e) =>
        {
            if (_heldPointer != e.Pointer) return;
            _heldPointer = null;
            if (!SendPointer(e, _release)) EndViewControl();
            e.Pointer.Capture(null);
        };
        DisplayFrame.PointerCaptureLost += (_, e) =>
        {
            if (_heldPointer == e.Pointer) EndViewControl();
        };
        DisplayFrame.PointerWheelChanged += (_, e) =>
        {
            var delta = (int)Math.Round(Math.Clamp(e.Delta.Y, -10, 10) * 120);
            if (delta != 0) SendPointer(e, RemoteInputKind.Wheel, delta);
        };
        DisplayFrame.AddHandler(KeyDownEvent, OnControlKey, RoutingStrategies.Tunnel);
        DisplayFrame.AddHandler(KeyUpEvent, OnControlKey, RoutingStrategies.Tunnel);
        DisplayFrame.LostFocus += (_, _) => { if (_keys.Count > 0) EndViewControl(); };
        Deactivated += (_, _) => { if (_viewControl != null) EndViewControl(); };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _viewControl != null) { EndViewControl(); e.Handled = true; }
        };
    }

    private bool CanSendInput()
    {
        if (_closed || _viewControl == null) return false;
        if (VisibleFrameRemaining == 0) { EndStaleControl(); return false; }
        return !Prompt.IsVisible && IsActive && Session.ControlId == _viewControl && Session.ControllerId == _self;
    }

    private void ToggleControl(object? sender, RoutedEventArgs e)
    {
        if (!Session.IsAssistance || !IsHost) return;
        _firstRequest = false;
        if (Session.ControlId != null || Session.ControlRequestId != null) EndViewControl();
        else if (VisibleFrameRemaining == 0 || Prompt.IsVisible || !Session.RequestControl())
            Notify("画面尚未就绪，暂时无法申请控制。");
        RefreshControl();
    }

    private void EndViewControl()
    {
        _frameExpiry.Stop();
        _requestedControl = false;
        DropInput();
        Session.RevokeControl();
    }

    private void EndStaleControl()
    {
        EndViewControl();
        if (_watching) Notify("共享画面已失效，已停止协助。画面恢复后请重新申请。");
    }

    private void DropInput()
    {
        _motion.Stop();
        _pendingMove = null;
        _nextMove = 0;
        _viewControl = null;
        _keys.Clear();
        var pointer = _heldPointer;
        _heldPointer = null;
        pointer?.Capture(null);
    }

    private void RefreshControl()
    {
        if (_closed || !Session.IsAssistance) return;
        _sharingBar?.RefreshControl();
        var ours = !IsHost;
        var remaining = VisibleFrameRemaining;
        if (_firstRequest && remaining > 0 && !Prompt.IsVisible && Session.CanRequestControl)
        {
            _firstRequest = false;
            Session.RequestControl();
        }
        bool pending = Session.ControlRequestId != null, granted = Session.ControlId != null;
        if (!ours && (pending || granted) && (remaining == 0 || Prompt.IsVisible))
        {
            if (remaining == 0) EndStaleControl();
            else EndViewControl();
            pending = granted = false;
        }
        if (ours || !(pending || granted)) _frameExpiry.Stop();
        else if (!_frameExpiry.IsEnabled)
        {
            _frameExpiry.Interval = TimeSpan.FromMilliseconds(remaining);
            _frameExpiry.Start();
        }
        var next = !ours && Session.ControllerId == _self ? Session.ControlId : null;
        if (_requestedControl && !pending && !granted && _watching)
            Notify("未获授权，申请已被拒绝、取消或超时。");
        _requestedControl = !ours && pending;
        if (_viewControl != next)
        {
            DropInput();
            _viewControl = next;
            if (next != null) NoticeBox.IsVisible = false;
            else if (_watching) Notify("控制已结束，你仍可观看共享画面。");
        }
        ShowAssistanceState(pending, granted, remaining > 0);
    }

    // Sample only motion. A button edge carries its own coordinates and supersedes
    // queued motion, so a late timer cannot drag the pointer backwards.
    private void QueueMove(PointerEventArgs e)
    {
        if (_panPointer != null || !CanSendInput() || e.KeyModifiers != KeyModifiers.None || _image == null ||
            !AssistanceInput.TryMap(DisplayFrame.Bounds.Size, _image.PixelSize, e.GetPosition(DisplayFrame), out var p)) return;
        _pendingMove = new(RemoteInputKind.Move, p.X, p.Y);
        if (!_motion.IsEnabled || NowMs >= _nextMove) FlushMove();
    }

    private void FlushMove()
    {
        _motion.Stop();
        if (_pendingMove is not { } input || !CanSendInput()) { _pendingMove = null; return; }
        const double period = 1000d / ScreenProfile.TargetFps;
        var now = NowMs;
        if (_nextMove - now > 0.5)
        {
            _motion.Interval = TimeSpan.FromMilliseconds(Math.Ceiling(_nextMove - now));
            _motion.Start();
            return;
        }
        // Keep a steady phase under timer jitter without replaying missed samples.
        _nextMove = now - _nextMove > period / 2 ? now + period : _nextMove + period;
        _pendingMove = null;
        Session.SendInput(input);
    }

    private bool SendPointer(PointerEventArgs e, RemoteInputKind kind, int value = 0)
    {
        if (!CanSendInput() || e.KeyModifiers != KeyModifiers.None || _image == null ||
            !AssistanceInput.TryMap(DisplayFrame.Bounds.Size, _image.PixelSize, e.GetPosition(DisplayFrame), out var p)) return false;
        e.Handled = true;
        _pendingMove = null;
        return Session.SendInput(new(kind, p.X, p.Y, value));
    }

    private void OnControlKey(object? sender, KeyEventArgs e)
    {
        if (!CanSendInput() || !DisplayFrame.IsFocused || e.Key == Key.Escape) return;
        int vk = AssistanceInput.VirtualKey(e.Key);
        if (vk == 0 || !RemoteInput.AllowedKey(vk)) return;
        bool down = e.RoutedEvent == KeyDownEvent;
        if (down && e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;
        if (down ? !_keys.Add(vk) : !_keys.Remove(vk)) return;
        _pendingMove = null;
        if (!Session.SendInput(new(down ? RemoteInputKind.KeyDown : RemoteInputKind.KeyUp, Value: vk)))
            EndViewControl();
    }
}
