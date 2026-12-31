using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CIM.Core;

// After the handshake a chat connection can transition into a file transfer or a meeting stream.
// The authenticated connection determines the sender. Filesystem paths stay local.
internal sealed record Packet(string Kind, string Id, string Name, int Port,
    bool Lobby = false, string Text = "", string? FileName = null, long Size = 0, int Version = 1,
    string? GroupId = null, ChatGroup? Group = null, bool ScreenFeedback = false, bool AttendedControl = false);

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

    // Restrict both sides to the offered byte count; reset the timeout on progress.
    public static async Task<byte[]> CopyAsync(Stream source, Stream target, long length,
        IProgress<int>? progress, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var remaining = length;
            var last = -1;
            while (remaining > 0)
            {
                timer.CancelAfter(Idle);
                int count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), timer.Token)
                    .ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException();
                hash.AppendData(buffer, 0, count);
                await target.WriteAsync(buffer.AsMemory(0, count), timer.Token).ConfigureAwait(false);
                remaining -= count;
                if (progress == null) continue;
                int percent = (int)(100 * (length - remaining) / length);
                if (percent != last) progress.Report(last = percent);
            }
            return hash.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
