using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CIM.Core;

namespace CIM.Mobile;

public sealed partial class MobileShell
{
    private void EditRemark(string id)
    {
        if (_disposed || _sheet.IsVisible || id == _node.Id || id == ChatNode.Lobby || ChatNode.IsGroup(id)) return;
        var nickname = _node.Online.GetValueOrDefault(id)?.Name ?? _node.GetContact(id).Name;
        var contact = MakeRow(new Entry(id, nickname, "设备 ID  " + id[..8], Avatar: _node.Avatar(id)), () => { });
        contact.IsHitTestVisible = contact.Focusable = false;
        var text = Field("Remark", "输入备注名");
        text.MaxLength = 32;
        text.Text = _node.Remark(id);
        AutomationProperties.SetName(text, "备注名");
        var clear = Tap("ClearRemark", "清空备注", MobileIcon.Make("close", 17), () => { text.Text = ""; text.Focus(); });
        clear.IsVisible = !string.IsNullOrEmpty(text.Text);
        text.TextChanged += (_, _) => clear.IsVisible = !string.IsNullOrEmpty(text.Text);
        text.InnerRightContent = clear;
        var body = new StackPanel { Spacing = 9, Children =
        {
            contact, text, Label("仅本机可见，清空后显示原昵称", 13, Muted)
        }};
        var save = Primary("SaveRemark", "保存", () =>
        {
            try
            {
                _node.SetRemark(id, text.Text?.Trim() ?? "");
                CloseSheet();
            }
            catch (ArgumentException ex) { Notify(ex.Message); }
            catch (Exception) { Notify("备注未能保存，请重试。"); }
        });
        var cancel = Tap("CancelRemark", "取消", Label("取消", 16), CloseSheet);
        cancel.HorizontalAlignment = HorizontalAlignment.Stretch;
        cancel.Background = Brush.Parse("#F1F4F9");
        ShowSheet("设置备注", body, actions: new Grid { ColumnDefinitions = new("*,10,*"), Children = { cancel, Place(save, 2) } });
    }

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
            Name = "AvatarPreview", Width = 62, Height = 62, CornerRadius = new(19), HorizontalAlignment = HorizontalAlignment.Left,
            Background = MobileBubble.AvatarColor(_node.Id), Child = initial
        };
        var initialPhoto = _node.Avatar(_node.Id);
        var photo = initialPhoto;
        Bitmap? preview = null;
        var selectPhoto = Tap("ChooseAvatar", "更换头像", Label("更换头像", 15, Blue, true));
        selectPhoto.Background = Brush.Parse("#EBF3FF");
        selectPhoto.Padding = new(13, 0);
        var removePhoto = Tap("RemoveAvatar", "移除头像", Label("移除", 14, Muted));
        var portrait = Tap("AvatarButton", "从相册选择头像", avatar);
        void PreviewPhoto(Bitmap? image)
        {
            avatar.Child = image == null ? initial : null;
            avatar.Background = image == null ? MobileBubble.AvatarColor(_node.Id)
                : new ImageBrush(image) { Stretch = Stretch.UniformToFill };
            removePhoto.IsVisible = photo != null;
        }
        PreviewPhoto(AvatarImages.Get(_node, _node.Id));
        removePhoto.Click += (_, _) =>
        {
            photo = null;
            PreviewPhoto(null);
            preview?.Dispose();
            preview = null;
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
        var notifications = Tap("NotificationSettings", "系统通知设置", new Grid
        {
            ColumnDefinitions = new("30,*,Auto"), Children =
            {
                MobileIcon.Make("settings", 20, Blue), Place(Label("系统通知设置"), 1),
                Place(Label("权限与横幅 ›", 13, Blue), 2)
            }
        }, () =>
        {
            if (!_platform.OpenNotificationSettings()) Notify("请在系统设置中打开 CIM 的通知权限。");
        });
        notifications.HorizontalAlignment = notifications.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var general = new StackPanel
        {
            Margin = new(0, 8, 0, 0), Spacing = 11,
            Children =
            {
                new Grid { ColumnDefinitions = new("62,14,*"), Children =
                {
                    portrait, Place(new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children =
                    {
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { selectPhoto, removePhoto } },
                        Label("保存后局域网成员可见", 12, Muted)
                    }}, 2)
                }},
                new Grid
                {
                    ColumnDefinitions = new("*,Auto"), Children =
                    {
                        Label("昵称", 15, Ink, true), Place(Label("设备 ID  " + _node.Id[..8], 12, Muted), 1)
                    }
                },
                name,
                error,
                new Border { Height = 1, Background = Brush.Parse("#E7EDF4"), Margin = new(0, 3, 0, 0) },
                new Grid
                {
                    ColumnDefinitions = new("30,*,Auto"), Children =
                    {
                        MobileIcon.Make("bell", 20, Blue), Place(Label("新消息提示音"), 1), Place(sound, 2)
                    }
                },
                notifications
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
                if (photo != initialPhoto) _node.SetAvatar(photo);
                if (nickname != _node.Name) _node.Rename(nickname);
                if (sound.IsChecked != soundEnabled) _platform.NotificationSound = sound.IsChecked == true;
                CloseSheet();
            }
            catch (Exception) { Notify("设置未能保存，请稍后重试。"); }
        });
        var actions = new Grid { ColumnDefinitions = new("*,10,*"), Children = { cancel, Place(save, 2) } };
        var scroll = ShowSheet("设置", pages, tabs: tabs, actions: actions);
        var sheet = _sheet.Child;
        var revision = _revision;
        bool Current() => !_disposed && revision == _revision && sheet == _sheet.Child;
        async void Choose(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
        {
            if (!Current() || !save.IsEnabled) return;
            save.IsEnabled = removePhoto.IsEnabled = selectPhoto.IsEnabled = portrait.IsEnabled = false;
            string? path = null;
            try
            {
                path = await _platform.PickAvatarAsync();
                if (path == null || !Current()) return;
                var jpeg = await AvatarImages.PrepareAsync(path);
                if (!Current()) return;
                var bitmap = AvatarImages.Decode(jpeg) ?? throw new InvalidOperationException("无法读取头像，请重新选择图片。");
                photo = jpeg;
                PreviewPhoto(bitmap);
                preview?.Dispose();
                preview = bitmap;
            }
            catch (Exception ex)
            {
                if (Current()) Notify(ex is InvalidOperationException ? ex.Message : "无法读取头像，请重新选择图片。");
            }
            finally
            {
                if (path != null) DeleteTemporaryFiles([path]);
                if (Current()) save.IsEnabled = removePhoto.IsEnabled = selectPhoto.IsEnabled = portrait.IsEnabled = true;
            }
        }
        selectPhoto.Click += Choose;
        portrait.Click += Choose;
        scroll.DetachedFromVisualTree += (_, _) =>
        {
            preview?.Dispose();
            preview = null;
        };
        generalTab.Click += (_, _) => { Select(false); scroll.ScrollToHome(); };
        aboutTab.Click += (_, _) => { Select(true); scroll.ScrollToHome(); };
    }

    private StackPanel AboutPanel()
    {
        static TextBlock Info(string text) => new()
        {
            Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse(Muted), FontSize = 13, LineHeight = 20
        };
        var version = typeof(MobileShell).Assembly.GetName().Version!;
        var check = Tap("CheckUpdates", "检查更新", Label("检查更新", 14, Blue, true));
        check.Background = Brush.Parse("#EBF3FF");
        check.Padding = new(12, 0);
        var status = Info("");
        status.Name = "UpdateStatus";
        status.IsVisible = false;
        Uri? available = null;
        var download = Primary("DownloadUpdate", "下载 APK", async () =>
        {
            if (_disposed || available == null || !check.IsEnabled) return;
            check.IsEnabled = false;
            try { await _platform.OpenWebLinkAsync(available); }
            catch (Exception) { if (!_disposed) status.Text = "无法打开浏览器，请稍后重试。"; }
            finally { check.IsEnabled = true; }
        });
        download.IsVisible = false;
        var panel = new StackPanel
        {
            Spacing = 8, Margin = new(0, 6, 0, 4), Children =
            {
                new Grid { ColumnDefinitions = new("*,Auto"), Children =
                {
                    Label($"CIM  {version.ToString(3)}", 16, Ink, true), Place(check, 1)
                }},
                status, download,
                Label("局域网权限", 14, Ink, true),
                Info("用于发现同一网络中的成员、聊天和收发文件。"),
                Label("共享下载", 14, Ink, true),
                Info("文件保存到系统“下载”。允许通知后，可从通知栏直接打开。"),
                Label("本机数据", 14, Ink, true),
                Info("聊天记录和自动接收的附件仅保存在本机，卸载应用时会一并删除。")
            }
        };
        CancellationTokenSource? pending = null;
        panel.DetachedFromVisualTree += (_, _) => pending?.Cancel();
        check.Click += async (_, _) =>
        {
            if (_disposed || pending != null) return;
            using var work = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            pending = work;
            available = null;
            check.IsEnabled = download.IsVisible = false;
            status.Text = "正在从 GitHub 检查更新…";
            status.IsVisible = true;
            try
            {
                var result = await _platform.CheckUpdateAsync(version, work.Token);
                if (work.IsCancellationRequested) return;
                if (result is { } update)
                {
                    status.Text = $"发现新版本 CIM {update.Version}。确认后将用浏览器从 GitHub 下载，请自行安装。";
                    available = update.Download;
                    download.IsVisible = true;
                }
                else status.Text = "已是最新版本。";
            }
            catch (Exception ex)
            {
                if (!work.IsCancellationRequested) status.Text = $"检查更新失败。{ex.Message}";
            }
            finally
            {
                pending = null;
                check.IsEnabled = true;
            }
        };
        return panel;
    }
}
