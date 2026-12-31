using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using CIM.Core;

namespace CIM.Tests;

public static class TransportTests
{
    public static async Task RunAsync(string directory)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var senderPath = Path.Combine(directory, "tls-sender");
        await using var receiver = new Transport(Path.Combine(directory, "tls-receiver"));
        receiver.Handler = async (id, _, stream, token) =>
        {
            CheckTls(stream);
            await stream.WriteAsync(Convert.FromHexString(id), token);
        };
        receiver.Start();
        var target = new Peer(receiver.Id, "接收端", IPAddress.Loopback, receiver.Port);
        string originalId;
        await using (var sender = new Transport(senderPath))
        {
            originalId = sender.Id;
            await sender.ConnectAsync(target, CheckIdentity, limit.Token);
            var forged = target with { Id = new string('F', 64) };
            try
            {
                await sender.ConnectAsync(forged, CheckIdentity, limit.Token);
                throw new Exception("错误的对端证书指纹未被拒绝");
            }
            catch (AuthenticationException) { }
        }

        await using var restarted = new Transport(senderPath);
        if (restarted.Id != originalId) throw new Exception("重启后设备身份发生变化");
        await restarted.ConnectAsync(target, CheckIdentity, limit.Token);

        // A device can be a sender and a receiver concurrently with the same local identity.
        restarted.Handler = receiver.Handler;
        restarted.Start();
        var reverse = new Peer(restarted.Id, "发送端", IPAddress.Loopback, restarted.Port);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => i % 2 == 0
            ? restarted.ConnectAsync(target, CheckIdentity, limit.Token)
            : receiver.ConnectAsync(reverse, async (stream, token) =>
            {
                CheckTls(stream);
                var id = new byte[32];
                await stream.ReadExactlyAsync(id, token);
                if (Convert.ToHexString(id) != receiver.Id) throw new Exception("并发连接的证书指纹不匹配");
            }, limit.Token)));

        using var cancel = new CancellationTokenSource();
        receiver.Handler = async (_, _, stream, token) => await stream.ReadExactlyAsync(new byte[1], token);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = restarted.ConnectAsync(target, async (stream, token) =>
        {
            ready.SetResult();
            await stream.ReadExactlyAsync(new byte[1], token);
        }, cancel.Token);
        await ready.Task.WaitAsync(limit.Token);
        cancel.Cancel();
        try
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(3));
            throw new Exception("未能取消等待中的读取");
        }
        catch (OperationCanceledException) { }

        async Task CheckIdentity(Stream stream, CancellationToken token)
        {
            CheckTls(stream);
            var id = new byte[32];
            await stream.ReadExactlyAsync(id, token);
            if (Convert.ToHexString(id) != originalId) throw new Exception("接收端识别到的发送方身份不正确");
        }
    }

    private static void CheckTls(Stream stream)
    {
        if (stream is not SslStream { IsEncrypted: true, IsMutuallyAuthenticated: true })
            throw new Exception("未启用双向 TLS 认证");
    }
}
