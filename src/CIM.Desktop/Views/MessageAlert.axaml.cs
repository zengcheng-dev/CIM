using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CIM.Core;

namespace CIM.Desktop;

public partial class MessageAlert : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly Action<string>? _open;
    internal string Room { get; private set; } = "";

    public MessageAlert()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Dismiss();
        Closed += (_, _) => _timer.Stop();
    }

    internal MessageAlert(Action<string> open) : this() => _open = open;

    internal void Present(string title, ChatMessage message, ChatNode node)
    {
        Room = message.Room;
        GroupTitle.Text = title;
        var summary = Display.Summary(message);
        var photo = AvatarImages.Get(node, message.SenderId);
        DefaultIcon.IsVisible = photo == null;
        SenderPhoto.IsVisible = photo != null;
        SenderPhoto.Background = photo == null ? null : Display.Avatar(message.SenderId, photo);
        Preview.Text = $"{node.DisplayName(message.SenderId, message.SenderName)}：{summary}";
        if (Screens.Primary is { } screen)
        {
            var area = screen.WorkingArea;
            Position = new PixelPoint(area.Right - (int)((Width + 12) * screen.Scaling),
                area.Bottom - (int)((Height + 12) * screen.Scaling));
        }
        if (!IsVisible) Show();
        _timer.Stop();
        _timer.Start();
    }

    internal void Dismiss()
    {
        _timer.Stop();
        if (IsVisible) Hide();
    }

    private void CloseAlert(object? sender, RoutedEventArgs e) => Dismiss();
    private void OpenConversation(object? sender, RoutedEventArgs e) => _open?.Invoke(Room);
}
