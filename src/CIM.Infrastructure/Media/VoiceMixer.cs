using System.Buffers.Binary;
using NAudio.Wave;

namespace CIM.Infrastructure;

/// <summary>Independent short queues let simultaneous speakers overlap without building a playback backlog.</summary>
internal sealed class VoiceMixer : IWaveProvider
{
    internal const int Rate = 16_000;
    internal const int QueueSamples = Rate / 5; // at most 200 ms per speaker
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Voice> _voices = [];
    private readonly Stack<Voice> _empty = [];
    public WaveFormat WaveFormat { get; } = new(Rate, 16, 1);

    // Keep PCM in wire order. Each callback does at most two contiguous reads per speaker.
    private sealed class Voice
    {
        private readonly byte[] _pcm = new byte[QueueSamples * 2];
        private int _write, _available;

        public void Append(ReadOnlySpan<byte> input)
        {
            if (input.Length > _pcm.Length) input = input[^_pcm.Length..];
            int first = Math.Min(input.Length, _pcm.Length - _write);
            input[..first].CopyTo(_pcm.AsSpan(_write));
            input[first..].CopyTo(_pcm);
            _write = (_write + input.Length) % _pcm.Length;
            _available = Math.Min(_available + input.Length, _pcm.Length);
        }

        public bool MixAndDrain(Span<int> mix)
        {
            int start = (_write + _pcm.Length - _available) % _pcm.Length;
            int length = Math.Min(_available, mix.Length * 2);
            int first = Math.Min(length, _pcm.Length - start);
            Sum(_pcm.AsSpan(start, first), mix);
            Sum(_pcm.AsSpan(0, length - first), mix[(first / 2)..]);
            _available -= length;
            return _available == 0;
        }

        private static void Sum(ReadOnlySpan<byte> bytes, Span<int> mix)
        {
            for (int i = 0; i < bytes.Length / 2; i++)
                mix[i] += BinaryPrimitives.ReadInt16LittleEndian(bytes[(i * 2)..]);
        }
    }

    internal void Add(string senderId, ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length is 0 or > 8192 || (pcm.Length & 1) != 0) return;
        lock (_gate)
        {
            if (!_voices.TryGetValue(senderId, out var voice))
            {
                if (_voices.Count >= 64) return;
                _voices[senderId] = voice = _empty.TryPop(out var reuse) ? reuse : new Voice();
            }
            voice.Append(pcm);
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        var bytes = buffer.AsSpan(offset, count)[..(count & ~1)];
        // The longest possible mix is 200 ms. Avoid allocating a scratch array on the audio thread.
        Span<int> mixed = stackalloc int[Math.Min(bytes.Length / 2, QueueSamples)];
        lock (_gate)
        {
            if (_voices.Count == 0)
            {
                bytes.Clear();
                return bytes.Length;
            }
            mixed.Clear();
            foreach (var (sender, voice) in _voices)
            {
                if (voice.MixAndDrain(mixed))
                {
                    _voices.Remove(sender);
                    _empty.Push(voice);
                }
            }
        }
        for (int i = 0; i < mixed.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes[(2 * i)..],
                (short)Math.Clamp(mixed[i], short.MinValue, short.MaxValue));
        bytes[(mixed.Length * 2)..].Clear();
        return bytes.Length;
    }
}
