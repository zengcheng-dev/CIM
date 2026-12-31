using System.Security.Cryptography;
using CIM.Core;

namespace CIM.Tests;

public static class TransferPerformanceTests
{
    public static async Task RunAsync(string directory)
    {
        directory = Directory.CreateDirectory(directory).FullName;
        // Different tails, interleaved writes and a following frame catch cross-transfer
        // buffer reuse, read-ahead past the declared size and hashing the wrong block.
        await Task.WhenAll(Enumerable.Range(1, 3).Select(async index =>
        {
            int size = 1024 * 1024 + index * 11;
            var data = new byte[size + 1];
            new Random(index).NextBytes(data);
            using var input = new MemoryStream(data);
            using var output = new DeferredWrite();
            var hash = await Wire.CopyAsync(input, output, size, null, default);
            Check(input.ReadByte() == data[^1] && output.Length == size);
            Check(output.GetBuffer().AsSpan(0, size).SequenceEqual(data.AsSpan(0, size)));
            Check(hash.SequenceEqual(SHA256.HashData(data.AsSpan(0, size))));
        }));

        // A synchronously rejected write must not issue another potentially blocking read.
        using var source = new MemoryStream(new byte[1024 * 1024]);
        using var full = new FullDestination();
        try
        {
            await Wire.CopyAsync(source, full, source.Length, null, default);
            throw new InvalidOperationException("写入失败后未停止传输。");
        }
        catch (IOException ex) when (ex == full.Error) { }
        Check(source.Position == full.Attempted);

        // The shared download has a known length but no digest frame. Keep all bytes,
        // progress and cancellation semantics on this path as well.
        var path = Path.Combine(directory, "shared.bin");
        var content = new byte[SharedReadStream.MaxRange * 4 + 13];
        new Random(41).NextBytes(content);
        await File.WriteAllBytesAsync(path, content);
        if (OperatingSystem.IsMacOS() && path.StartsWith("/var/", StringComparison.Ordinal))
            path = "/private" + path;
        using var stop = new CancellationTokenSource();
        await using var shared = new SharedReadStream(content.Length, default,
            new ShareHandle(path, false, true), stop.Token, download: true);
        using var saved = new DeferredWrite();
        var progress = new Percent();
        await Wire.CopySharedAsync(shared, saved, progress, default);
        Check(progress.Last == 100 && saved.ToArray().SequenceEqual(content));

        await using var revoked = new SharedReadStream(content.Length, default,
            new ShareHandle(path, false, true), stop.Token, download: true);
        using var partial = new DeferredWrite();
        try
        {
            await Wire.CopySharedAsync(revoked, partial, new Percent(stop), default);
            throw new InvalidOperationException("撤销共享后仍完成了下载。");
        }
        catch (IOException) { }
        Check(!revoked.CanRead && partial.Length > 0 && partial.Length < content.Length);
    }

    private static void Check(bool value)
    {
        if (!value) throw new InvalidOperationException("并行传输、文件摘要或共享范围回归测试失败。");
    }

    private sealed class Percent(CancellationTokenSource? stop = null) : IProgress<int>
    {
        public int Last { get; private set; }
        public void Report(int value)
        {
            Check(value > Last && value <= 100);
            Last = value;
            stop?.Cancel();
        }
    }

    private sealed class FullDestination : MemoryStream
    {
        public IOException Error { get; } = new("目标不可写。");
        public int Attempted { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            Attempted += buffer.Length;
            return ValueTask.FromException(Error);
        }
    }

    private sealed class DeferredWrite : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            await Task.Yield();
            await base.WriteAsync(buffer, token);
        }
    }
}
