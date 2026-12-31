using System.Net;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Core;
using CIM.Infrastructure;
using SkiaSharp;

namespace CIM.Mobile.Tests;

internal static partial class Program
{
    private static void TestProfiles(string directory)
    {
        var root = Directory.CreateDirectory(Path.Combine(directory, "profiles")).FullName;
        var previews = Environment.GetEnvironmentVariable("CIM_PREVIEW_DIR");
        var store = new ChatStore(root);
        var network = new ContactNetwork();
        var id = new string('E', 64);
        const string nickname = "林晓悦", alias = "小悦 · 设计组";
        store.SaveContact(new Contact(id, nickname, Relationship.Friend));
        store.SaveAvatar(id, Landscape(false));
        var node = new ChatNode(store, network, (_, _, _) => network);
        var platform = new Platform();
        var window = new Window { Width = 390, Height = 812 };
        IEnumerable<T> Visible<T>() where T : Control =>
            window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
        T Get<T>(string name) where T : Control => Visible<T>().Single(c => c.Name == name);
        void Click(string name)
        {
            var button = Get<Button>(name);
            if (!button.IsEnabled) throw new Exception($"按钮不可用 {name}");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
        void Render(string? name = null)
        {
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame() ?? throw new Exception("头像界面未绘制");
            if (name == null || string.IsNullOrWhiteSpace(previews)) return;
            Directory.CreateDirectory(previews);
            frame.Save(Path.Combine(previews, $"mobile-{name}.png"));
        }
        string ImageFile()
        {
            var file = Path.Combine(root, Guid.NewGuid().ToString("N") + ".jpg");
            File.WriteAllBytes(file, Landscape(true));
            return file;
        }
        void Pick()
        {
            var file = ImageFile();
            platform.AvatarSelection = Task.FromResult<string?>(file);
            Click("ChooseAvatar");
            Wait(() => !File.Exists(file) && Get<Button>("SaveSettings").IsEnabled);
            if (Get<Border>("AvatarPreview").Background is not ImageBrush)
                throw new Exception("头像未在设置中预览");
        }
        try
        {
            node.Start("小夏");
            var peer = new Peer(id, nickname, IPAddress.Loopback, 1234);
            network.ObserveAuthenticated(peer);
            void Add(string room, bool mine, string text) =>
                store.Append(new ChatMessage(Guid.NewGuid().ToString("N"), room, mine ? node.Id : id,
                    mine ? node.Name : nickname, DateTimeOffset.Now, text), false);
            Add(ChatNode.Lobby, false, "明天十点，会议室见。");
            Add(id, false, "新的海报方案看过了吗？");
            Add(id, true, "看过了，蓝色那版很合适。");
            Add(id, false, "好，那我整理一下发给大家。");
            using var shell = new MobileShell(node, platform);
            window.Content = shell;
            window.Show();
            Render();
            if (Visible<Control>().Any(t => t.Name == "PeerDevice")) throw new Exception("旧客户端不应显示设备图标");
            window.Width = 320;
            network.ObserveAuthenticated(peer with { Device = DeviceKind.AndroidTablet });
            Render();
            var device = Get<Desktop.LineIcon>("PeerDevice");
            if (device.Kind != Desktop.Glyph.Tablet || AutomationProperties.GetName(device) != "Android 平板" ||
                device.TranslatePoint(default, window)!.Value.X + device.Bounds.Width > window.Width)
                throw new Exception("窄屏私聊列表设备显示错误");
            shell.OpenRoom(id);
            Render();
            if (Get<TextBlock>("ChatStatus").Text?.Contains("Android 平板") != true)
                throw new Exception("私聊标题未显示设备");
            network.Leave(id);
            Render();
            if (Get<TextBlock>("ChatStatus").Text?.StartsWith("离线") != true || !shell.GoBack())
                throw new Exception("设备离线状态未及时更新");
            Render();
            if (Visible<Control>().Any(t => t.Name == "PeerDevice")) throw new Exception("离线会话仍有设备图标");
            network.ObserveAuthenticated(peer);
            window.Width = 390;
            Render();
            Click("Settings");
            var late = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            platform.AvatarSelection = late.Task;
            Click("ChooseAvatar");
            if (!shell.GoBack()) throw new Exception("选择头像时不能关闭设置");
            var stale = ImageFile();
            late.SetResult(stale);
            Wait(() => !File.Exists(stale));
            Click("Settings");
            Pick();
            Click("CancelSettings");
            if (node.Avatar(node.Id) != null) throw new Exception("取消后仍保存了头像");
            Click("Settings");
            Pick();
            Render("avatar");
            window.Width = 1024;
            window.Height = 680;
            Click("AboutTab");
            Render();
            var installed = typeof(MobileShell).Assembly.GetName().Version!;
            var upgrade = new Version(installed.Major, installed.Minor, installed.Build + 1);
            var installs = 0;
            var candidate = new MobileUpdate(upgrade, 1048576, (progress, token) =>
            {
                token.ThrowIfCancellationRequested();
                progress.Report(100);
                installs++;
                return Task.CompletedTask;
            });
            platform.CheckUpdate = (version, _) => version == installed
                ? Task.FromResult<MobileUpdate?>(candidate)
                : throw new Exception("Android 检查更新时应使用已安装版本");
            if (Visible<Button>().Any(b => b.Name == "DownloadUpdate") ||
                Visible<TextBlock>().Any(b => b.Name == "UpdateStatus"))
                throw new Exception("切换关于页不应自行下载");
            Render("about-tablet");
            window.Width = 320;
            window.Height = 650;
            Render("about");
            if (Get<Button>("ProjectRepository").Bounds.Width < 200 ||
                Get<Button>("CheckUpdates").Bounds.Width < 72)
                throw new Exception("窄屏下关于页的 GitHub 或更新按钮被挤压");
            Click("ProjectRepository");
            if (platform.Browser.Single().AbsoluteUri != "https://github.com/zengcheng-dev/CIM")
                throw new Exception("移动端 GitHub 链接错误");
            platform.Browser.Clear();
            Click("CheckUpdates");
            if (Get<TextBlock>("UpdateStatus").Text?.Contains(upgrade.ToString()) != true || installs != 0)
                throw new Exception("确认前不应下载更新");
            Click("DownloadUpdate");
            if (installs != 1 || platform.Browser.Count != 0 ||
                !Get<TextBlock>("UpdateStatus").Text!.Contains("系统安装器"))
                throw new Exception("应由客户端校验下载，并交给系统安装器");
            var interrupted = new TaskCompletionSource();
            platform.CheckUpdate = (_, _) => Task.FromResult<MobileUpdate?>(candidate with
            {
                InstallAsync = async (progress, token) =>
                {
                    progress.Report(43);
                    using var registration = token.Register(() => interrupted.TrySetCanceled(token));
                    await interrupted.Task;
                }
            });
            Click("CheckUpdates");
            Click("DownloadUpdate");
            if (Get<Button>("CheckUpdates").IsEnabled || !Get<TextBlock>("UpdateStatus").Text!.Contains("43%"))
                throw new Exception("更新期间应显示下载进度并阻止重复点击");
            Click("CancelUpdate");
            Wait(() => Get<Button>("CheckUpdates").IsEnabled);
            if (!interrupted.Task.IsCanceled || installs != 1) throw new Exception("取消下载后不应继续安装");
            platform.CheckUpdate = (_, _) => Task.FromResult<MobileUpdate?>(null);
            Click("CheckUpdates");
            if (Get<TextBlock>("UpdateStatus").Text != "已是最新版本。" || Visible<Button>().Any(b => b.Name == "DownloadUpdate"))
                throw new Exception("重复检查后仍显示过期下载入口");
            Click("GeneralTab");
            if (Get<Border>("AvatarPreview").Background is not ImageBrush || node.Avatar(node.Id) != null)
                throw new Exception("旋转或切换设置导致头像草稿丢失或提前保存");
            Click("SaveSettings");
            if (node.Avatar(node.Id) is not { Length: > 0 and <= 24576 }) throw new Exception("头像未压缩保存");
            shell.OpenRoom(id);
            Get<TextBox>("Draft").Text = "保留聊天草稿";
            Render();
            if (Visible<Border>().Count(b => b.Name == "MessageAvatar" && b.Background is ImageBrush) != 3)
                throw new Exception("聊天气泡没有显示本人与好友头像");
            Click("SetRemark");
            var remark = Get<TextBox>("Remark");
            remark.Text = alias;
            window.Width = 390;
            window.Height = 812;
            Render("remark");
            if (remark.MaxLength != 32 || remark.Text != alias || node.Remark(id) != "")
                throw new Exception("备注草稿或长度限制异常");
            Click("CancelRemark");
            if (node.Remark(id) != "") throw new Exception("取消后写入了备注");
            Click("SetRemark");
            Get<TextBox>("Remark").Text = alias;
            Click("SaveRemark");
            Wait(() => Get<TextBlock>("ChatTitle").Text == alias);
            if (node.GetContact(id).Name != nickname || store.Messages(id)[0].SenderName != nickname ||
                Get<TextBox>("Draft").Text != "保留聊天草稿")
                throw new Exception("备注更改了原昵称、消息作者或聊天草稿");
            Render("avatar-chat");
            Click("FindHistory");
            Wait(() => Visible<TextBlock>().Any(t => t.Text == alias));
            if (!shell.GoBack() || !shell.GoBack()) throw new Exception("无法从备注会话查找返回");
            Click("TabContacts");
            foreach (var term in new[] { nickname, "设计组", id[..8] })
            {
                Get<TextBox>("Search").Text = term;
                Render();
                if (!Visible<TextBlock>().Any(t => t.Text == alias)) throw new Exception("无法按昵称、备注或 ID 搜索");
            }
            Get<TextBox>("Search").Text = "";
            shell.ReceiveShare("晚点确认。", []);
            Get<TextBox>("ShareSearch").Text = nickname;
            Render();
            if (!Get<Button>("ShareRecipient").GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == alias))
                throw new Exception("转发时无法通过原昵称找到设置过备注的好友");
            shell.GoBack();
            Click("TabChats");
            shell.OpenRoom(ChatNode.Lobby);
            Render();
            if (!Visible<TextBlock>().Any(t => t.Text == alias)) throw new Exception("大厅未显示发送人的备注");
            shell.OpenRoom(id);
            Click("SetRemark");
            Click("ClearRemark");
            Click("SaveRemark");
            Wait(() => Get<TextBlock>("ChatTitle").Text == nickname);
            shell.GoBack();
            Click("Settings");
            Click("RemoveAvatar");
            Click("CancelSettings");
            if (node.Avatar(node.Id) == null) throw new Exception("取消移除头像无效");
            Click("Settings");
            Click("RemoveAvatar");
            Click("SaveSettings");
            if (node.Avatar(node.Id) != null) throw new Exception("移除头像未保存");
            platform.CheckUpdate = (_, _) => Task.FromException<MobileUpdate?>(new IOException("模拟离线"));
            Complete(shell.CheckUpdatesOnStartupAsync());
            if (Visible<Button>().Any(b => b.Name == "DownloadUpdate") || installs != 1)
                throw new Exception("启动时离线不应中断聊天或下载");
            platform.CheckUpdate = (_, _) => Task.FromResult<MobileUpdate?>(candidate);
            Complete(shell.CheckUpdatesOnStartupAsync());
            if (installs != 1 || platform.Browser.Count != 0)
                throw new Exception("启动检查不能自动安装或打开浏览器");
            Click("Settings");
            Click("AboutTab");
            if (!Get<TextBlock>("UpdateStatus").Text!.Contains(upgrade.ToString()) || !Get<Button>("DownloadUpdate").IsVisible)
                throw new Exception("启动检查发现的更新没有出现在关于页");
            Click("CancelSettings");
            Console.WriteLine("通过  手机启动与手动检查、取消下载、确认安装和 GitHub 仓库入口");
            Console.WriteLine("通过  本地备注和搜索、头像选择与移除、旋转取消、临时副本清理");
        }
        finally
        {
            window.Close();
            node.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static byte[] Landscape(bool blue)
    {
        using var image = new SKBitmap(128, 128);
        using var canvas = new SKCanvas(image);
        using var paint = new SKPaint { IsAntialias = true, Color = SKColors.Cornsilk };
        canvas.Clear(SKColor.Parse(blue ? "#95D3FE" : "#FFC7A2"));
        canvas.DrawCircle(blue ? 85 : 43, 41, 21, paint);
        paint.Color = SKColor.Parse(blue ? "#527EBF" : "#DC7E6F");
        canvas.DrawCircle(25, 142, 81, paint);
        paint.Color = SKColor.Parse(blue ? "#224681" : "#793F5D");
        canvas.DrawCircle(127, 172, 93, paint);
        using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 88);
        return jpeg.ToArray();
    }
}
