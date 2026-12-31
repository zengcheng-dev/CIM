using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CIM.Desktop;

namespace CIM.Tests;

public static partial class DesktopTests
{
    private static void TestComposerResize(MainWindow window, string platform)
    {
        var box = window.FindControl<Border>("Composer")!;
        var pane = window.FindControl<Grid>("ConversationPane")!;
        var grip = window.FindControl<Border>("ComposerGrip")!;
        var chat = window.FindControl<ScrollViewer>("Transcript")!;
        var draft = window.FindControl<TextBox>("Draft")!;
        var send = window.FindControl<Button>("SendButton")!;
        var original = draft.Text;
        var width = window.Width;
        var height = window.Height;
        const string text = "这是还没发出的草稿。\n第二行也要完整保留。";
        draft.Text = text;

        void Check(string action, bool valid)
        {
            if (!valid) throw new Exception($"{platform} 输入区{action}。输入区高度 {box.Bounds.Height}，消息区高度 {chat.Bounds.Height}");
        }
        Point GripAt(double fraction) => grip.TranslatePoint(new Point(grip.Bounds.Width * fraction, grip.Bounds.Height / 2), window)!.Value;
        void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Check("调整时丢失草稿", draft.Text == text);
            Check("挤压聊天记录", chat.Bounds.Height >= 149);
            var top = box.TranslatePoint(default, pane)!.Value;
            Check("实际外边距过大", top.X is >= 0 and <= 9 &&
                pane.Bounds.Width - top.X - box.Bounds.Width is >= -1 and <= 9 &&
                pane.Bounds.Height - top.Y - box.Bounds.Height is >= -1 and <= 9);
            foreach (var control in new Control[] { draft, send })
            {
                var p = control.TranslatePoint(default, box)!.Value;
                Check($"{control.Name} 不可用或被裁切", control.IsEffectivelyVisible && control.Bounds.Height > 0 &&
                    p.X >= 0 && p.Y >= 0 && p.X + control.Bounds.Width <= box.Bounds.Width + 1 &&
                    p.Y + control.Bounds.Height <= box.Bounds.Height + 1);
            }
            var center = send.TranslatePoint(new Point(send.Bounds.Width / 2, send.Bounds.Height / 2), window)!.Value;
            // The headless compositor can still expose the previous frame's
            // hit-test tree immediately after the native window changes size.
            WaitUntil(() =>
            {
                using var rendered = window.CaptureRenderedFrame();
                return rendered != null && window.InputHitTest(center) is Visual hit &&
                    (hit == send || hit.GetVisualAncestors().Contains(send));
            }, $"{platform} 输入框调整后点击发送按钮");
        }
        void Drag(double fraction, double delta)
        {
            var from = GripAt(fraction);
            var to = new Point(from.X, Math.Clamp(from.Y + delta, 12, window.Bounds.Height - 12));
            window.MouseMove(from);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(new Point(from.X, (from.Y + to.Y) / 2), RawInputModifiers.LeftMouseButton);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left);
            Layout();
            if (platform == "desktop" && delta == -64 && Environment.GetEnvironmentVariable("CIM_PREVIEW_DIR") is { Length: > 0 } folder)
            {
                using var preview = window.CaptureRenderedFrame();
                preview?.Save(Path.Combine(folder, "composer-expanded.png"));
            }
        }
        void Reset()
        {
            var point = GripAt(.5);
            window.MouseMove(point);
            for (var i = 0; i < 2; i++)
            {
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }
            Layout();
            Check("双击没有恢复默认高度", Math.Abs(box.Bounds.Height - 152) <= 1);
        }

        Layout();
        Check("默认尺寸或外边距不符合预期", Math.Abs(box.Bounds.Height - 152) <= 1 &&
            box.Margin is { Left: <= 8, Top: <= 8, Right: <= 8, Bottom: <= 8 });
        var initialDraft = draft.Bounds.Height;
        var initialChat = chat.Bounds.Height;
        Drag(.35, -64);
        Check("上拉时编辑区没有随之增高", Math.Abs(box.Bounds.Height - 216) <= 2 &&
            draft.Bounds.Height >= initialDraft + 60 && chat.Bounds.Height <= initialChat - 60);
        Drag(.65, 28);
        Check("下拉没有同步缩小", Math.Abs(box.Bounds.Height - 188) <= 2);
        Drag(.35, 2000);
        Check("下拉超出最小高度", Math.Abs(box.Bounds.Height - 112) <= 1);
        Drag(.65, -2000);
        var max = box.Bounds.Height;
        Check("上拉未展开", max > 216);
        Drag(.35, -2000);
        Check("已到上限仍继续扩张", Math.Abs(box.Bounds.Height - max) <= 1);
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        Layout();
        Check("小窗口未重新限制高度", box.Bounds.Height < max);
        Drag(.65, -2000);
        Reset();
        window.Width = width;
        window.Height = height;
        Layout();
        Check("窗口还原后未保持默认高度", Math.Abs(box.Bounds.Height - 152) <= 1);
        if (platform == "linux") Drag(.65, -52);
        draft.Text = original;
        Console.WriteLine($"通过  {platform} 输入框上下拖动、最小窗口、草稿、发送按钮及双击还原");
        window.MouseMove(new Point(-10, -10));
        Dispatcher.UIThread.RunJobs();
    }
}
