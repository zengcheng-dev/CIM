using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;

namespace CIM.Core;

public enum FileReceiveState { Queued, Receiving, Saved, Failed, Cancelled, Waiting }

public sealed record FileReceiveUpdate(ChatMessage Message, FileReceiveState State, int Percent, string? Error = null)
{
    public long BytesPerSecond { get; init; }
}

public sealed partial class ChatNode
{
    private const long DiskReserve = 128L * 1024 * 1024;
    private const int ReceiveLimit = 64;
    private const int RecoveryLimit = 2;
    private readonly Lock _receiveLock = new();
    private readonly SemaphoreSlim _receiveSlot = new(1, 1);
    private readonly Dictionary<(string Sender, string Id), ReceiveJob> _receives = [];
    private readonly Dictionary<(string Sender, string Id), (ChatMessage Message, int Attempts)> _waiting = [];
    private volatile bool _autoReceive;

    private sealed class ReceiveJob(ChatMessage message, int? previousAttempts = null)
    {
        public ChatMessage Message { get; } = message;
        public int? PreviousAttempts { get; } = previousAttempts;
        public bool Reconnected { get; set; }
        public CancellationTokenSource Stop { get; } = new();
        public TaskCompletionSource<(string? Path, Exception? Error)> Done { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public event Action<FileReceiveUpdate>? FileReceiveChanged;

    public bool HasActiveReceives
    {
        get { lock (_receiveLock) return _receives.Count != 0; }
    }

    // Only previously queued transfers have a marker. A missing local file is never a reason to fetch it.
    public void EnableAutoReceive()
    {
        lock (_receiveLock)
        {
            if (_autoReceive || _closing) return;
            foreach (var item in Store.PendingReceives(Id, ReceiveLimit))
            {
                var m = item.Message;
                if (item.Attempts is < 0 or >= RecoveryLimit || !Guid.TryParseExact(m.Id, "N", out _) ||
                    !Wire.ValidFileName(m.FileName) || m.Size is < 0 or > Wire.MaxFile ||
                    (m.Room != Lobby && m.Room != m.SenderId && !IsMember(m.Room, m.SenderId))) continue;
                _waiting[(m.SenderId, m.Id)] = item;
            }
            _autoReceive = true;
        }
        foreach (var sender in _online.Keys) ResumeReceives(sender);
    }

    public bool IsAwaitingReceive(ChatMessage message)
    {
        lock (_receiveLock) return _waiting.ContainsKey((message.SenderId, message.Id));
    }

    private void ResumeReceives(string sender)
    {
        if (!_autoReceive || _closing) return;
        ChatMessage[] offers;
        lock (_receiveLock)
        {
            if (_waiting.Count == 0) return;
            offers = _waiting.Values.Where(x => x.Message.SenderId == sender).Select(x => x.Message).ToArray();
        }
        foreach (var offer in offers) ScheduleReceive(offer, resume: true);
    }

    public bool IsReceiving(ChatMessage message)
    {
        lock (_receiveLock) return _receives.ContainsKey((message.SenderId, message.Id));
    }

    public bool CancelReceive(ChatMessage message)
    {
        ChatMessage waiting;
        lock (_receiveLock)
        {
            var key = (message.SenderId, message.Id);
            if (_receives.TryGetValue(key, out var job))
            {
                CancelJob(job);
                return true;
            }
            if (!_waiting.Remove(key, out var item)) return false;
            waiting = item.Message;
            ForgetReceive(waiting);
        }
        ReportReceive(new(waiting, FileReceiveState.Cancelled, 0));
        return true;
    }

    private void CancelJob(ReceiveJob job)
    {
        ForgetReceive(job.Message);
        job.Stop.Cancel();
    }

    private void ForgetReceive(ChatMessage message)
    {
        try { Store.TrackReceive(Id, message, null); }
        catch (Exception ex) { Notify("无法更新接收记录。" + ex.Message); }
    }

    public bool RetryReceive(ChatMessage message) => ScheduleReceive(message).Queued;

    private readonly record struct ReceiveRequest(ReceiveJob? Job = null, bool Queued = false,
        string? Saved = null, string? Error = null);

    private bool AppendInvitation(ChatMessage message)
    {
        ReceiveJob? job = null;
        lock (_receiveLock)
        {
            if (_receives.ContainsKey((message.SenderId, message.Id))) return false;
            bool queue = _receives.Count + _waiting.Count < ReceiveLimit;
            if (!Store.Append(message, true, pendingReceiver: queue ? Id : null)) return false;
            if (_closing) return true;
            if (queue)
            {
                job = new ReceiveJob(message);
                _receives.Add((message.SenderId, message.Id), job);
            }
        }
        StartReceive(message, job);
        return true;
    }

    private ReceiveRequest ScheduleReceive(ChatMessage message, bool resume = false)
    {
        ReceiveJob? job = null;
        lock (_receiveLock)
        {
            if (_closing || !_autoReceive || message.SenderId == Id) return default;
            var key = (message.SenderId, message.Id);
            if (_receives.TryGetValue(key, out var pending)) return new(pending);
            bool waiting = _waiting.TryGetValue(key, out var item);
            if (resume && (!waiting || !_online.ContainsKey(message.SenderId))) return default;
            // A stale UI row can outlive completion or history deletion. Consult the committed row.
            var stored = Store.FindMessage(message.SenderId, message.Id);
            if (stored?.FileName == null || stored.Room != message.Room) return default;
            if (stored.LocalPath != null)
                return Locations.Contains(new FileInfo(stored.LocalPath))
                    ? new(Saved: stored.LocalPath) : new(Error: "本机副本已被移走或删除。");
            if (waiting || _receives.Count + _waiting.Count < ReceiveLimit)
            {
                if (!resume) Store.TrackReceive(Id, stored, 0);
                _waiting.Remove(key);
                job = new ReceiveJob(stored, resume ? item.Attempts : null);
                _receives.Add(key, job);
            }
        }
        return StartReceive(message, job);
    }

    private ReceiveRequest StartReceive(ChatMessage message, ReceiveJob? job)
    {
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
                    if (_receives.GetValueOrDefault((message.SenderId, message.Id)) == job) CancelJob(job);
            });
            var result = await job.Done.Task.ConfigureAwait(false);
            if (result.Error != null) ExceptionDispatchInfo.Throw(result.Error);
            return result.Path!;
        }
        finally { if (progress != null) FileReceiveChanged -= Forward; }
    }

    private sealed class ReceiveProgress(ChatNode owner, ChatMessage message) : ITransferProgress
    {
        private long _sampleTime, _sampleBytes, _rate;

        // Report by elapsed time, even if a large file has not advanced a whole percent.
        public void ReportBytes(long transferred)
        {
            var now = Stopwatch.GetTimestamp();
            if (transferred == 0) { _sampleTime = now; return; }
            var seconds = Stopwatch.GetElapsedTime(_sampleTime, now).TotalSeconds;
            if (seconds < 0.25 && transferred < message.Size) return;
            var speed = (long)((transferred - _sampleBytes) / Math.Max(0.001, seconds));
            _rate = _rate == 0 ? speed : (_rate + speed) / 2;
            _sampleTime = now;
            _sampleBytes = transferred;
            Report((int)(100 * transferred / message.Size));
        }

        public void Report(int value) =>
            owner.ReportReceive(new(message, FileReceiveState.Receiving, Math.Min(value, 99)) { BytesPerSecond = _rate });
    }

    private async Task RunReceiveAsync(ReceiveJob job)
    {
        var message = job.Message;
        var token = job.Stop.Token;
        bool entered = false;
        string? path = null;
        Exception? failure = null;
        int attempts = job.PreviousAttempts ?? 0;
        FileReceiveUpdate result;
        try
        {
            // Yield even for the first file so neither the incoming TLS exchange nor UI does disk I/O.
            await _receiveSlot.WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            entered = true;
            token.ThrowIfCancellationRequested();
            // On Unix, the path passed to statvfs must already exist.
            if (!OperatingSystem.IsWindows() && !Directory.Exists(FilesDirectory))
                ArchiveLocations.EnsureDirectory(FilesDirectory);
            var volume = new DriveInfo(FilesDirectory);
            if (volume.AvailableFreeSpace - DiskReserve < message.Size)
                throw new IOException("可用磁盘空间不足，请在文件大小之外预留至少 128 MiB 后重试。");
            lock (_receiveLock)
            {
                // Only a new presence or endpoint during this attempt can justify an immediate retry.
                // Duplicate announcements or a rename may replace the Peer object without a reconnect.
                job.Reconnected = false;
                if (!_online.ContainsKey(message.SenderId))
                    throw new SocketException((int)SocketError.NotConnected);
                if (job.PreviousAttempts != null)
                {
                    // Charge retries only when the worker starts, before any network I/O, even across crashes.
                    token.ThrowIfCancellationRequested();
                    attempts++;
                    Store.TrackReceive(Id, message, attempts < RecoveryLimit ? attempts : null);
                }
            }
            var progress = new ReceiveProgress(this, message);
            progress.Report(0);
            path = await PullFileAsync(message, progress, token).ConfigureAwait(false);
            var saved = message with { Delivery = new(DeliveryState.Saved), LocalPath = path };
            result = new(saved, FileReceiveState.Saved, 100);
        }
        catch (Exception ex)
        {
            failure = ex;
            result = token.IsCancellationRequested
                ? new(message, FileReceiveState.Cancelled, 0)
                : new(message, FileReceiveState.Failed, 0, ex is OperationCanceledException ? "连接超时，请重试。" : ex.Message);
        }

        bool reconnected = false;
        lock (_receiveLock)
        {
            var key = (message.SenderId, message.Id);
            _receives.Remove(key);
            // User cancellation and history deletion already revoked the marker. Shutdown keeps it.
            if (failure != null && !token.IsCancellationRequested && !_closing)
            {
                bool disconnected = failure is SocketException or EndOfStreamException
                    or OperationCanceledException or TimeoutException or IOException { InnerException: SocketException }
                    || (failure is InvalidOperationException && !_online.ContainsKey(message.SenderId));
                if (attempts < RecoveryLimit && disconnected)
                {
                    _waiting[key] = (message, attempts);
                    result = new(message, FileReceiveState.Waiting, 0);
                    // The sender may already have restarted while the previous socket was timing out.
                    reconnected = job.Reconnected && _online.ContainsKey(message.SenderId);
                }
                else ForgetReceive(message);
            }
        }
        job.Stop.Dispose();
        ReportReceive(result);
        if (entered) _receiveSlot.Release();
        job.Done.TrySetResult((path, failure));
        if (reconnected) ResumeReceives(message.SenderId);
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
            _waiting.Clear();
            jobs = _receives.Values.ToArray();
            foreach (var job in jobs) job.Stop.Cancel();
        }
        await Task.WhenAll(jobs.Select(job => job.Done.Task)).ConfigureAwait(false);
        await _receiveSlot.WaitAsync().ConfigureAwait(false);
        _receiveSlot.Dispose();
    }
}
