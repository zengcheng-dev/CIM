using System.Runtime.ExceptionServices;

namespace CIM.Core;

public enum FileReceiveState { Queued, Receiving, Saved, Failed, Cancelled }

public sealed record FileReceiveUpdate(ChatMessage Message, FileReceiveState State, int Percent, string? Error = null);

public sealed partial class ChatNode
{
    private const long DiskReserve = 128L * 1024 * 1024;
    private const int ReceiveLimit = 64;
    private readonly Lock _receiveLock = new();
    private readonly SemaphoreSlim _receiveSlot = new(1, 1);
    private readonly Dictionary<(string Sender, string Id), ReceiveJob> _receives = [];
    private volatile bool _autoReceive;

    private sealed class ReceiveJob(ChatMessage message)
    {
        public ChatMessage Message { get; } = message;
        public CancellationTokenSource Stop { get; } = new();
        public TaskCompletionSource<(string? Path, Exception? Error)> Done { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public event Action<FileReceiveUpdate>? FileReceiveChanged;

    public bool HasActiveReceives
    {
        get { lock (_receiveLock) return _receives.Count != 0; }
    }

    // Opt in only to future arrivals. Never scan or replay historical invitations at startup.
    public void EnableAutoReceive() => _autoReceive = true;

    public bool IsReceiving(ChatMessage message)
    {
        lock (_receiveLock) return _receives.ContainsKey((message.SenderId, message.Id));
    }

    public bool CancelReceive(ChatMessage message)
    {
        lock (_receiveLock)
        {
            if (!_receives.TryGetValue((message.SenderId, message.Id), out var job)) return false;
            job.Stop.Cancel();
            return true;
        }
    }

    public bool RetryReceive(ChatMessage message) => ScheduleReceive(message).Queued;

    private readonly record struct ReceiveRequest(ReceiveJob? Job = null, bool Queued = false,
        string? Saved = null, string? Error = null);

    private ReceiveRequest ScheduleReceive(ChatMessage message)
    {
        ReceiveJob? job = null;
        lock (_receiveLock)
        {
            if (_closing || !_autoReceive || message.SenderId == Id) return default;
            var key = (message.SenderId, message.Id);
            if (_receives.TryGetValue(key, out var pending)) return new(pending);
            // A stale UI row can outlive completion or history deletion. Consult the committed row.
            var stored = Store.FindMessage(message.SenderId, message.Id);
            if (stored?.FileName == null || stored.Room != message.Room) return default;
            if (stored.LocalPath != null && File.Exists(stored.LocalPath))
                return new(Saved: stored.LocalPath);
            if (_receives.Count < ReceiveLimit)
            {
                job = new ReceiveJob(stored);
                _receives.Add(key, job);
            }
        }
        if (job == null)
        {
            const string full = "接收队列已满，请稍后重试。";
            ReportReceive(new(message, FileReceiveState.Failed, 0, full));
            return new(Error: full);
        }
        ReportReceive(new(job.Message, FileReceiveState.Queued, 0));
        _ = RunReceiveAsync(job);
        return new(job, Queued: true);
    }

    // A manual request while auto-receive is active joins the existing transfer, including retries.
    private async Task<string> JoinReceiveAsync(ChatMessage message, IProgress<int>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        void Forward(FileReceiveUpdate update)
        {
            if (update.Message.Id == message.Id && update.Message.SenderId == message.SenderId &&
                update.State is FileReceiveState.Receiving or FileReceiveState.Saved)
                progress?.Report(update.Percent);
        }
        if (progress != null) FileReceiveChanged += Forward;
        try
        {
            var request = ScheduleReceive(message);
            if (request.Saved != null) return request.Saved;
            var job = request.Job ?? throw new InvalidOperationException(request.Error ?? "文件邀请已不存在。");
            using var registration = token.Register(() =>
            {
                lock (_receiveLock)
                    if (_receives.GetValueOrDefault((message.SenderId, message.Id)) == job) job.Stop.Cancel();
            });
            var result = await job.Done.Task.ConfigureAwait(false);
            if (result.Error != null) ExceptionDispatchInfo.Throw(result.Error);
            return result.Path!;
        }
        finally { if (progress != null) FileReceiveChanged -= Forward; }
    }

    private sealed class ReceiveProgress(ChatNode owner, ChatMessage message) : IProgress<int>
    {
        public void Report(int value) =>
            owner.ReportReceive(new(message, FileReceiveState.Receiving, Math.Min(value, 99)));
    }

    private async Task RunReceiveAsync(ReceiveJob job)
    {
        var message = job.Message;
        var token = job.Stop.Token;
        bool entered = false;
        string? path = null;
        Exception? failure = null;
        FileReceiveUpdate result;
        try
        {
            // Yield even for the first file so neither the incoming TLS exchange nor UI does disk I/O.
            await _receiveSlot.WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            entered = true;
            token.ThrowIfCancellationRequested();
            var volume = new DriveInfo(Path.GetDirectoryName(FilesDirectory)!);
            if (volume.AvailableFreeSpace - DiskReserve < message.Size)
                throw new IOException("可用磁盘空间不足，请在文件大小之外预留至少 128 MiB 后重试。");
            var progress = new ReceiveProgress(this, message);
            progress.Report(0);
            path = await PullFileAsync(message, progress, token).ConfigureAwait(false);
            var saved = message with { Delivery = new(DeliveryState.Saved), LocalPath = path };
            result = new(saved, FileReceiveState.Saved, 100);
        }
        catch (Exception ex)
        {
            // A failure never reschedules itself. In particular, avoid repeatedly filling a full disk.
            failure = ex;
            result = token.IsCancellationRequested
                ? new(message, FileReceiveState.Cancelled, 0)
                : new(message, FileReceiveState.Failed, 0, ex is OperationCanceledException ? "连接超时，请重试。" : ex.Message);
        }

        lock (_receiveLock) _receives.Remove((message.SenderId, message.Id));
        job.Stop.Dispose();
        ReportReceive(result);
        if (entered) _receiveSlot.Release();
        job.Done.TrySetResult((path, failure));
    }

    private void ReportReceive(FileReceiveUpdate update)
    {
        try { FileReceiveChanged?.Invoke(update); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
    }

    private async Task StopReceivesAsync()
    {
        ReceiveJob[] jobs;
        lock (_receiveLock)
        {
            jobs = _receives.Values.ToArray();
            foreach (var job in jobs) job.Stop.Cancel();
        }
        await Task.WhenAll(jobs.Select(job => job.Done.Task)).ConfigureAwait(false);
        await _receiveSlot.WaitAsync().ConfigureAwait(false);
        _receiveSlot.Dispose();
    }
}
