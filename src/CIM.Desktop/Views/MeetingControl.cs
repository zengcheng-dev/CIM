using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using CIM.Core;

namespace CIM.Desktop;

public partial class MeetingWindow
{
    private Guid? _viewControl;
    private bool _requestedControl;
    private IPointer? _heldPointer;
    private RemoteInputKind _release;
    private readonly HashSet<int> _keys = [];
    private long _nextMove;

    private void SetupControl()
    {
        DisplayFrame.PointerMoved += (_, e) =>
        {
            if (Environment.TickCount64 < _nextMove || !IsControlling) return;
            _nextMove = Environment.TickCount64 + 38;
            SendPointer(e, RemoteInputKind.Move);
        };
        DisplayFrame.PointerPressed += (_, e) =>
        {
            if (_heldPointer != null || !IsControlling) return;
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

    private bool IsControlling => !_closed && _watching && _image != null && !Prompt.IsVisible &&
        IsActive && _viewControl != null && Session.ControlId == _viewControl && Session.ControllerId == _self;

    private void ToggleControl(object? sender, RoutedEventArgs e)
    {
        if (Session.ControlId != null || Session.ControlRequestId != null) EndViewControl();
        else if (!_watching || _image == null || !Session.RequestControl())
            Notify("请确认双方使用新版 CIM、互为好友，并已看到对方共享的画面。");
        RefreshControl();
    }

    private void EndViewControl()
    {
        _requestedControl = false;
        DropInput();
        Session.RevokeControl();
    }

    private void DropInput()
    {
        _viewControl = null;
        _keys.Clear();
        var pointer = _heldPointer;
        _heldPointer = null;
        pointer?.Capture(null);
    }

    private void RefreshControl()
    {
        if (_closed) return;
        _sharingBar?.RefreshControl();
        var ours = Session.PresenterId == _self;
        bool pending = Session.ControlRequestId != null, granted = Session.ControlId != null;
        if (!ours && (pending || granted) && (!_watching || _image == null || Prompt.IsVisible))
        {
            EndViewControl();
            pending = granted = false;
        }
        var next = !ours && Session.ControllerId == _self ? Session.ControlId : null;
        if (_requestedControl && !pending && !granted && _watching)
            Notify("未获授权，申请已被拒绝、取消或超时。");
        _requestedControl = !ours && pending;
        if (_viewControl != next)
        {
            DropInput();
            _viewControl = next;
            if (next != null) Notify("已获授权，点击对方允许的窗口即可操作。按 Esc 结束控制。");
            else if (_watching) Notify("控制已结束，你仍可观看共享画面。");
        }
        bool visible = !ChatNode.IsGroup(Session.Room) && Session.PresenterId != null &&
            (pending || granted || (_watching && _image != null));
        ControlCard.IsVisible = visible;
        BoardNote.IsVisible = !visible;
        if (!visible) return;

        var available = Session.CanRequestControl;
        ControlTitle.Text = granted ? ours ? "好友正在控制" : "正在协助好友" :
            pending ? ours ? "收到控制申请" : "等待好友同意" : "远程协助";
        ControlHelp.Text = granted ? ours ? "顶部可停止控制。紧急停止请按 Ctrl + Alt + F10。" :
                "点击获准的窗口即可操作。按 Esc 结束控制。" :
            pending ? ours ? "在屏幕顶部选择允许的窗口，超时自动拒绝。" : "需对方选择窗口并同意，申请 30 秒有效。" :
            available ? "好友同意后，才能操作对方指定的窗口。" : "需要双方互为好友，且使用支持协助的新版 CIM。";
        ControlButton.Content = granted ? "结束控制" : pending ? ours ? "拒绝申请" : "取消申请" : "申请控制";
        ControlButton.IsEnabled = granted || pending || available;
        ControlButton.Classes.Set("primary", !pending && !granted);
        ControlButton.Classes.Set("stop", pending || granted);
    }

    private bool SendPointer(PointerEventArgs e, RemoteInputKind kind, int value = 0)
    {
        if (!IsControlling || e.KeyModifiers != KeyModifiers.None || _image == null ||
            !AssistanceInput.TryMap(DisplayFrame.Bounds.Size, _image.PixelSize, e.GetPosition(DisplayFrame), out var p)) return false;
        e.Handled = true;
        return Session.SendInput(new(kind, p.X, p.Y, value));
    }

    private void OnControlKey(object? sender, KeyEventArgs e)
    {
        if (!IsControlling || !DisplayFrame.IsFocused || e.Key == Key.Escape) return;
        int vk = AssistanceInput.VirtualKey(e.Key);
        if (vk == 0 || !RemoteInput.AllowedKey(vk)) return;
        bool down = e.RoutedEvent == KeyDownEvent;
        if (down && e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;
        if (down ? !_keys.Add(vk) : !_keys.Remove(vk)) return;
        if (!Session.SendInput(new(down ? RemoteInputKind.KeyDown : RemoteInputKind.KeyUp, Value: vk)))
            EndViewControl();
    }
}
