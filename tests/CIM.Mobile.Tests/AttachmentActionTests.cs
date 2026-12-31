using System.IO.Compression;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Core;

namespace CIM.Mobile.Tests;

internal static partial class Program
{
    // Two real chat nodes transfer synthetic files. The installer, external
    // viewer and public Downloads directory are all represented by Platform.
    private static void TestAttachmentActions(ChatNode node, ChatNode peer, string directory)
    {
        var platform = new Platform();
        using var shell = new MobileShell(node, platform);
        var window = new Window { Width = 390, Height = 812, Content = shell };
        IEnumerable<T> Visible<T>() where T : Control =>
            window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);
        bool Has(string name) => Visible<Button>().Any(b => b.Name == name);
        Button ButtonNamed(string name) => Visible<Button>().Single(b => b.Name == name);
        void Render()
        {
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame() ?? throw new Exception("附件菜单未渲染");
        }
        void Press(Button button, bool hold = false)
        {
            Render();
            var center = new Point(button.Bounds.Width / 2, button.Bounds.Height / 2);
            var hit = button.TranslatePoint(center, window) ?? throw new Exception("附件按钮已离开视图");
            window.MouseDown(hit, MouseButton.Left);
            if (hold) button.RaiseEvent(new HoldingRoutedEventArgs(HoldingState.Started, center, PointerType.Touch));
            window.MouseUp(hit, MouseButton.Left);
            Render();
        }
        (Button Card, string Archive) Receive(string file)
        {
            var opens = platform.OpenAttempts;
            var exports = platform.DownloadAttempts;
            Complete(peer.SendFileAsync(node.Id, file));
            ChatMessage Last() => node.History.Messages(peer.Id).Last();
            Wait(() => Last() is { LocalPath: not null, Delivery.State: DeliveryState.Saved } saved &&
                saved.FileName == Path.GetFileName(file));
            var archive = Last().LocalPath!;
            var label = file.EndsWith(".png") ? "图片" : Path.GetFileName(file);
            Wait(() => Visible<Button>().LastOrDefault(b => b.Name == "Attachment") is { } button &&
                AutomationProperties.GetName(button) == label);
            Render();
            var card = Visible<Button>().Last(b => b.Name == "Attachment");
            card.BringIntoView();
            Render();
            if (archive == file || !File.Exists(archive) || platform.OpenAttempts != opens ||
                platform.DownloadAttempts != exports || Has("OpenApk") || Has("SaveAttachment"))
                throw new Exception("附件自动接收后未归档，或未经点按便打开、导出或弹出菜单");
            return (card, archive);
        }
        void Save(string file)
        {
            var opens = platform.OpenAttempts;
            var attempts = platform.DownloadAttempts;
            Press(ButtonNamed("SaveAttachment"));
            Wait(() => Has("OpenDownload"));
            var download = platform.Downloads.Last();
            if (platform.DownloadAttempts != attempts + 1 || platform.OpenAttempts != opens ||
                platform.OpenedDownload != null || !download.Value.AsSpan().SequenceEqual(File.ReadAllBytes(file)) ||
                download.Key.Name != Path.GetFileName(file))
                throw new Exception("保存附件时误打开、重复保存或导出内容与原件不符");
            Press(ButtonNamed("DismissDownload"));
        }
        try
        {
            window.Show();
            shell.OpenRoom(peer.Id);
            Render();
            var apk = Path.Combine(directory, "合成安装包.APK");
            File.WriteAllText(apk, "仅测试文件交互，不含可执行内容");
            var (card, archive) = Receive(apk);
            Press(card);
            if (!Has("OpenApk") || !Has("SaveAttachment") || platform.OpenAttempts != 0 ||
                platform.DownloadAttempts != 0 ||
                !Visible<TextBlock>().Any(t => t.Text == "请确认发送人和应用来源可信") || !shell.GoBack())
                throw new Exception("点按 APK 未先提供打开、保存和取消选择");
            Render();
            if (Has("OpenApk") || platform.OpenAttempts != 0 || platform.DownloadAttempts != 0)
                throw new Exception("取消后仍打开或导出了安装包");
            Press(card);
            Save(apk);
            Press(card);
            Press(ButtonNamed("OpenApk"));
            if (platform.OpenAttempts != 1 || platform.Opened != archive || platform.DownloadAttempts != 1 ||
                Has("OpenApk") || !File.Exists(archive))
                throw new Exception("明确打开 APK 时未使用已归档原件");

            foreach (var name in new[] { "移动清单.txt", "预览图.png", "片段.mp4", "语音.mp3",
                         "压缩文件.zip", "使用说明", "材质数据.cimdata", "长按安装包.apk" })
            {
                var file = Path.Combine(directory, name);
                if (name.EndsWith(".png")) WriteChart(file);
                else if (name.EndsWith(".zip"))
                {
                    using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
                    using var writer = new StreamWriter(zip.CreateEntry("合成内容.txt").Open());
                    writer.Write("测试保存 ZIP 文件");
                }
                else File.WriteAllText(file, "合成附件 " + name);
                var (attachment, path) = Receive(file);
                if (name.EndsWith(".png"))
                    Wait(() => attachment.GetVisualDescendants().OfType<Image>().Any(image => image.Source != null));
                int before = platform.OpenAttempts;
                Press(attachment, hold: true);
                if (!Has("SaveAttachment") || !Has("ForwardMessage") || !Has("ShareOutside") ||
                    Has("OpenApk") || platform.OpenAttempts != before)
                    throw new Exception($"长按 {name} 未提供保存、分享与转发，或松开时误打开");
                Save(file);
                Press(attachment);
                if (name.EndsWith(".apk"))
                {
                    if (!Has("OpenApk") || platform.OpenAttempts != before || !shell.GoBack())
                        throw new Exception("长按导出后再次点按 APK 跳过了安装确认");
                    continue;
                }
                if (platform.OpenAttempts != before + 1 || platform.Opened != path ||
                    Has("OpenApk") || Has("SaveAttachment") || !File.Exists(path))
                    throw new Exception($"普通附件点按未直接打开归档文件 {name}");
            }
            Console.WriteLine("通过  APK 确认与取消，图片、音视频、ZIP、无扩展名和自定义格式单击打开，各类附件长按保存");
        }
        finally { window.Close(); }
    }
}
