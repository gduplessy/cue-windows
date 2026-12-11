// Ported from macos/Sources/CueCore/Audio/LockFreeRingBuffer.swift @ upstream 3c93cab
// Windows: retained for upstream test parity (AudioAndDetectorTests); WASAPI capture uses Channel<AudioFrame>.

namespace Cue.Core.Audio;

/// <summary>
/// Real-time audio-thread-safe Single-Producer Single-Consumer (SPSC) ring buffer for float32 PCM samples.
/// Safe to write from a capture callback without allocating or taking locks.
/// </summary>
public sealed class LockFreeAudioRingBuffer
{
    public const int MinCapacity = 1024;
    public const int MaxCapacity = 1 << 24; // 16,777,216 samples (~64 MB)

    private readonly float[] _buffer;
    private readonly ulong _mask;
    private ulong _writeIndex;
    private ulong _readIndex;

    /// <summary>
    /// Creates a ring buffer whose capacity is rounded up to the next power of two,
    /// clamped to <c>[MinCapacity, MaxCapacity]</c> to prevent integer overflow or runaway allocation.
    /// </summary>
    public LockFreeAudioRingBuffer(int minimumCapacity)
    {
        var clamped = Math.Min(Math.Max(MinCapacity, minimumCapacity), MaxCapacity);
        var size = MinCapacity;
        while (size < clamped)
        {
            size <<= 1;
        }

        Capacity = size;
        _mask = (ulong)(size - 1);
        _buffer = new float[size];
    }

    public int Capacity { get; }

    /// <summary>Number of samples currently buffered and ready for reading, clamped to <c>0...Capacity</c>.</summary>
    public int AvailableToRead
    {
        get
        {
            // Load readIndex before writeIndex so `w - r` never underflows even under concurrent reads.
            var r = Volatile.Read(ref _readIndex);
            var w = Volatile.Read(ref _writeIndex);
            var available = unchecked(w - r);
            return (int)Math.Min((ulong)Capacity, available);
        }
    }

    /// <summary>Approximate free capacity available for writing, clamped to <c>0...Capacity</c>.</summary>
    public int AvailableToWrite => Capacity - AvailableToRead;

    /// <summary>Writes up to <c>source.Length</c> samples. Returns the number of samples actually written.</summary>
    public int Write(ReadOnlySpan<float> source)
    {
        var count = source.Length;
        if (count <= 0)
        {
            return 0;
        }

        var w = _writeIndex; // producer owns writeIndex (relaxed)
        var r = Volatile.Read(ref _readIndex);
        var used = unchecked(w - r);
        var cap64 = (ulong)Capacity;
        var freeSpace = used >= cap64 ? 0 : (int)(cap64 - used);
        var toWrite = Math.Min(count, freeSpace);
        if (toWrite <= 0)
        {
            return 0;
        }

        var start = (int)(w & _mask);
        var firstPart = Math.Min(toWrite, Capacity - start);
        source[..firstPart].CopyTo(_buffer.AsSpan(start));
        var remaining = toWrite - firstPart;
        if (remaining > 0)
        {
            source.Slice(firstPart, remaining).CopyTo(_buffer.AsSpan(0));
        }

        Volatile.Write(ref _writeIndex, unchecked(w + (ulong)toWrite));
        return toWrite;
    }

    /// <summary>Reads up to <c>destination.Length</c> samples into <paramref name="destination"/>. Returns samples read.</summary>
    public int Read(Span<float> destination)
    {
        var maxCount = destination.Length;
        if (maxCount <= 0)
        {
            return 0;
        }

        var r = _readIndex; // consumer owns readIndex (relaxed)
        var w = Volatile.Read(ref _writeIndex);
        var available = (int)Math.Min((ulong)Capacity, unchecked(w - r));
        var toRead = Math.Min(maxCount, available);
        if (toRead <= 0)
        {
            return 0;
        }

        var start = (int)(r & _mask);
        var firstPart = Math.Min(toRead, Capacity - start);
        _buffer.AsSpan(start, firstPart).CopyTo(destination);
        var remaining = toRead - firstPart;
        if (remaining > 0)
        {
            _buffer.AsSpan(0, remaining).CopyTo(destination[firstPart..]);
        }

        Volatile.Write(ref _readIndex, unchecked(r + (ulong)toRead));
        return toRead;
    }

    /// <summary>
    /// Drops all unread samples by advancing the consumer read cursor to the latest write position.
    /// Safe to invoke from the consumer side or when quiescent without racing the producer's write cursor.
    /// </summary>
    public void Clear()
    {
        var w = Volatile.Read(ref _writeIndex);
        Volatile.Write(ref _readIndex, w);
    }

    /// <summary>Alias for <see cref="Clear"/> providing SPSC-safe reset semantics.</summary>
    public void Reset() => Clear();
}
