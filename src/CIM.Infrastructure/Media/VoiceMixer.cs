using System.Buffers.Binary;
using NAudio.Wave;

namespace CIM.Infrastructure;

/// <summary>Independent short queues let simultaneous speakers overlap without building a playback backlog.</summary>
internal sealed class VoiceMixer : IWaveProvider
{
    internal const int Rate = 16_000;
    internal const int QueueSamples = Rate / 5; // at most 200 ms per speaker
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Queue<short>> _voices = [];
    private readonly Stack<Queue<short>> _empty = [];
    public WaveFormat WaveFormat { get; } = new(Rate, 16, 1);

    internal void Add(string senderId, ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length is 0 or > 8192 || (pcm.Length & 1) != 0) return;
        lock (_gate)
        {
            if (!_voices.TryGetValue(senderId, out var voice))
            {
                if (_voices.Count >= 64) return;
                _voices[senderId] = voice = _empty.TryPop(out var reuse) ? reuse : new Queue<short>(QueueSamples);
            }
            if (pcm.Length > QueueSamples * 2) pcm = pcm[^(QueueSamples * 2)..];
            while (voice.Count + pcm.Length / 2 > QueueSamples) voice.Dequeue();
            for (var i = 0; i < pcm.Length; i += 2)
                voice.Enqueue(BinaryPrimitives.ReadInt16LittleEndian(pcm[i..]));
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        var bytes = buffer.AsSpan(offset, count);
        Span<int> mixed = count <= 4096 ? stackalloc int[count / 2] : new int[count / 2];
        mixed.Clear();
        lock (_gate)
        {
            foreach (var (sender, voice) in _voices)
            {
                for (int i = 0; i < mixed.Length && voice.TryDequeue(out var sample); i++)
                    mixed[i] += sample;
                if (voice.Count == 0)
                {
                    _voices.Remove(sender);
                    _empty.Push(voice);
                }
            }
        }
        for (var i = 0; i < mixed.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes[(2 * i)..],
                (short)Math.Clamp(mixed[i], short.MinValue, short.MaxValue));
        return mixed.Length * 2;
    }
}
