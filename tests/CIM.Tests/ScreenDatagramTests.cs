using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using CIM.Core;

namespace CIM.Tests;

public static class ScreenDatagramTests
{
    public static async Task RunAsync()
    {
        const int payload = 1318, limit = ScreenProfile.MaxFrameBytes;
        var key = RandomNumberGenerator.GetBytes(32);
        using var sender = new ScreenDatagrams(key);
        using var receiver = new ScreenDatagrams(key);
        using var other = new ScreenDatagrams(RandomNumberGenerator.GetBytes(32));
        var random = new Random(273);
        long sequence = 0;

        async Task<List<byte[]>> Send(byte[] data)
        {
            var packets = new List<byte[]>();
            await sender.SendAsync(++sequence, data, async (packet, token) =>
            {
                Check(packet.Length is >= 33 and <= 1350);
                if (packets.Count == 0) await Task.Yield();
                packets.Add(packet.ToArray());
            }, CancellationToken.None);
            return packets;
        }

        static void Ignore(ScreenDatagrams target, byte[] packet) =>
            Check(target.Accept(packet, out var id) == null && id == 0);

        void Expect(IEnumerable<byte[]> packets, byte[] data, long id)
        {
            int delivered = 0;
            foreach (var packet in packets)
            {
                var jpeg = receiver.Accept(packet, out var actual);
                if (jpeg != null)
                {
                    Check(actual == id && jpeg.AsSpan().SequenceEqual(data));
                    delivered++;
                }
                else Check(actual == 0);
                Ignore(receiver, packet); // duplicate before or after assembly
            }
            Check(delivered == 1);
        }

        // Reverse every group and lose a different data shard in each, including
        // short final fragments and frames smaller than one datagram.
        foreach (var size in new[] { 1, payload - 1, payload, payload + 1, 8 * payload, 8 * payload + 1,
                     15 * payload + 17, limit })
        {
            var data = new byte[size];
            random.NextBytes(data);
            int parts = (data.Length + payload - 1) / payload;
            var packets = await Send(data);
            Check(packets.Count == parts + (parts + 7) / 8);
            var missing = new HashSet<int>();
            for (int first = 0; first < parts; first += 8)
                missing.Add(Math.Min(parts - 1, first + (first / 8 + 1) % 8));
            Expect(packets.Where(p => !missing.Contains(BinaryPrimitives.ReadInt32BigEndian(p.AsSpan(8))))
                .Reverse(), data, sequence);
            Expect((await Send(data)).Where(p => BinaryPrimitives.ReadInt32BigEndian(p.AsSpan(8)) < parts), data, sequence);
        }

        var frame = new byte[payload * 5 + 17];
        random.NextBytes(frame);
        var shards = await Send(frame);
        foreach (var packet in shards.Skip(2)) Ignore(receiver, packet);
        Ignore(other, shards[0]);
        foreach (var packet in shards.Skip(1)) Ignore(other, packet);
        foreach (int offset in new[] { 0, 7, 11, 15, 16, shards[0].Length - 1 })
        {
            var altered = shards[0].ToArray();
            altered[offset] ^= 1;
            Ignore(receiver, altered);
        }
        // An invalid high sequence cannot evict the pending frame. Two losses
        // are not recoverable until one of the missing packets arrives.
        for (int i = 0; i < 1400; i++)
        {
            var malformed = new byte[i];
            random.NextBytes(malformed);
            Ignore(receiver, malformed);
        }
        Expect([shards[1]], frame, sequence);
        Ignore(receiver, shards[0]);

        var delayed = await Send(frame);
        foreach (var packet in delayed.Take(2)) Ignore(receiver, packet);
        var ahead = await Send(frame);
        Ignore(receiver, ahead[0]);
        Expect(delayed.Skip(2), frame, sequence - 1);
        Expect(ahead.Skip(1), frame, sequence);
        foreach (var packet in delayed) Ignore(receiver, packet);

        var old = await Send(frame);
        Ignore(receiver, old[0]);
        for (int i = 0; i < 3; i++) Ignore(receiver, (await Send(frame))[0]);
        foreach (var packet in old) Ignore(receiver, packet);

        // Precompute the whole burst before the rolling window starts. Send
        // only one authenticated shard per frame, plus duplicates and bad tags.
        using var limited = new ScreenDatagrams(key);
        var starts = new List<byte[]>();
        Check(ScreenBudget.MaxFrames > 60 && ScreenBudget.MaxFrames <= 72);
        for (int i = 0; i < ScreenBudget.MaxFrames - 1; i++) starts.Add((await Send(frame))[0]);
        var admitted = await Send(frame);
        long admittedId = sequence;
        var excess = (await Send(new byte[limit]))[0];
        var small = new List<byte[]>();
        for (int i = 0; i < 3; i++) small.Add((await Send([42]))[0]);
        long latest = sequence;
        foreach (var first in starts)
        {
            Ignore(limited, first);
            Ignore(limited, first);
        }
        var bad = admitted[0].ToArray();
        bad[^1] ^= 1;
        Ignore(limited, bad);
        Ignore(limited, admitted[0]);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        Ignore(limited, excess);
        Check(GC.GetAllocatedBytesForCurrentThread() - allocated < limit);
        foreach (var packet in small) Ignore(limited, packet);
        foreach (var packet in admitted.Skip(1).Take(4)) Ignore(limited, packet);
        Check(limited.Accept(admitted[5], out var finished) is { } assembled &&
            finished == admittedId && assembled.AsSpan().SequenceEqual(frame));

        // A high count limit for small frames must not multiply large allocations.
        var huge = new byte[limit];
        var firstShards = new List<byte[]>();
        for (int i = 0; i <= 24 * 1024 * 1024 / limit; i++)
        {
            await sender.SendAsync(++sequence, huge, (packet, _) =>
            {
                if (BinaryPrimitives.ReadInt32BigEndian(packet.Span[8..]) == 0) firstShards.Add(packet.ToArray());
                return ValueTask.CompletedTask;
            }, CancellationToken.None);
        }
        foreach (bool high in new[] { false, true })
        {
            using var byteLimited = new ScreenDatagrams(key, high);
            int count = (high ? 24 : 14) * 1024 * 1024 / limit;
            foreach (var packet in firstShards.Take(count - 1)) Ignore(byteLimited, packet);
            allocated = GC.GetAllocatedBytesForCurrentThread();
            Ignore(byteLimited, firstShards[count - 1]);
            Check(GC.GetAllocatedBytesForCurrentThread() - allocated >= limit);
            allocated = GC.GetAllocatedBytesForCurrentThread();
            Ignore(byteLimited, firstShards[count]);
            Check(GC.GetAllocatedBytesForCurrentThread() - allocated < limit);
        }

        var expired = await Send(frame);
        Ignore(receiver, expired[0]);
        await Task.Delay(1050);
        foreach (var packet in expired) Ignore(receiver, packet);
        Check(limited.Accept(small[^1], out var resumed) is [42] && resumed == latest);

        using var cancel = new CancellationTokenSource();
        int sends = 0;
        ValueTask Cancel(ReadOnlyMemory<byte> packet, CancellationToken token)
        {
            sends++;
            cancel.Cancel();
            return ValueTask.CompletedTask;
        }
        try { await sender.SendAsync(++sequence, frame, Cancel, cancel.Token); throw new Exception("取消后仍继续发送"); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check(sends == 1);
        foreach (var (id, data) in new[] { (0L, frame), (sequence, frame), (sequence - 1, frame),
                     (sequence + 1, Array.Empty<byte>()), (sequence + 1, new byte[limit + 1]) })
        {
            try { await sender.SendAsync(id, data, Cancel, CancellationToken.None); throw new Exception("非法画面已发送"); }
            catch (ArgumentOutOfRangeException) { }
        }
        Check(sends == 1);
        Expect(await Send(frame), frame, sequence);
        Console.WriteLine("通过  屏幕分片、认证、乱序、单片恢复、旧帧淘汰、分配限速及发送取消");
    }

    private static void Check(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition) throw new InvalidOperationException(expression);
    }
}
