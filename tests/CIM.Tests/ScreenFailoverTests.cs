using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using CIM.Core;

namespace CIM.Tests;

internal static class ScreenFailoverTests
{
    // Two real meeting links on loopback, with a relay that selectively drops
    // encrypted picture packets. No external device or firewall rule is needed.
    internal static async Task RunAsync()
    {
        var local = IPAddress.Loopback;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = stop.Token;
        using var relay = new UdpClient(new IPEndPoint(local, 0));
        int port = ((IPEndPoint)relay.Client.LocalEndPoint!).Port;
        using var tx = ScreenChannel.Open(local)!;
        using var rx = ScreenChannel.Open(local)!;
        if (!tx.Connect(port, rx.ReceiveKey) || !rx.Connect(port, tx.ReceiveKey)) throw new Exception("UDP 通道连接失败");
        using var server = new TcpListener(local, 0);
        server.Start();
        using var client = new TcpClient();
        var connecting = client.ConnectAsync((IPEndPoint)server.LocalEndpoint, token);
        using var accepted = await server.AcceptTcpClientAsync(token);
        await connecting;
        string a = new('A', 64), b = new('B', 64);
        var writer = new MeetingLink(a, b, false);
        var reader = new MeetingLink(b, a, true);
        var deliveries = Channel.CreateUnbounded<MeetingFrame>();
        bool drop = false;
        int dropped = 0;
        var running = Task.WhenAll(
            writer.RunAsync(client.GetStream(), _ => { }, token, token, true, channel: tx),
            reader.RunAsync(accepted.GetStream(), f => deliveries.Writer.TryWrite(f), token, token, true, channel: rx),
            RelayAsync());
        try
        {
            while (!tx.Ready || !rx.Ready) await Task.Delay(10, token);
            await Expect(1, "UDP");
            Volatile.Write(ref drop, true);
            for (byte i = 2; i <= 3; i++)
            {
                writer.Enqueue(new MeetingFrame(MeetingOp.Screen, a, [i]));
                // Ordered traffic after the missing frame must not stall behind retransmissions.
                writer.Enqueue(new MeetingFrame(MeetingOp.Clear, a, []));
                if ((await deliveries.Reader.ReadAsync(token)).Op != MeetingOp.Clear) throw new Exception("缺失帧干扰了白板");
                await Task.Delay(80, token);
            }
            await Expect(4, "TCP");
            if (Volatile.Read(ref dropped) == 0) throw new Exception("未触发模拟丢包");
            // Saturate the picture budget with a burst during TCP fallback.
            // The board must continue to flow and the final, still picture must
            // arrive without relying on a later capture to wake the writer.
            var large = new byte[ScreenProfile.MaxFrameBytes];
            var final = new byte[ScreenProfile.MaxFrameBytes];
            final[^1] = 1;
            writer.Enqueue(new MeetingFrame(MeetingOp.Screen, a, large));
            if ((await deliveries.Reader.ReadAsync(token)).Data.Length != large.Length)
                throw new Exception("回退后未能接收大画面");
            for (int i = 0; i < 30; i++) writer.Enqueue(new MeetingFrame(MeetingOp.Screen, a, large));
            writer.Enqueue(new MeetingFrame(MeetingOp.Screen, a, final));
            writer.Enqueue(new MeetingFrame(MeetingOp.Clear, a, []));
            int pictures = 0;
            bool cleared = false, last = false;
            while (!cleared || !last)
            {
                var received = await deliveries.Reader.ReadAsync(token);
                if (received.Op == MeetingOp.Clear) { cleared = true; continue; }
                if (last || ++pictures > 3 || received.Op != MeetingOp.Screen || received.Data.Length != final.Length)
                    throw new Exception("高码率画面出现排队积压");
                last = received.Data.AsSpan().SequenceEqual(final);
            }
            Volatile.Write(ref drop, false);
            await Task.Delay(5100, token);
            await Expect(5, "UDP");
            Console.WriteLine("通过  UDP 丢帧后保持白板可用，回退 TCP 并自动恢复 UDP");
        }
        finally
        {
            await stop.CancelAsync();
            try { await running; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        async Task Expect(byte sample, string route)
        {
            writer.Enqueue(new MeetingFrame(MeetingOp.Screen, a, [sample]));
            var frame = await deliveries.Reader.ReadAsync(token);
            if (frame.Op != MeetingOp.Screen || frame.Data is not [var received] || received != sample || reader.Route != route)
                throw new Exception($"期望 {route} 投屏，收到 {reader.Route}");
        }

        async Task RelayAsync()
        {
            while (true)
            {
                var packet = await relay.ReceiveAsync(token);
                var target = packet.RemoteEndPoint.Port == tx.Port ? rx.Port : tx.Port;
                if (packet.Buffer.Length > 32 && Volatile.Read(ref drop)) Interlocked.Increment(ref dropped);
                else await relay.SendAsync(packet.Buffer, new IPEndPoint(local, target), token);
            }
        }
    }
}
