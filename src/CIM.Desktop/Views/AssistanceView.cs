using Avalonia.Interactivity;
using Avalonia.Media;
using CIM.Infrastructure;

namespace CIM.Desktop;

public partial class MeetingWindow
{
    private bool _firstRequest;
    private static readonly IBrush ViewingBadge = Brush.Parse("#EFF5FF"), ActiveBadge = Brush.Parse("#FFECEF");
    private static readonly IBrush ViewingInk = Brush.Parse("#275397"), ActiveInk = Brush.Parse("#BF3041");

    private void SetupAssistance(string name)
    {
        Title = "CIM · 远程控制 · " + name;
        MeetingName.Text = name + " · 远程控制";
        SessionIcon.Kind = StageIcon.Kind = Glyph.Assist;
        ControlCard.IsVisible = ControlHelp.IsVisible = ScreenView.IsVisible = true;
        MeetingTabs.IsVisible = RosterPanel.IsVisible = BoardView.IsVisible = false;
        MicButton.IsVisible = SoundButton.IsVisible = ShareButton.IsVisible = false;
        _firstRequest = IsHost;
    }

    private void ShowAssistanceState(bool pending, bool granted, bool fresh)
    {
        var waiting = IsHost && _roster.Count < 2 && _displayFeed == null;
        var sharing = _displayFeed != null;
        LeaveButton.Content = waiting ? "取消请求" : "结束协助";
        ControlBadge.Background = granted ? ActiveBadge : ViewingBadge;
        ControlTitle.Foreground = granted ? ActiveInk : ViewingInk;
        ControlTitle.Text = granted ? IsHost ? "正在控制" : "好友正在控制" :
            pending ? IsHost ? "等待授权" : "收到控制申请" :
            waiting ? "等待接受" : !sharing ? "等待共享" : IsHost && !fresh ? "连接画面中" : "仅查看";
        ControlHelp.Text = granted ? IsHost ? "中键拖动画面，按 Esc 停止控制" : "按 Ctrl + Alt + F10 紧急停止控制" :
            pending ? IsHost ? "对方选择并允许后，你可以操作指定窗口" : "请在屏幕顶部确认要允许的窗口" :
            sharing ? IsHost ? "对方授权后才能操作" : "可随时从屏幕顶部结束协助" :
            waiting ? "邀请在 30 秒后失效" : "共享画面与操作授权分开确认";

        StopFullControl.IsVisible = _expanded && granted && IsHost;
        ControlButton.IsVisible = IsHost && (pending || granted || fresh);
        ControlButton.Content = granted ? "结束控制" : pending ? "取消申请" : "申请控制";
        ControlButton.IsEnabled = IsHost && (granted || pending || (fresh && Session.CanRequestControl));
        ControlButton.Classes.Set("primary", !pending && !granted);
        ControlButton.Classes.Set("stop", pending || granted);
        AssistShareButton.IsVisible = !IsHost && !sharing;
        AssistShareButton.IsEnabled = MeetingMedia.CanShare && !IsPresenting;

        if (IsHost)
        {
            if (_image != null) return;
            ScreenStatus.Text = waiting ? "等待对方接受邀请" : sharing ? "正在连接画面" : "等待对方共享主屏幕";
            ScreenHelp.Text = waiting ? "对方接受后，还需确认共享屏幕。" :
                sharing ? "收到画面后即可查看。" : "看到画面后，将自动向对方申请一次控制权限。";
        }
        else
        {
            ScreenStatus.Text = !sharing ? "准备共享主屏幕" : pending ? "请切换到需要协助的窗口" : "你正在共享主屏幕";
            ScreenHelp.Text = !sharing ? "请先收起私人窗口和通知。" :
                granted ? "对方只能操作你允许的窗口。切换窗口会停止控制。" :
                pending ? "确认顶部显示的窗口名称，再点击允许。" : "对方现在可以看到你的主屏幕。";
        }
    }

    private void StopControl(object? sender, RoutedEventArgs e)
    {
        if (!Session.IsAssistance || !IsHost || _viewControl == null) return;
        EndViewControl();
        RefreshControl();
    }
}
