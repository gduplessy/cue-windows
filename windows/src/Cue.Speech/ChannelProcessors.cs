// Windows: ported from the spike (windows/spikes/SttSpike/Engines.cs: StreamingChannel, VadOfflineChannel).

using SherpaOnnx;

namespace Cue.Speech;

/// <summary>The current bias list; <see cref="Hotwords"/> is empty when there is nothing to bias.</summary>
internal sealed record HotwordSet(int Version, string Hotwords);

/// <summary>Streaming transducer: volatile partials, and one result per endpoint.</summary>
internal sealed class StreamingProcessor : IChannelProcessor
{
    // Replayed into a replacement stream: covers the frames the old stream had not decoded yet. Shorter than the
    // 0.8 s of trailing silence that triggers an endpoint, so committed words are not heard twice.
    private const int ReplaySamples = ChannelPipeline.SampleRate / 2;

    private readonly OnlineRecognizer _recognizer;
    private readonly Func<HotwordSet> _hotwords;
    private readonly bool _emitFinals;
    private readonly Action<string, bool> _emit;
    private readonly List<float> _recent = new(ReplaySamples + ChannelPipeline.ChunkSamples);
    private OnlineStream _stream;
    private int _version;
    private string _last = "";

    /// <param name="emitFinals">False in two-pass mode: endpoint text then stays volatile.</param>
    public StreamingProcessor(
        OnlineRecognizer recognizer,
        Func<HotwordSet> hotwords,
        bool emitFinals,
        Action<string, bool> emit)
    {
        _recognizer = recognizer;
        _hotwords = hotwords;
        _emitFinals = emitFinals;
        _emit = emit;
        var current = hotwords();
        _version = current.Version;
        _stream = CreateStream(current);
    }

    public void Accept(float[] chunk16k)
    {
        _stream.AcceptWaveform(ChannelPipeline.SampleRate, chunk16k);
        _recent.AddRange(chunk16k);
        if (_recent.Count > ReplaySamples)
        {
            _recent.RemoveRange(0, _recent.Count - ReplaySamples);
        }

        Drain(finishing: false);
    }

    public void Finish()
    {
        _stream.AcceptWaveform(ChannelPipeline.SampleRate, new float[ChannelPipeline.SampleRate * 6 / 10]);
        _stream.InputFinished();
        Drain(finishing: true);
    }

    /// <summary>An utterance boundary: forget the decoded text and pick up a new vocabulary.</summary>
    public void ResetUtterance()
    {
        _recognizer.Reset(_stream);
        _last = "";

        var current = _hotwords();
        if (current.Version == _version)
        {
            return;
        }

        var next = CreateStream(current);
        next.AcceptWaveform(ChannelPipeline.SampleRate, [.. _recent]);
        _stream.Dispose();
        _stream = next;
        _version = current.Version;
    }

    public void Dispose() => _stream.Dispose();

    private OnlineStream CreateStream(HotwordSet set) =>
        (set.Hotwords.Length > 0 ? SherpaNative.CreateStreamWithHotwords(_recognizer, set.Hotwords) : null)
        ?? _recognizer.CreateStream();

    private void Drain(bool finishing)
    {
        while (_recognizer.IsReady(_stream))
        {
            _recognizer.Decode(_stream);
        }

        var text = _recognizer.GetResult(_stream).Text.Trim();
        if (finishing)
        {
            if (text.Length > 0)
            {
                _emit(text, _emitFinals);
            }
        }
        else if (_recognizer.IsEndpoint(_stream))
        {
            if (text.Length > 0)
            {
                _emit(text, _emitFinals);
            }

            ResetUtterance();
        }
        else if (text.Length > 0 && !string.Equals(text, _last, StringComparison.Ordinal))
        {
            _emit(text, false);
            _last = text;
        }
    }
}

/// <summary>Two-pass: streaming partials, and each Silero VAD segment re-decoded offline for the final.</summary>
internal sealed class TwoPassProcessor : IChannelProcessor
{
    private const int SegmentPadding = ChannelPipeline.SampleRate / 10;

    private readonly StreamingProcessor _partials;
    private readonly OfflineRecognizer _offline;
    private readonly VoiceActivityDetector _vad;
    private readonly Action<string, bool> _emit;

    /// <summary>Takes ownership of <paramref name="partials"/> and <paramref name="vad"/>.</summary>
    public TwoPassProcessor(
        StreamingProcessor partials,
        OfflineRecognizer offline,
        VoiceActivityDetector vad,
        Action<string, bool> emit)
    {
        _partials = partials;
        _offline = offline;
        _vad = vad;
        _emit = emit;
    }

    public void Accept(float[] chunk16k)
    {
        _partials.Accept(chunk16k);
        _vad.AcceptWaveform(chunk16k);
        if (DecodeSegments())
        {
            // Windows: the VAD closes a segment before the streaming endpoint fires. Without this the committed
            // words would reappear as volatile text after their own final.
            _partials.ResetUtterance();
        }
    }

    public void Finish()
    {
        _partials.Finish();
        _vad.Flush();
        DecodeSegments();
    }

    public void Dispose()
    {
        _vad.Dispose();
        _partials.Dispose();
    }

    private bool DecodeSegments()
    {
        var decoded = false;
        while (!_vad.IsEmpty())
        {
            var samples = _vad.Front().Samples;
            _vad.Pop();
            var padded = new float[samples.Length + (2 * SegmentPadding)];
            samples.CopyTo(padded, SegmentPadding);

            using var stream = _offline.CreateStream();
            stream.AcceptWaveform(ChannelPipeline.SampleRate, padded);
            _offline.Decode(stream);
            var text = stream.Result.Text.Trim();
            if (text.Length > 0)
            {
                _emit(text, true);
                decoded = true;
            }
        }

        return decoded;
    }
}
