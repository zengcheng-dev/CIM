using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;
using CIM.Core;
using CIM.Desktop;

namespace CIM.Tests;

// Opt in with a synthetic, silent, seekable test clip of at least 32 MiB.
internal static class SharedVideoTests
{
    internal static void Run(MainWindow owner, ChatNode viewer, ChatNode host, string directory, string clip)
    {
        var stalled = new VideoPreviewWindow("慢速共享.mp4", async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }, TimeSpan.FromMilliseconds(150));
        stalled.Show(owner);
        var timeoutError = stalled.FindControl<TextBlock>("Error")!;
        Pump(() => timeoutError.IsVisible);
        if (timeoutError.Text?.Contains("共享") != true) throw new Exception("共享视频启动超时没有给出提示");
        stalled.Close();

        var root = Directory.CreateDirectory(Path.Combine(directory, "共享播放测试"));
        var testFile = Path.Combine(root.FullName, Path.GetFileName(clip));
        File.Copy(clip, testFile);
        var before = Directory.GetFiles(viewer.FilesDirectory, "*", SearchOption.AllDirectories).Length;
        host.StartSharingFolder(root.FullName);
        try
        {
            var request = Task.Run(async () =>
            {
                var folder = await viewer.GetSharedFolderAsync(host.Id) ?? throw new Exception("未发现共享");
                var page = await viewer.BrowseShareAsync(host.Id, folder);
                return (folder, entry: page.Entries.Single());
            });
            Pump(() => request.IsCompleted);
            var (folder, entry) = request.GetAwaiter().GetResult();
            if (entry.Size < 32 * 1024 * 1024) throw new Exception("请选择较大的合成视频测试按需读取");
            var received = new Counter();
            var watch = Stopwatch.StartNew();
            var video = new VideoPreviewWindow(entry.Name, async token =>
                new Meter(await viewer.OpenSharedFileAsync(host.Id, folder, entry, token), received));
            video.Show(owner);
            var progress = video.FindControl<Slider>("SeekBar")!;
            var surface = video.FindControl<Image>("Surface")!;
            var error = video.FindControl<TextBlock>("Error")!;
            Pump(() => error.IsVisible || surface.Source != null && progress.IsEnabled && progress.Value > 0);
            if (error.IsVisible) throw new Exception(error.Text);
            var first = Interlocked.Read(ref received.Bytes);
            if (first <= 0 || first >= entry.Size / 2) throw new Exception("预览前读取了过多视频内容");
            Console.WriteLine($"共享视频首帧与进度 {watch.ElapsedMilliseconds} ms，已读 {first:N0} / {entry.Size:N0} 字节");
            progress.Value = progress.Maximum * .75;
            Pump(() => error.IsVisible || progress.Value > progress.Maximum * .75 + .1);
            if (error.IsVisible) throw new Exception(error.Text);
            host.StopSharingFolder();
            Pump(() => error.IsVisible);
            video.Close();
            if (Directory.GetFiles(viewer.FilesDirectory, "*", SearchOption.AllDirectories).Length != before)
                throw new Exception("共享视频不应写入本机收发目录");
            Console.WriteLine("通过  局域网视频按需解码、跨段跳转和停止共享");
        }
        finally { host.StopSharingFolder(); }
    }

    private static void Pump(Func<bool> done)
    {
        var started = Stopwatch.StartNew();
        while (!done())
        {
            Dispatcher.UIThread.RunJobs();
            if (started.Elapsed.TotalSeconds >= 20) throw new TimeoutException("等待共享视频响应超时");
            Thread.Sleep(15);
        }
    }

    private sealed class Counter { public long Bytes; }
    private sealed class Meter(Stream input, Counter counter) : Stream
    {
        public override bool CanRead => input.CanRead;
        public override bool CanSeek => input.CanSeek;
        public override bool CanWrite => false;
        public override long Length => input.Length;
        public override long Position { get => input.Position; set => input.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => input.Seek(offset, origin);
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = input.Read(buffer, offset, count);
            Interlocked.Add(ref counter.Bytes, n);
            return n;
        }
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) input.Dispose(); base.Dispose(disposing); }
    }
}
