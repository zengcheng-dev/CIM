using System.Runtime.InteropServices;
using LibVLCSharp.Shared;

namespace CIM.Desktop;

// LibVLC calls these from native threads. A revoked share, a disappearing disk or
// a malformed offset must return a read failure, never escape a native callback.
internal sealed class VideoStreamInput(Stream source) : MediaInput
{
    private readonly byte[] _buffer = new byte[128 * 1024];
    private volatile bool _failed;
    internal bool Failed => _failed;

    public override bool Open(out ulong size)
    {
        size = 0;
        try
        {
            size = checked((ulong)source.Length);
            return Seek(0);
        }
        catch (Exception) { _failed = true; return false; }
    }

    public override int Read(nint buffer, uint length)
    {
        try
        {
            int read = source.Read(_buffer, 0, (int)Math.Min((uint)_buffer.Length, length));
            if (read == 0 && length > 0 && source.Position < source.Length)
                throw new EndOfStreamException();
            if (read > 0) Marshal.Copy(_buffer, 0, buffer, read);
            return read;
        }
        catch (Exception) { _failed = true; return -1; }
    }

    public override bool Seek(ulong offset)
    {
        try
        {
            if (offset > (ulong)source.Length) return false;
            if (source.Position != (long)offset) source.Position = (long)offset;
            return true;
        }
        catch (Exception) { _failed = true; return false; }
    }

    // A seek or replay can reopen the input. VideoPlayer owns the underlying stream.
    public override void Close() { }
}
