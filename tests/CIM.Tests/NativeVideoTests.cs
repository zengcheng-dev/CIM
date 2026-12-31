using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using CIM.Desktop;

namespace CIM.Tests;

// Run in a separate process. A headless Opened test cannot catch Win32 window-host
// failures. Use a silent test clip, a transparent owner and no keyboard activation.
internal static class NativeVideoTests
{
    public static void Run(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { TestWindow(Path.GetFullPath(path)); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(55))) throw new TimeoutException("Windows 播放窗口超时");
        if (failure != null) throw new Exception("Windows 视频窗口测试失败", failure);
    }

    private static void TestWindow(string file)
    {
        AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var owner = new Window { Width = 800, Height = 700, ShowInTaskbar = false,
            ShowActivated = false, Opacity = 0, Position = new(-16000, -16000) };
        owner.Show();
        var task = OpenRepeatedly();
        Dispatcher.UIThread.MainLoop(lifetime.Token);
        if (!task.IsCompleted) throw new TimeoutException();
        task.GetAwaiter().GetResult();

        async Task OpenRepeatedly()
        {
            try
            {
                await Task.Run(() => CheckCover(file, lifetime.Token), lifetime.Token);
                for (var i = 0; i < 3; i++)
                {
                    var preview = new VideoPreviewWindow(file) { ShowActivated = false, Opacity = 0,
                        WindowStartupLocation = WindowStartupLocation.Manual, Position = new(-16000, -16000) };
                    preview.Show(owner);
                    var progress = preview.FindControl<Slider>("SeekBar")!;
                    var error = preview.FindControl<TextBlock>("Error")!;
                    var surface = preview.FindControl<Image>("Surface")!;
                    for (var attempt = 0; attempt < 150 && !error.IsVisible &&
                        (surface.Source == null || progress.Value <= 0); attempt++)
                        await Task.Delay(90, lifetime.Token);
                    if (surface.Source == null || error.IsVisible || progress.Value <= 0)
                        throw new Exception(error.Text ?? "没有收到播放画面");
                    preview.Close();
                    using var unlocked = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None);
                }
                Console.WriteLine("通过  Windows 原生窗口三次打开、解码、显示、关闭和释放文件");
            }
            finally { owner.Close(); lifetime.Cancel(); }
        }
    }

    private static void CheckCover(string sample, CancellationToken token)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var size = ReadCover();
        var cold = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        for (int i = 0; i < 5; i++)
            if (ReadCover() != size) throw new Exception("视频封面尺寸改变");
        Console.WriteLine($"视频封面首次 {cold:F1} ms，重复读取平均 {watch.Elapsed.TotalMilliseconds / 5:F1} ms");

        PixelSize ReadCover()
        {
            using var bitmap = VideoCover.Create(sample, token) ?? throw new Exception("视频封面解码失败");
            return bitmap.PixelSize;
        }
    }
}
