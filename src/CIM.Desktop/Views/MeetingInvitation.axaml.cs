using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using CIM.Core;

namespace CIM.Desktop;

public partial class MeetingInvitation : Window
{
    internal MeetingInvite Invite { get; } = null!;
    internal event Action? JoinRequested;

    public MeetingInvitation() => InitializeComponent();

    internal MeetingInvitation(MeetingInvite invite, string host, string? group) : this()
    {
        Invite = invite;
        Caller.Text = host;
        if (invite.IsAssistance)
        {
            Title = "CIM · 远程控制请求";
            Width = 384;
            Height = 266;
            InviteIcon.Kind = Glyph.Assist;
            Scope.Text = $"远程控制请求  ·  {invite.HostId[..8]}";
            Question.Text = "对方请求远程控制你的电脑。";
            Detail.Text = "接受后仅进入协助界面，不会自动共享或授权。\n主动共享后，对方能看到整个主屏幕。请先关闭敏感内容，再从顶部选择窗口并单独授权。你可随时停止。";
            LaterButton.Content = "拒绝";
            JoinNowButton.Content = "接受邀请";
        }
        else Scope.Text = group == null ? $"一对一会议  ·  {invite.HostId[..8]}" : $"群会议  ·  {group}";
        ToolTip.SetTip(Caller, $"{invite.HostName}  ·  {invite.HostId[..8]}");
        ToolTip.SetTip(Scope, Scope.Text);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    internal void Present()
    {
        if (Screens.Primary is { } screen)
        {
            var area = screen.WorkingArea;
            // Leave room below for an ordinary message notification.
            Position = new PixelPoint(Math.Max(area.X, area.Right - (int)((Width + 12) * screen.Scaling)),
                Math.Max(area.Y, area.Bottom - (int)((Height + 110) * screen.Scaling)));
        }
        Show();
    }

    private void JoinNow(object? sender, RoutedEventArgs e) => JoinRequested?.Invoke();
    private void Later(object? sender, RoutedEventArgs e) => Close();
}
