using System.Collections.Concurrent;
using System.Diagnostics;
using CIM.Core;
using SkiaSharp;

namespace CIM.Tests;

// Optional --assistance-loopback. Only the viewer has an Avalonia window.
// The Windows guest supplies synthetic pixels and receives input in memory.
public static class AssistanceLoopbackTests
{
    public static Task RunAsync(string directory, bool hevc = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("远程协助回环测试需要 Windows。");
        return ScreenThroughputTests.WithPeersAsync(directory, (guest, host) =>
        {
            guest.EnableHevc = host.EnableHevc = hevc;
            return RunAsync(guest, host);
        });
    }

    private static async Task RunAsync(ChatNode guest, ChatNode host)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        await host.ChangeFriendshipAsync(guest.Id, true, token);
        await guest.ChangeFriendshipAsync(host.Id, true, token);
        if (host.GetContact(guest.Id).Relation != Relationship.Friend ||
            guest.GetContact(host.Id).Relation != Relationship.Friend)
            throw new Exception("未建立双向好友关系。");

        async Task<MeetingInvite> Invitation(MeetingSession session)
        {
            while (true)
            {
                var invite = guest.Meetings.SingleOrDefault(i => i.Id == session.Id);
                if (invite != null)
                {
                    if (invite.IsAssistance != session.IsAssistance || invite.HostId != host.Id || invite.Room != host.Id)
                        throw new Exception("邀请类型或发送人不符。");
                    return invite;
                }
                if (session.IsClosed) throw new Exception($"等待邀请时会话已结束，{session.EndReason}");
                await Task.Delay(10, token);
            }
        }

        var declined = await host.StartAssistanceAsync(guest.Id);
        try
        {
            await guest.DeclineAssistanceAsync(await Invitation(declined));
            while (!declined.IsClosed) await Task.Delay(10, token);
            if (declined.RequestControl() || declined.SendInput(new(RemoteInputKind.Move)))
                throw new Exception("拒绝邀请后仍然允许操作。");
        }
        finally { declined.Leave(); }

        var viewer = await host.StartAssistanceAsync(guest.Id);
        try
        {
            var presenter = await guest.JoinMeetingAsync(await Invitation(viewer)).WaitAsync(token);
            try
            {
                if (!viewer.IsAssistance || !presenter.IsAssistance || !viewer.IsHost || presenter.IsHost ||
                    viewer.HostId != host.Id || presenter.HostId != host.Id)
                    throw new Exception("协助角色不符。");
                presenter.StartSharing();
                while (presenter.PresenterId != guest.Id || viewer.PresenterId != guest.Id) await Task.Delay(10, token);
                await Task.Factory.StartNew(() => DesktopTests.MeasureAssistance(presenter, viewer), token,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            finally { presenter.Leave(); }
        }
        finally { viewer.Leave(); }

        // Even with the same friends and a live picture, an ordinary meeting
        // must not inherit control rights from the just-closed assistance.
        var meeting = await host.StartMeetingAsync(guest.Id);
        try
        {
            var speaker = await guest.JoinMeetingAsync(await Invitation(meeting)).WaitAsync(token);
            try
            {
                var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                meeting.ScreenReceived += (_, _) => shown.TrySetResult();
                speaker.StartSharing();
                while (speaker.PresenterId != guest.Id || meeting.PresenterId != guest.Id) await Task.Delay(10, token);
                speaker.SendCapturedScreen(Convert.FromBase64String(MeetingTests.BlackPixel));
                await shown.Task.WaitAsync(token);
                if (meeting.SupportsControl || speaker.SupportsControl || meeting.RequestControl() ||
                    meeting.SendInput(new(RemoteInputKind.Move)))
                    throw new Exception("普通会议错误继承了远程协助权限。");
                Console.WriteLine("通过  同一对好友在普通会议共享画面时无法申请控制或发送输入");
            }
            finally { speaker.Leave(); }
        }
        finally { meeting.Leave(); }
    }
}

public static partial class DesktopTests
{
    internal static void MeasureAssistance(MeetingSession presenter, MeetingSession viewer)
    {
        WithViewer(viewer, image =>
        {
            int count = ScreenThroughputTests.Count;
            var submitted = new long[count];
            var accepted = new bool[count];
            var received = new ConcurrentQueue<(Guid Grant, RemoteInput Input, long At)>();
            void Record(Guid grant, RemoteInput input) => received.Enqueue((grant, input, Stopwatch.GetTimestamp()));
            presenter.InputReceived += Record;
            try
            {
                var probe = new RemoteInput(RemoteInputKind.Move);
                if (viewer.SendInput(probe) || viewer.ControlRequestId != null)
                    throw new Exception("看到画面前不应发出申请或输入。");
                // Changing the displayed resolution revokes an active grant.
                var (width, height) = ScreenThroughputTests.PlaybackSize;
                using (var warmup = new SKBitmap(width, height))
                {
                    warmup.Erase(SKColors.White);
                    using var encoded = warmup.Encode(SKEncodedImageFormat.Jpeg, 80);
                    presenter.SendCapturedScreen(encoded.ToArray());
                }
                // Only the real window may initiate this first control request.
                WaitUntil(() => image.Source != null && presenter.ControlRequestId != null);
                var request = presenter.ControlRequestId!.Value;
                if (presenter.ControlRequestFrom != viewer.HostId || viewer.SendInput(probe) ||
                    !presenter.AcceptControl(request) || presenter.ControlId is not { } grant)
                    throw new Exception("授权前错误放行输入，或明确同意后未授予权限。");
                WaitUntil(() => viewer.ControlId == grant);

                // Run the input clock independently of capture, compression and painting.
                // Carry the sample index in X within the normal 16-bit coordinate range.
                MeasurePlayback(presenter, viewer, image, token =>
                {
                    try
                    {
                        ScreenThroughputTests.Play((index, now) =>
                        {
                            submitted[index] = now;
                            accepted[index] = viewer.SendInput(new(RemoteInputKind.Move, (index + 1d) / (count + 1), 0.5));
                        }, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                }, scroll: presenter.ScreenTarget.AllowHevc);
                int sent = accepted.Count(value => value);
                int attempts = submitted.Count(t => t != 0);
                WaitUntil(() => received.Count >= sent);
                if (viewer.ControlId != grant || sent == 0 || sent < attempts * 0.90 || received.Count != sent)
                    throw new Exception($"协助期间输入中断或限速异常，提交 {attempts}，通过 {sent}，收到 {received.Count}。");
                var latency = new List<double>(sent);
                int previous = -1;
                foreach (var (id, input, arrival) in received)
                {
                    int index = (int)Math.Round(input.X * (count + 1)) - 1;
                    if (id != grant || input.Kind != RemoteInputKind.Move || Math.Abs(input.Y - 0.5) > 0.00001 ||
                        index <= previous || index >= count || !accepted[index] || arrival < submitted[index])
                        throw new Exception("输入越权、重复、乱序或坐标错误。");
                    latency.Add(Stopwatch.GetElapsedTime(submitted[index], arrival).TotalMilliseconds);
                    previous = index;
                }
                latency.Sort();
                double Percentile(double p) => latency[(int)Math.Ceiling(p * latency.Count) - 1];
                Console.WriteLine($"60 Hz 模拟鼠标移动，提交 {attempts}/{count}，发出 {sent}，收到 {received.Count} " +
                    $"({(double)received.Count / attempts:P1})，提交到对端内存事件 p50 {Percentile(.50):F2} ms、" +
                    $"p95 {Percentile(.95):F2} ms。未采集桌面或注入系统输入。");

                presenter.RevokeControl();
                WaitUntil(() => viewer.ControlId == null);
                if (viewer.SendInput(probe) || presenter.AcceptControl(request))
                    throw new Exception("撤销后旧请求仍可授权或输入。");
                presenter.SendCapturedScreen(Convert.FromBase64String(MeetingTests.BlackPixel));
                WaitUntil(() => image.Source?.Size.Width == 1);
                if (viewer.ControlRequestId != null || presenter.ControlRequestId != null)
                    throw new Exception("撤销后收到画面自动重启了控制请求。");
                presenter.StopSharing();
                WaitUntil(() => viewer.IsClosed && presenter.IsClosed);
                if (viewer.RequestControl() || viewer.SendInput(probe) || received.Count != sent)
                    throw new Exception("协助终止后仍可恢复控制或继续输入。");
                Console.WriteLine("通过  拒绝邀请、首帧自动申请、明确授权、撤销及结束后阻止输入");
            }
            finally { presenter.InputReceived -= Record; }
        });
    }
}
