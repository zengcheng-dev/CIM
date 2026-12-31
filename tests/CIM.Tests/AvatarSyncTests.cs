using System.Net;
using System.Net.Sockets;
using CIM.Core;
using CIM.Infrastructure;
using SkiaSharp;

namespace CIM.Tests;

public static class AvatarSyncTests
{
    public static async Task RunAsync(string directory)
    {
        int port;
        using (var probe = new UdpClient(0)) port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        var viewerPath = Path.Combine(directory, "viewer");
        var ownerPath = Path.Combine(directory, "owner");
        var blue = Image(SKColors.Blue);
        var red = Image(SKColors.Red);
        await using var owner = LanClient.Create(ownerPath, port, device: DeviceKind.AndroidTablet);
        foreach (var invalid in new[] { new byte[24 * 1024 + 1], Image(SKColors.White, 129), blue[..^1] })
        {
            try { owner.SetAvatar(invalid); throw new Exception("头像尺寸或格式限制失效"); }
            catch (ArgumentException) { }
        }

        owner.Start("小夏|A");
        var link = new Probe(new Transport(viewerPath));
        await using (var viewer = new ChatNode(new ChatStore(viewerPath), link,
                         (id, name, tcp) => new Discovery(id, name, tcp, port)))
        {
            viewer.Start("小程");
            await Until(() => viewer.Online.GetValueOrDefault(owner.Id)?.Device == DeviceKind.AndroidTablet &&
                owner.Online.ContainsKey(viewer.Id), "上线及设备通告");
            owner.SetRemark(viewer.Id, "仅本地备注");
            owner.Refresh();
            await Task.Delay(200);
            Check(link.Calls == 0, "没有头像时建立了不必要的 TLS 连接");
            var input = blue.ToArray();
            owner.SetAvatar(input);
            Array.Clear(input);
            await Until(() => Matches(viewer.Avatar(owner.Id), blue), "首次下载");
            var original = viewer.Avatar(owner.Id);
            Check(Matches(owner.Avatar(owner.Id), blue), "调用方修改了头像快照");
            owner.SetAvatar(blue);
            owner.Refresh();
            await Task.Delay(200);
            Check(link.Calls == 1 && original == viewer.Avatar(owner.Id), "未变化的头像被重复下载或替换");
            Check(viewer.Online[owner.Id].Name == "小夏|A" && viewer.Remark(viewer.Id) == "",
                "发现报文破坏昵称或泄露本地备注");
            Check(await owner.SendTextAsync(viewer.Id, "确认在线") == 1 &&
                viewer.Online[owner.Id].Device == DeviceKind.AndroidTablet, "接收聊天消息覆盖了设备类别");
            owner.SetAvatar(red);
            await Until(() => Matches(viewer.Avatar(owner.Id), red), "更换");
            Check(link.Calls == 2 && original != viewer.Avatar(owner.Id), "更换头像请求次数错误");
        }

        var second = new Probe(new Transport(viewerPath));
        var presence = new Presence();
        await using var restarted = new ChatNode(new ChatStore(viewerPath), second, (_, _, _) => presence);
        Check(Matches(restarted.Avatar(owner.Id), red), "离线缓存未保留");
        restarted.Start("小程");
        var peer = new Peer(owner.Id, owner.Name, IPAddress.Loopback, owner.Port);
        presence.Join(peer); // A legacy presence packet carries no avatar field.
        await Task.Delay(100);
        Check(second.Calls == 0 && Matches(restarted.Avatar(owner.Id), red), "旧版在线通告覆盖了缓存");
        presence.Hint(peer, "-"); // Forged UDP clear while the TLS owner still has the image.
        await Until(() => second.Completed == 1, "校验清除通告");
        for (var i = 0; i < 20; i++) presence.Hint(peer, "-");
        await Task.Delay(150);
        Check(second.Calls == 1 && Matches(restarted.Avatar(owner.Id), red), "伪造通告删除了头像或导致请求风暴");
        presence.Leave(peer);
        owner.SetAvatar(null);
        presence.Join(peer);
        presence.Hint(peer, "-");
        await Until(() => restarted.Avatar(owner.Id) == null, "重新上线后清除");
        Check(second.Calls == 2, "重连未恢复同步");

        second.Block = true;
        for (var i = 0; i < 20; i++) presence.Hint(peer, new string('A', 64));
        await Until(() => second.Calls == 3, "等待网络");
        await restarted.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Check(second.Completed == 3, "退出时未取消头像请求");
        using var store = new ChatStore(viewerPath);
        Check(store.LoadAvatar(owner.Id) == null, "已清除头像重启后重新出现");
    }

    private static byte[] Image(SKColor color, int width = 128)
    {
        using var bitmap = new SKBitmap(width, 128);
        bitmap.Erase(color);
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 80);
        return data.ToArray();
    }

    private static bool Matches(byte[]? actual, byte[] expected) => actual.AsSpan().SequenceEqual(expected);
    private static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    private static async Task Until(Func<bool> ready, string action)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!ready())
        {
            Check(!timeout.IsCancellationRequested, $"头像同步超时：{action}");
            await Task.Delay(20);
        }
    }

    private sealed class Presence : IPeerDiscovery, IAvatarDiscovery
    {
        public event Action<Peer>? Seen;
        public event Action<string>? Left;
        public event Action<string>? Warning { add { } remove { } }
        public event Action<Peer, string>? AvatarAdvertised;
        public void Join(Peer peer) => Seen?.Invoke(peer);
        public void Leave(Peer peer) => Left?.Invoke(peer.Id);
        public void Hint(Peer peer, string hash) => AvatarAdvertised?.Invoke(peer, hash);
        public void SetAvatarDigest(string digest) { }
        public void ObserveAuthenticated(Peer peer) { }
        public void Start() { }
        public void Rename(string name) { }
        public void Refresh() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Probe(Transport inner) : IPeerTransport
    {
        public volatile int Calls, Completed;
        public volatile bool Block;
        public string Id => inner.Id;
        public int Port => inner.Port;
        public event Action<string>? Warning { add => inner.Warning += value; remove => inner.Warning -= value; }
        public Func<string, IPAddress, Stream, CancellationToken, Task>? Handler
        {
            get => inner.Handler;
            set => inner.Handler = value;
        }
        public void Start() => inner.Start();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
        public async Task ConnectAsync(Peer peer, Func<Stream, CancellationToken, Task> exchange,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            try
            {
                if (Block) await Task.Delay(Timeout.Infinite, cancellationToken);
                else await inner.ConnectAsync(peer, exchange, cancellationToken);
            }
            finally { Interlocked.Increment(ref Completed); }
        }
    }
}
