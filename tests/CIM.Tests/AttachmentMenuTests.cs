using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Core;
using CIM.Desktop;

namespace CIM.Tests;

internal static class AttachmentMenuTests
{
    private static readonly string[] Saved = ["复制文件", "复制文件路径", "打开所在文件夹", "另存为…"];

    internal static IReadOnlyDictionary<string, MenuItem> Verify(MainWindow window, Bubble photo, string directory)
    {
        CheckPhoto(window, photo);
        var menu = ExpectMenu(window, photo, ["查看大图", .. Saved]);

        // Reuse the live chat template with synthetic transfer states. The only document
        // launches go to a mock, never the system shell.
        Bubble FileRow(string name) => new(photo.Message with
        {
            Id = Guid.NewGuid().ToString("N"), FileName = name, LocalPath = Path.Combine(directory, name)
        }, false);
        var document = FileRow("本周计划.txt");
        File.WriteAllText(document.Message.LocalPath!, "本周计划");
        var executable = FileRow("安装包.EXE");
        var documentMenu = ExpectMenu(window, document, ["打开", .. Saved]);
        ExpectMenu(window, executable, Saved);
        if (VideoPreviewWindow.IsSupported) ExpectMenu(window, FileRow("分享片段.mp4"), ["播放视频", .. Saved]);

        var message = photo.Message with { Id = Guid.NewGuid().ToString("N"), LocalPath = null, Delivery = default };
        var downloading = new Bubble(message, false, new(message, FileReceiveState.Queued, 0));
        var text = new Bubble(message with { Id = Guid.NewGuid().ToString("N"), FileName = null, Size = 0,
            Text = "可选中的纯文本" }, true);
        ObservableCollection<Bubble> messages = [downloading, document, executable, text];
        var rows = new ItemsControl
        {
            ItemTemplate = window.FindControl<ItemsControl>("Messages")!.ItemTemplate,
            ItemsSource = messages
        };
        var fixture = new Window { Content = rows, ShowActivated = false, Width = 560, Height = 500 };
        try
        {
            fixture.Show();
            foreach (var state in new[] { FileReceiveState.Queued, FileReceiveState.Receiving,
                         FileReceiveState.Failed, FileReceiveState.Cancelled })
            {
                downloading.UpdateTransfer(new FileReceiveUpdate(message, state, 38,
                    state == FileReceiveState.Failed ? $"无法读取临时文件 {photo.Message.LocalPath}" : null));
                Dispatcher.UIThread.RunJobs();
                using var frame = fixture.CaptureRenderedFrame() ?? throw new Exception("附件卡片未渲染");
                CheckPhoto(fixture, downloading);
                var busy = state is FileReceiveState.Queued or FileReceiveState.Receiving;
                var progress = rows.GetVisualDescendants().OfType<ProgressBar>()
                    .Single(p => ReferenceEquals(p.DataContext, downloading));
                if (progress.IsEffectivelyVisible != busy || progress.Value != 38)
                    throw new Exception("文件卡片未按接收状态更新进度");
                ExpectMenu(window, downloading, [busy ? "取消下载" : "重试"]);
            }
            var controls = rows.GetVisualDescendants().OfType<Control>()
                .Where(c => ReferenceEquals(c.DataContext, text)).ToArray();
            if (controls.OfType<SelectableTextBlock>().SingleOrDefault() is not { IsEffectivelyVisible: true } body ||
                body.Text != text.Message.Text || controls.Any(c => c is AudioBubble or AttachmentThumbnail or ProgressBar))
                throw new Exception("纯文字气泡应保留文字选择能力且不创建隐藏的媒体控件");
            // Download completion replaces a card with a preview. Switching back must
            // detach the thumbnail without re-creating unaffected text rows.
            messages[0] = new Bubble(photo.Message with { Id = message.Id }, false);
            Dispatcher.UIThread.RunJobs();
            var thumbnail = rows.GetVisualDescendants().OfType<AttachmentThumbnail>().Single();
            if (!thumbnail.IsEffectivelyVisible) throw new Exception("图片保存后没有切换到缩略图");
            messages[0] = downloading;
            Dispatcher.UIThread.RunJobs();
            if (thumbnail.IsAttachedToVisualTree() || thumbnail.Child != null || !body.IsAttachedToVisualTree())
                throw new Exception("替换消息时未释放缩略图或重建了无关的文字气泡");
            var fileControls = CheckCard(fixture, document);
            var title = fileControls.OfType<TextBlock>().FirstOrDefault(t => t.Text == document.Message.FileName);
            var button = title?.GetVisualAncestors().OfType<Button>().FirstOrDefault();
            if (button == null || !button.IsEffectivelyEnabled)
                throw new Exception("已保存的普通文档没有可点击的文件卡片");
            CheckCard(fixture, executable);
            CheckDocumentActions(window, document.Message.LocalPath!, button, documentMenu["打开"]);
        }
        finally { fixture.Close(); }
        return menu;
    }

    private static void CheckDocumentActions(MainWindow window, string path, Button card, MenuItem open)
    {
        var requests = new List<string?>();
        window.DocumentLauncher = file =>
        {
            requests.Add(file.TryGetLocalPath());
            return Task.FromResult(true);
        };
        void CheckRequest(int count)
        {
            var timer = Stopwatch.StartNew();
            while (requests.Count < count && timer.ElapsedMilliseconds < 5000)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(10);
            }
            if (requests.Count != count || requests[^1] != path)
                throw new Exception("左键或右键打开文档未将正确的本机文件交给模拟启动器");
        }
        try
        {
            card.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            CheckRequest(1);
            open.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            CheckRequest(2);
        }
        finally { window.DocumentLauncher = null; }
    }

    private static IReadOnlyDictionary<string, MenuItem> ExpectMenu(MainWindow window, Bubble bubble, string[] expected)
    {
        var items = window.FileMenu(bubble).Items.OfType<MenuItem>().ToArray();
        var labels = items.Select(i => i.Header as string ?? "").ToArray();
        if (!labels.SequenceEqual(expected))
            throw new Exception($"附件菜单应为「{string.Join("、", expected)}」，实际为「{string.Join("、", labels)}」");
        return items.ToDictionary(i => (string)i.Header!);
    }

    private static Control[] CheckCard(Window window, Bubble bubble)
    {
        var controls = window.GetVisualDescendants().OfType<Control>()
            .Where(c => ReferenceEquals(c.DataContext, bubble) && c.IsEffectivelyVisible).ToArray();
        if (controls.Length == 0) throw new Exception("未显示附件气泡");
        if (controls.OfType<Button>().Any(b => b.Content is "另存为" or "另存为…" or "…" or "..." or
                "取消" or "取消下载" or "重试" or "重新下载" || ToolTip.GetTip(b) is "文件操作") ||
            controls.OfType<LineIcon>().Any(i => i.Kind == Glyph.More))
            throw new Exception("文件操作按钮仍显示在聊天气泡中");
        return controls;
    }

    private static void CheckPhoto(Window window, Bubble bubble)
    {
        var controls = CheckCard(window, bubble);
        var name = bubble.Message.FileName!;
        bool RevealsName(string? value) => value?.Contains(name, StringComparison.OrdinalIgnoreCase) == true;
        if (bubble.FileLabel != "图片" || RevealsName(bubble.PreviewHint) ||
            controls.Any(c => RevealsName(ToolTip.GetTip(c) as string) || RevealsName(AutomationProperties.GetName(c)) ||
                c is TextBlock text && RevealsName(text.Text)))
            throw new Exception("图片气泡、悬停提示或无障碍名称泄露了图片原名");
        if (!bubble.Archived && !controls.OfType<TextBlock>().Any(t => t.Text == "图片"))
            throw new Exception("未保存的图片卡片没有显示通用图片标签");
    }
}
