using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CIM.Core;

namespace CIM.Mobile;

public sealed partial class MobileShell
{
    private void Settings()
    {
        var name = Field("Nickname", "输入昵称");
        name.Text = _node.Name;
        name.MaxLength = 24;
        AutomationProperties.SetName(name, "局域网昵称");
        var initial = Label("", 19, Ink, true);
        initial.HorizontalAlignment = HorizontalAlignment.Center;
        var avatar = new Border
        {
            Width = 44, Height = 44, CornerRadius = new(14), HorizontalAlignment = HorizontalAlignment.Left,
            Background = MobileBubble.AvatarColor(_node.Id), Child = initial
        };
        var error = Label("昵称需为 1 到 24 个有效字符", 12, "#B73346");
        void PreviewNickname()
        {
            var text = name.Text?.Trim() ?? "";
            error.IsVisible = !ChatNode.IsValidNickname(text);
            initial.Text = error.IsVisible ? "?" : StringInfo.GetNextTextElement(text).ToUpperInvariant();
        }
        name.TextChanged += (_, _) => PreviewNickname();
        PreviewNickname();
        var soundEnabled = _platform.NotificationSound;
        var sound = new ToggleSwitch
        {
            Name = "NotificationSound", OnContent = "开", OffContent = "关", IsChecked = soundEnabled,
            HorizontalAlignment = HorizontalAlignment.Right, MinHeight = 44
        };
        AutomationProperties.SetName(sound, "新消息提示音");
        var general = new StackPanel
        {
            Margin = new(0, 8, 0, 0), Spacing = 11,
            Children =
            {
                new Grid
                {
                    ColumnDefinitions = new("*,Auto"), Children =
                    {
                        Label("昵称", 15, Ink, true), Place(Label("设备 ID  " + _node.Id[..8], 12, Muted), 1)
                    }
                },
                new Grid { ColumnDefinitions = new("56,*"), Children = { avatar, Place(name, 1) } },
                error,
                new Border { Height = 1, Background = Brush.Parse("#E7EDF4"), Margin = new(0, 3, 0, 0) },
                new Grid
                {
                    ColumnDefinitions = new("30,*,Auto"), Children =
                    {
                        MobileIcon.Make("bell", 20, Blue), Place(Label("新消息提示音"), 1), Place(sound, 2)
                    }
                }
            }
        };
        var about = AboutPanel();
        var pages = new Grid { Children = { general, about } };
        var generalLabel = Label("常规");
        var aboutLabel = Label("关于与权限");
        var generalTab = Tap("GeneralTab", "常规", generalLabel);
        var aboutTab = Tap("AboutTab", "关于与权限", aboutLabel);
        generalTab.HorizontalAlignment = aboutTab.HorizontalAlignment = HorizontalAlignment.Stretch;
        var tabs = new Grid
        {
            ColumnDefinitions = new("*,6,*"), Margin = new(0, 3, 0, 0),
            Children = { generalTab, Place(aboutTab, 2) }
        };
        var selected = Brush.Parse("#E8F2FF");
        var activeInk = Brush.Parse(Blue);
        var ink = Brush.Parse(Ink);
        void Select(bool showAbout)
        {
            general.IsVisible = !showAbout;
            about.IsVisible = showAbout;
            generalTab.Background = showAbout ? Brushes.White : selected;
            aboutTab.Background = showAbout ? selected : Brushes.White;
            generalLabel.Foreground = showAbout ? ink : activeInk;
            aboutLabel.Foreground = showAbout ? activeInk : ink;
            generalLabel.FontWeight = showAbout ? FontWeight.Normal : MobileFont.Emphasis;
            aboutLabel.FontWeight = showAbout ? MobileFont.Emphasis : FontWeight.Normal;
        }
        Select(false);
        var cancel = Tap("CancelSettings", "取消", Label("取消", 16), CloseSheet);
        cancel.HorizontalAlignment = HorizontalAlignment.Stretch;
        cancel.Background = Brush.Parse("#F1F4F9");
        var save = Primary("SaveSettings", "保存", () =>
        {
            var nickname = name.Text?.Trim() ?? "";
            if (!ChatNode.IsValidNickname(nickname))
            {
                Select(false);
                PreviewNickname();
                name.Focus();
                name.BringIntoView();
                return;
            }
            try
            {
                // Avoid rewriting SQLite and broadcasting a rename for a sound-only edit.
                if (nickname != _node.Name) _node.Rename(nickname);
                if (sound.IsChecked != soundEnabled) _platform.NotificationSound = sound.IsChecked == true;
                CloseSheet();
            }
            catch (Exception) { Notify("设置未能保存，请稍后重试。"); }
        });
        var actions = new Grid { ColumnDefinitions = new("*,10,*"), Children = { cancel, Place(save, 2) } };
        var scroll = ShowSheet("设置", pages, tabs: tabs, actions: actions);
        generalTab.Click += (_, _) => { Select(false); scroll.ScrollToHome(); };
        aboutTab.Click += (_, _) => { Select(true); scroll.ScrollToHome(); };
    }

    private static StackPanel AboutPanel()
    {
        static TextBlock Info(string text) => new()
        {
            Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse(Muted), FontSize = 13, LineHeight = 20
        };
        var version = typeof(MobileShell).Assembly.GetName().Version?.ToString(3);
        return new StackPanel
        {
            Spacing = 8, Margin = new(0, 6, 0, 4), Children =
            {
                Label($"CIM  {version}", 16, Ink, true),
                Label("局域网权限", 14, Ink, true),
                Info("用于发现同一网络中的成员、聊天和收发文件。"),
                Label("本机数据", 14, Ink, true),
                Info("聊天记录和自动接收的附件仅保存在本机，卸载应用时会一并删除。")
            }
        };
    }
}
