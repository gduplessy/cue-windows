// Windows: the per-channel feed/result tasks of AppleSpeechEngine.swift (ChannelPipeline).

using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using Cue.Core.Audio;

namespace Cue.Speech;

/// <summary>Recognizer state of one channel. Called from a single thread.</summary>
internal interface IChannelProcessor : IDisposable
{
    void Accept(float[] chunk16k);

    /// <summary>Finalizes pending text; no <see cref="Accept"/> follows.</summary>
    void Finish();
}

/// <summary>
/// Reads one channel's <see cref="AudioFrame"/>s, resamples them to 16 kHz once and feeds the processor ~100 ms chunks.
/// Reading is decoupled from decoding so that a long offline decode never makes the bounded capture channel drop audio.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "The token sources use no timer or wait handle; disposing them would race Cancel.")]
internal sealed class ChannelPipeline
{
    public const int SampleRate = 16_000;
    public const int ChunkSamples = SampleRate / 10;
    public const int QueueCapacity = 300; // 30 seconds of 100 ms chunks

    // Windows: modified_beam_search hallucinates words ("AND" every ~2 s) on exact digital zeros, which is what the
    // remote channel carries whenever nothing renders. Noise at -80 dBFS is inaudible and stops it.
    private const float DitherAmplitude = 1e-4f;

    private readonly Random _dither = new(1);

    private readonly ChannelReader<AudioFrame> _audio;
    private readonly RemotePitch? _pitch;
    private readonly IChannelProcessor _processor;
    private readonly Action<Exception> _onError;
    private readonly CancellationTokenSource _finish = new();
    private readonly CancellationTokenSource _cancel = new();
    private readonly Channel<float[]> _chunks;

    private readonly Task _completion;
    private int _droppedChunks;

    public ChannelPipeline(
        ChannelReader<AudioFrame> audio,
        IChannelProcessor processor,
        Action<Exception> onError,
        Action<int>? onDropped = null, RemotePitch? pitch = null)
    {
        _pitch = pitch;
        _audio = audio;
        _processor = processor;
        _onError = onError;
        _chunks = Channel.CreateBounded<float[]>(
            new BoundedChannelOptions(QueueCapacity)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.DropOldest,
            },
            _ =>
            {
                var dropped = Interlocked.Increment(ref _droppedChunks);
                onDropped?.Invoke(dropped);
            });
        var pump = Task.Run(PumpAsync);
        var decode = Task.Factory.StartNew(
            Decode, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _completion = Task.WhenAll(pump, decode);
    }

    public int DroppedChunks => Volatile.Read(ref _droppedChunks);

    /// <summary>Consumes the audio already queued, finalizes pending text, then completes.</summary>
    public Task FinishAsync()
    {
        _finish.Cancel();
        return _completion;
    }

    /// <summary>Stops without emitting anything further.</summary>
    public Task CancelAsync()
    {
        _cancel.Cancel();
        _finish.Cancel();
        return _completion;
    }

    private async Task PumpAsync()
    {
        var resampler = new StreamingSincResampler(SampleRate);
        var pending = new List<float>(ChunkSamples * 2);
        try
        {
            try
            {
                while (await _audio.WaitToReadAsync(_finish.Token).ConfigureAwait(false))
                {
                    while (!_finish.IsCancellationRequested && _audio.TryRead(out var frame))
                    {
                        Feed(frame, resampler, pending);
                    }

                    _finish.Token.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException)
            {
                // Only what is queued now, so that a capture still writing cannot hold the stop open.
                var queued = _audio.CanCount ? _audio.Count : AudioFrameChannel.Capacity;
                for (var i = 0; i < queued && _audio.TryRead(out var frame); i++)
                {
                    Feed(frame, resampler, pending);
                }
            }

            resampler.Flush(pending);
            Emit(pending, all: true);
        }
#pragma warning disable CA1031 // A failed channel is reported; it must not take the process down.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _onError(error);
        }
        finally
        {
            _chunks.Writer.TryComplete();
        }
    }

    private void Feed(AudioFrame frame, StreamingSincResampler resampler, List<float> pending)
    {
        // Zero-filled stretches are ordinary silence, not a failure: they are fed too (endpoints depend on them).
        resampler.Process(frame.Samples.Span, frame.SampleRate, pending);
        Emit(pending, all: false);
    }

    private void Emit(List<float> pending, bool all)
    {
        var offset = 0;
        while (pending.Count - offset >= ChunkSamples || (all && pending.Count > offset))
        {
            var chunk = new float[Math.Min(ChunkSamples, pending.Count - offset)];
            pending.CopyTo(offset, chunk, 0, chunk.Length);
            _pitch?.Sample(chunk);
            Dither(chunk);
            offset += chunk.Length;
            _chunks.Writer.TryWrite(chunk);
        }

        pending.RemoveRange(0, offset);
    }

    private void Dither(float[] chunk)
    {
        for (var i = 0; i < chunk.Length; i++)
        {
#pragma warning disable CA5394 // Not a security use: audio dither.
            chunk[i] += ((_dither.NextSingle() * 2) - 1) * DitherAmplitude;
#pragma warning restore CA5394
        }
    }

    private void Decode()
    {
        try
        {
            var reader = _chunks.Reader;
            while (reader.WaitToReadAsync(_cancel.Token).AsTask().GetAwaiter().GetResult())
            {
                while (!_cancel.IsCancellationRequested && reader.TryRead(out var chunk))
                {
                    _processor.Accept(chunk);
                }

                _cancel.Token.ThrowIfCancellationRequested();
            }

            if (!_cancel.IsCancellationRequested)
            {
                _processor.Finish();
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled: discard.
        }
#pragma warning disable CA1031 // A failed channel is reported; it must not take the process down.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _onError(error);
        }
        finally
        {
            // After a failure nothing reads the queue any more: stop it from accumulating audio.
            _chunks.Writer.TryComplete();
            _processor.Dispose();
        }
    }
}
