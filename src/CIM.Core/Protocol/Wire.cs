using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CIM.Core;

// After the handshake a chat connection can transition into a file transfer or a meeting stream.
// The authenticated connection determines the sender. Filesystem paths stay local.
internal sealed record Packet(string Kind, string Id, string Name, int Port,
    bool Lobby = false, string Text = "", string? FileName = null, long Size = 0, int Version = 1,
    string? GroupId = null, ChatGroup? Group = null, bool ScreenFeedback = false, bool AttendedControl = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    int ScreenPort = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    byte[]? ScreenSeed = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool HighRateScreen = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool ScreenStrips = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool ScreenHevc = false);

internal interface ITransferProgress : IProgress<int>
{
    void ReportBytes(long transferred);
}

internal static class Wire
{
    private const int MaxFrame = 64 * 1024;
    public const long MaxFile = 16L * 1024 * 1024 * 1024;
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(20);

    internal static bool ValidName(string? name) => name is { Length: <= 24 }
        && !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl);

    internal static bool ValidFileName(string? name) => name is { Length: > 0 and <= 240 }
        && name.Trim() == name && !name.EndsWith('.') && !name.Any(char.IsControl)
        && name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) < 0
        && !Regex.IsMatch(name, @"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³]) *(?:\.|\z)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
        && !name.Any(c => c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069');

    public static async Task WriteAsync(Stream stream, Packet packet, CancellationToken token)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
        timer.CancelAfter(Idle);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(packet);
        if (bytes.Length > MaxFrame) throw new InvalidDataException();
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
        await stream.WriteAsync(header, timer.Token);
        await stream.WriteAsync(bytes, timer.Token);
    }

    public static async Task<Packet> ReadAsync(Stream stream, CancellationToken token)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
        timer.CancelAfter(Idle);
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, timer.Token);
        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > MaxFrame) throw new InvalidDataException();
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, timer.Token);
        var packet = JsonSerializer.Deserialize<Packet>(bytes);
        if (packet is not { Version: 1, Port: >= 1 and <= 65535, Text.Length: <= 8000, Kind.Length: > 0 and <= 64 }
            || !Guid.TryParseExact(packet.Id, "N", out _) || !ValidName(packet.Name))
            throw new InvalidDataException();
        return packet;
    }

    // Only the byte count and digest cross the wire. Local block sizes can change independently.
    public static Task<byte[]> CopyAsync(Stream source, Stream target, long length,
        IProgress<int>? progress, CancellationToken token) =>
        CopyBlocksAsync(source, target, length, progress, token, digest: true);

    // Shared ranges have no digest frame. The reader verifies each range and its
    // length over the authenticated connection. Never skip SHA-256 for chat files.
    internal static Task CopySharedAsync(SharedReadStream source, Stream target,
        IProgress<int>? progress, CancellationToken token) =>
        CopyBlocksAsync(source, target, source.Length, progress, token, digest: false);

    private static async Task<byte[]> CopyBlocksAsync(Stream source, Stream target, long length,
        IProgress<int>? progress, CancellationToken token, bool digest)
    {
        token.ThrowIfCancellationRequested();
        using var hash = digest ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        if (length == 0) return hash?.GetHashAndReset() ?? [];
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
        int blockSize = length >= 1024 * 1024 ? 256 * 1024 : 64 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(length > blockSize ? 2 * blockSize : (int)length);
        try
        {
            long copied = 0;
            int offset = 0, last = -1;
            var detailed = progress as ITransferProgress;
            detailed?.ReportBytes(0);
            var current = buffer.AsMemory(offset, (int)Math.Min(length, blockSize));
            await ReadBlockAsync(source, current, timer).ConfigureAwait(false);
            while (true)
            {
                // Fill the other half while the current block is written and hashed.
                // Both I/O operations must drain before returning pooled memory, even on error.
                timer.CancelAfter(Idle);
                var writing = target.WriteAsync(current, timer.Token);
                if (writing.IsCompleted)
                {
                    writing.GetAwaiter().GetResult();
                    writing = default;
                }
                try
                {
                    var block = current;
                    ValueTask reading = default;
                    copied += current.Length;
                    if (copied < length)
                    {
                        offset = blockSize - offset;
                        current = buffer.AsMemory(offset, (int)Math.Min(length - copied, blockSize));
                        reading = ReadBlockAsync(source, current, timer);
                    }
                    try { hash?.AppendData(block.Span); }
                    finally { await reading.ConfigureAwait(false); }
                }
                finally { await writing.ConfigureAwait(false); }
                if (detailed != null) detailed.ReportBytes(copied);
                else if (progress != null)
                {
                    int percent = (int)(100 * copied / length);
                    if (percent != last) progress.Report(last = percent);
                }
                token.ThrowIfCancellationRequested();
                if (copied == length) return hash?.GetHashAndReset() ?? [];
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask ReadBlockAsync(Stream source, Memory<byte> block, CancellationTokenSource timer)
    {
        // Coalesce short TLS reads before hashing/writing to disk. Never consume the following frame.
        while (!block.IsEmpty)
        {
            timer.CancelAfter(Idle);
            int read = await source.ReadAsync(block, timer.Token).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException();
            block = block[read..];
        }
    }
}
