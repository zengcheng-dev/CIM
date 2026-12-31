namespace CIM.Core;

public sealed partial class ChatNode
{
    private ArchiveLocations? _locations;
    private ArchiveLocations Locations => LazyInitializer.EnsureInitialized(ref _locations,
        () => new ArchiveLocations(Store.FilesDirectory));
    public string ProfileDirectory => Path.GetDirectoryName(Store.FilesDirectory)!;
    public string FilesDirectory => Locations.Current;
    public string DefaultFilesDirectory => Locations.Default;
    public void ConfigureArchiveDefault(string path) => Locations.ConfigureDefault(path);
    public void ChangeFilesDirectory(string path) => Locations.Set(path);
    private const FileOptions StreamOptions = FileOptions.Asynchronous | FileOptions.SequentialScan;
    private int _activeFileCopies;
    public bool HasActiveFileTransfers => Volatile.Read(ref _activeFileCopies) > 0 || HasActiveReceives;

    // Include manual saves and archiving as well as uploads. A failed copy or cancelled
    // range request must release only its own guard, even with other copies in flight.
    private readonly struct ActiveFileCopy : IDisposable
    {
        private readonly ChatNode _owner;
        public ActiveFileCopy(ChatNode owner)
        {
            _owner = owner;
            Interlocked.Increment(ref owner._activeFileCopies);
        }
        public void Dispose() => Interlocked.Decrement(ref _owner._activeFileCopies);
    }

    public Task<int> SendFileAsync(string room, string path, CancellationToken token = default)
    {
        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException("找不到要发送的文件。");
        if (file.Length > Wire.MaxFile) throw new ArgumentException("文件不能超过 16 GB。");
        if (!Wire.ValidFileName(file.Name)) throw new ArgumentException("请先将文件改为较短、通用的文件名。");
        var packet = NewPacket("offer") with { FileName = file.Name, Size = file.Length };
        return SendAsync(room, packet, file, token);
    }

    private async Task ArchiveOfferAsync(ChatMessage message, FileInfo file, Peer[] targets, CancellationToken token)
    {
        using var transfer = new ActiveFileCopy(this);
        var archive = await ArchiveAsync(file.Name, async output =>
        {
            await using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.Read, 65536, StreamOptions);
            var hash = await Wire.CopyAsync(input, output, message.Size, null, token).ConfigureAwait(false);
            if (input.Length != message.Size || File.GetLastWriteTimeUtc(file.FullName) != file.LastWriteTimeUtc)
                throw new IOException("复制期间文件已更改，请重新发送。");
            return hash;
        }, token).ConfigureAwait(false);
        try
        {
            if (!Store.Append(message with { LocalPath = archive.Path }, false,
                    targets.Select(p => p.Id).ToArray(), archive.Digest))
                throw new InvalidOperationException("文件邀请重复，请重新发送。");
        }
        catch
        {
            File.Delete(archive.Path);
            throw;
        }
    }

    private async Task<(string Path, string Digest)> ArchiveAsync(string name, Func<Stream, Task<byte[]>> write,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = ArchiveLocations.EnsureDirectory(FilesDirectory);
        // Only a locally generated key selects the destination folder. Never overwrite another invitation.
        var folder = Path.Combine(root.FullName, Guid.NewGuid().ToString("N"));
        var temp = folder + ".part";
        var path = Path.Combine(folder, OperatingSystem.IsAndroid() ? AttachmentFiles.AndroidName(name) : name);
        bool created = false;
        try
        {
            byte[] digest;
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, StreamOptions))
            {
                created = true;
                digest = await write(output).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(folder);
            File.Move(temp, path);
            created = false;
            return (path, Convert.ToHexString(digest));
        }
        finally { if (created) File.Delete(temp); }
    }

    private bool Unchanged(FileOffer offer)
    {
        var file = new FileInfo(offer.Path);
        return Locations.Contains(file) && file.Exists && file.Length == offer.Size
            && file.LastWriteTimeUtc.Ticks == offer.LastWriteTicks
            && !file.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    private async Task ServeAsync(string sender, Packet request, Stream stream, CancellationToken token)
    {
        // The requester can select an invitation, never an arbitrary local path.
        var offer = Store.FindOffer(Id, request.Id, sender);
        if (offer == null || !Unchanged(offer))
        {
            await Wire.WriteAsync(stream, NewPacket("gone", request.Id), token);
            return;
        }
        using var transfer = new ActiveFileCopy(this);
        await using var input = new FileStream(offer.Path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 65536, StreamOptions);
        await Wire.WriteAsync(stream, NewPacket("file", request.Id) with { Size = offer.Size }, token);
        var hash = await Wire.CopyAsync(input, stream, offer.Size, null, token);
        if (Unchanged(offer) && Convert.ToHexString(hash) == offer.Digest)
            await Wire.WriteAsync(stream, NewPacket("end", request.Id) with { Text = offer.Digest }, token);
        else
            await Wire.WriteAsync(stream, NewPacket("gone", request.Id), token);
    }

    public Task<string> ReceiveFileAsync(ChatMessage message, IProgress<int>? progress = null,
        CancellationToken token = default) =>
        _autoReceive && message.SenderId != Id
            ? JoinReceiveAsync(message, progress, token)
            : PullFileAsync(message, progress, token);

    private async Task<string> PullFileAsync(ChatMessage message, IProgress<int>? progress, CancellationToken token)
    {
        if (!Wire.ValidFileName(message.FileName) || message.Size is < 0 or > Wire.MaxFile)
            throw new ArgumentException("无效的文件邀请。");
        token.ThrowIfCancellationRequested();
        if (message.LocalPath != null && new FileInfo(message.LocalPath) is { Exists: true } local &&
            Locations.Contains(local))
            return local.FullName;
        var sender = RequirePeer(message.SenderId);
        using var transfer = new ActiveFileCopy(this);
        var archive = await ArchiveAsync(message.FileName!, async output =>
        {
            byte[]? hash = null;
            await _transport.ConnectAsync(sender, async (stream, ct) =>
            {
                await Wire.WriteAsync(stream, NewPacket("get", message.Id), ct);
                var header = await Wire.ReadAsync(stream, ct);
                if (header.Kind != "file" || header.Id != message.Id || header.Size != message.Size)
                    throw new InvalidOperationException("文件邀请已失效，请对方重新发送。");
                hash = await Wire.CopyAsync(stream, output, message.Size, progress, ct);
                var footer = await Wire.ReadAsync(stream, ct);
                if (footer.Kind != "end" || footer.Id != message.Id || footer.Text != Convert.ToHexString(hash))
                    throw new InvalidDataException("文件校验失败，请重新接收。");
            }, token).ConfigureAwait(false);
            return hash!;
        }, token).ConfigureAwait(false);
        if (!_closing || _autoReceive)
        {
            Store.Update(message.SenderId, message.Id, new Delivery(DeliveryState.Saved), archive.Path);
            if (!_closing) Changed?.Invoke(message.Room);
        }
        return archive.Path;
    }

    public async Task DownloadAsync(ChatMessage message, string destination, IProgress<int>? progress = null,
        CancellationToken token = default)
    {
        destination = Path.GetFullPath(destination);
        if (File.Exists(destination)) throw new IOException("文件已存在，请换一个保存名称。");
        using var transfer = new ActiveFileCopy(this);
        var local = await ReceiveFileAsync(message, progress, token).ConfigureAwait(false);
        var temp = Path.Combine(Path.GetDirectoryName(destination)!, $".cim-{Guid.NewGuid():N}.part");
        bool created = false;
        try
        {
            await using var input = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, StreamOptions);
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, StreamOptions))
            {
                created = true;
                await input.CopyToAsync(output, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, destination);
            created = false;
        }
        finally
        {
            if (created) File.Delete(temp);
        }
    }
}
