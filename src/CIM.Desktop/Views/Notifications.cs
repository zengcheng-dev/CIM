using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Desktop;

public partial class MainWindow
{
    private TrayIcon? _tray;
    private WindowIcon? _badgedIcon;
    private int _unread, _alertingUnread, _pulses;
    private readonly DispatcherTimer _pulse = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private readonly DispatcherTimer _deferred = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly Lock _notificationLock = new();
    private ChatMessage? _queuedMessage;
    private bool _queuedPopup;
    private string? _pendingRoom;
    private int _filePickers;
    private WindowsStartup? _startup;
    private NotificationSound _sound = null!;
    private bool _startInTray;
    private WindowState _restoreState = WindowState.Normal;
    internal MessageAlert? Alert { get; private set; }

    private bool DialogOpen => HistoryOverlay.IsVisible || Overlay.IsVisible || UpgradeOverlay.IsVisible || _filePickers > 0 ||
        _connecting || OwnedWindows.Any(w => w.IsVisible);
    private bool ReadingRoom => _tab != Shares && IsVisible && IsActive && WindowState != WindowState.Minimized && !DialogOpen;

    private sealed class FilePicker(MainWindow owner) : IDisposable
    {
        public void Dispose() => owner._filePickers--;
    }

    private IDisposable BeginFilePicker()
    {
        _filePickers++;
        return new FilePicker(this);
    }

    internal void ConfigureSound(Action? play, TimeProvider? clock = null) =>
        _sound = new NotificationSound(_node.ProfileDirectory, play, clock ?? TimeProvider.System);

    private void ConfigureNotifications()
    {
        // Headless views have no desktop lifetime and must never invoke a native sound.
        ConfigureSound(Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
            ? NotificationSound.PlaySystemSound : null);
        _node.MessageReceived += OnMessageReceived;
        PropertyChanged += (_, change) =>
        {
            if (change.Property == WindowStateProperty && WindowState is WindowState.Normal or WindowState.Maximized)
                _restoreState = WindowState;
        };
        _deferred.Tick += (_, _) => ResumeNotification();
        _pulse.Tick += (_, _) =>
        {
            if (_tray == null) return;
            _tray.Icon = --_pulses % 2 == 0 ? _badgedIcon : Icon;
            if (_pulses <= 0) _pulse.Stop();
        };
        Closing += (_, args) =>
        {
            // Programmatic Close (explicit quit or installer), OS and application shutdown really close.
            if (!_ready || args.IsProgrammatic || args.CloseReason != WindowCloseReason.WindowClosing) return;
            args.Cancel = true;
            BackgroundWindow();
        };
        Closed += (_, _) =>
        {
            _node.MessageReceived -= OnMessageReceived;
            _deferred.Stop();
            _pulse.Stop();
            Alert?.Close();
            _tray?.Dispose();
            _tray = null;
        };
    }

    internal void ConfigureStartup(WindowsStartup startup, bool loginLaunch)
    {
        _startup = startup;
        try { startup.Initialize(); }
        catch (InvalidOperationException ex) { ShowNotice(ex.Message); }
        if (!loginLaunch || !_ready) return;
        _startInTray = true;
        ShowActivated = false;
        WindowState = WindowState.Minimized;
    }

    internal void AttachTray(object? sender, EventArgs args)
    {
        Opened -= AttachTray;
        try
        {
            var open = new NativeMenuItem("打开 CIM");
            var quit = new NativeMenuItem("退出 CIM");
            open.Click += (_, _) => RestoreWindow();
            quit.Click += (_, _) => Close();
            _badgedIcon = CreateUnreadIcon();
            _tray = new TrayIcon();
            _tray.Menu = new NativeMenu { Items = { open, new NativeMenuItemSeparator(), quit } };
            _tray.Clicked += (_, _) => RestoreWindow();
            _tray.Icon = Icon;
            _tray.IsVisible = true;
            _unread = -1;
            UpdateUnread(_node.History.Conversations());
            SetCloseHint();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
            _tray?.Dispose();
            _tray = null;
        }
        if (_startInTray) Dispatcher.UIThread.Post(() =>
        {
            // A manual shortcut or an incoming direct message may already have restored the window.
            if (_closed || !_startInTray) return;
            _startInTray = false;
            ShowActivated = true;
            BackgroundWindow();
        }, DispatcherPriority.Loaded);
    }

    internal static WindowIcon CreateUnreadIcon()
    {
        using var asset = AssetLoader.Open(new Uri("avares://CIM.Desktop/Images/CIM.png"));
        using var logo = new Bitmap(asset);
        using var badge = new RenderTargetBitmap(new PixelSize(64, 64));
        using (var canvas = badge.CreateDrawingContext())
        {
            canvas.DrawImage(logo, new Rect(0, 0, 64, 64));
            canvas.DrawEllipse(Brush.Parse("#F04456"), new Pen(Brushes.White, 3), new Point(51, 51), 11, 11);
        }
        return new WindowIcon(badge);
    }

    private void UpdateUnread(IReadOnlyList<Conversation> conversations)
    {
        if (Alert is { IsVisible: true } alert && (_node.IsMuted(alert.Room) ||
            !conversations.Any(c => c.Last.Room == alert.Room && c.Unread > 0)))
            alert.Dismiss();
        if (_pendingRoom != null && _node.IsMuted(_pendingRoom))
        {
            _pendingRoom = null;
            _deferred.Stop();
        }
        if (_tray == null) return;
        int count = 0, alerting = 0;
        foreach (var chat in conversations)
        {
            count += chat.Unread;
            if (chat.Unread > 0 && !_node.IsMuted(chat.Last.Room)) alerting += chat.Unread;
        }
        if (count == _unread && alerting == _alertingUnread) return;
        _pulse.Stop();
        _tray.ToolTipText = count == 0 ? "CIM · 局域网聊天" : $"CIM · {count} 条未读消息";
        _tray.Icon = count == 0 ? Icon : _badgedIcon;
        if (_unread >= 0 && count > _unread && alerting > _alertingUnread)
        {
            _pulses = 6;
            _pulse.Start();
        }
        _unread = count;
        _alertingUnread = alerting;
    }

    private void SetCloseHint()
    {
        if (_ready) ToolTip.SetTip(CloseButton, _tray == null ? "最小化到任务栏" : "隐藏到系统托盘");
    }

    private void CloseToBackground(object? sender, RoutedEventArgs e)
    {
        if (_ready) BackgroundWindow();
        else Close();
    }

    private void BackgroundWindow()
    {
        if (OwnedWindows.Any(w => w.IsVisible) || _filePickers > 0) return;
        DismissComposerPopups();
        if (_tray != null) Hide();
        else WindowState = WindowState.Minimized;
        if (_meetingWindow is { Session.IsClosed: false } meeting)
        {
            if (meeting.WindowState == WindowState.Minimized) meeting.WindowState = WindowState.Normal;
            meeting.Activate();
        }
    }

    internal void RestoreWindow() => RestoreWindow(forMessage: false);

    private void RestoreWindow(bool forMessage)
    {
        if (_closed) return;
        _startInTray = false;
        ShowActivated = true;
        if (WindowState == WindowState.Minimized) WindowState = _restoreState;
        if (!IsVisible) Show();
        var target = OwnedWindows.LastOrDefault(w => w.IsVisible) ?? this;
        target.Activate();
        if (forMessage && target == this && !Topmost && OperatingSystem.IsWindows() &&
            this.TryGetPlatformHandle() is { HandleDescriptor: "HWND", Handle: not 0 } hwnd &&
            GetForegroundWindow() != hwnd.Handle)
        {
            // Windows can keep keyboard focus in the other app. HWND_TOP alone can then
            // leave the chat covered. Rejoin the front of the ordinary window stack in
            // the same UI turn, without moving focus or leaving a persistent topmost flag.
            const uint noSize = 0x0001, noMove = 0x0002, noActivate = 0x0010, noOwnerZOrder = 0x0200;
            const uint flags = noSize | noMove | noActivate | noOwnerZOrder;
            const nint topmost = -1, notTopmost = -2;
            try { SetWindowPos(hwnd.Handle, topmost, 0, 0, 0, 0, flags); }
            finally { SetWindowPos(hwnd.Handle, notTopmost, 0, 0, 0, 0, flags); }
        }
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);

    private void OnMessageReceived(ChatMessage message)
    {
        if (_node.IsMuted(message.Room)) return;
        // During a burst only the final popup is visible. Keep direct messages and mentions
        // ahead of passive previews. Each conversation retains its own unread count.
        var popup = _node.ShouldNotify(message);
        lock (_notificationLock)
        {
            if (_queuedMessage != null && _queuedPopup && !popup) return;
            var pending = _queuedMessage != null;
            _queuedMessage = message;
            _queuedPopup = popup;
            if (!pending) Dispatcher.UIThread.Post(ShowQueuedNotification);
        }
    }

    private void ShowQueuedNotification()
    {
        ChatMessage? message;
        bool popup;
        lock (_notificationLock)
        {
            message = _queuedMessage;
            popup = _queuedPopup;
            _queuedMessage = null;
        }
        if (_closed || !_ready || message == null || _node.IsMuted(message.Room)) return;
        // Only newly committed inbound messages reach this point. Sound is independent
        // of whether the room is already visible, hidden in the tray or allowed to open.
        _sound.Notify();
        if (popup)
        {
            if (_room != message.Room || !ReadingRoom) OpenMessage(message.Room);
            return;
        }
        if ((_room == message.Room && ReadingRoom) || _meetingWindow?.IsPresenting == true) return;
        var title = message.Room == ChatNode.Lobby ? "局域网大厅" :
            _node.Groups.FirstOrDefault(g => g.Id == message.Room)?.Name ?? "群聊";
        Alert ??= new MessageAlert(OpenMessage);
        Alert.Present(title, message, _node);
    }

    private void HideMessageAlert() => Alert?.Dismiss();

    private void ResumeNotification()
    {
        if (_pendingRoom is { } room && !DialogOpen && _meetingWindow?.IsPresenting != true) OpenMessage(room);
        else if (_updatePending) OfferWhenReady();
    }

    private void DismissComposerPopups()
    {
        EmojiButton.Flyout?.Hide();
        FlyoutBase.GetAttachedFlyout(MentionButton)?.Hide();
    }

    private void OpenMessage(string room)
    {
        if (_closed) return;
        if (_node.IsMuted(room))
        {
            if (_pendingRoom == room) { _pendingRoom = null; _deferred.Stop(); }
            return;
        }
        HideMessageAlert();
        // Preserve the conversation behind a confirmation and avoid showing private messages on a shared screen.
        if (DialogOpen || _meetingWindow?.IsPresenting == true)
        {
            _pendingRoom = room;
            _deferred.Start();
            if (_meetingWindow?.IsPresenting != true && _filePickers == 0) RestoreWindow();
            return;
        }
        _pendingRoom = null;
        _deferred.Stop();
        DismissComposerPopups();
        if (_room != room || _tab == Shares)
        {
            if (_tab != Chats || !string.IsNullOrEmpty(Search.Text)) SwitchTab(Chats, new RoutedEventArgs());
            SelectRoom(room);
        }
        RestoreWindow(forMessage: true);
        if (_tab == Chats && _people.FirstOrDefault(row => row.Current) is { } selected)
            People.ScrollIntoView(selected);
        if (!BrowsingHistory && !DialogOpen)
        {
            Draft.Focus();
            ScrollToLatestWhenLoaded();
        }
    }
}
