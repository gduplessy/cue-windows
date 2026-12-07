// Windows: replaces the AEC forwarding tasks of Sources/CueCore/Audio/DualAudioCaptureManager.swift.
// Swift feeds the canceller in arrival order. The canceller aligns by sample count, and WASAPI process loopback
// delivers silence in bursts of about 100 ms (and re-stamps the first packet after a zero fill slightly into the
// filled range), so arrival order would leave the reference up to 100 ms behind the microphone: non-causal for
// short echo paths. This stage re-orders both streams by AudioFrame.CapturedAt before the canceller sees them.

namespace Cue.Core.Audio;

/// <summary>
/// Orders reference ("Remote") and microphone frames by capture time and runs the microphone through an
/// <see cref="AcousticEchoCanceller"/>. A microphone frame is held until the reference covers it, for at most
/// <c>maxHoldSeconds</c> of further microphone audio; missing reference is then treated as silence.
/// While <c>isEnabled</c> is false (headphones) microphone frames pass through untouched.
/// Thread-safe; <c>onMicrophone</c> is called under the stage lock (so output order is preserved) and must not
/// block or call back into the stage.
/// </summary>
public sealed class EchoCancellationStage
{
    public const double DefaultMaxHoldSeconds = 0.25;

    // Timestamp jitter below this is neither a gap nor an overlap.
    private const double ToleranceSeconds = 0.005;

    // Bounds the reference queue while no microphone frames arrive, and a single silence pad.
    private const double MaxReferenceSeconds = 5;

    private readonly AcousticEchoCanceller _canceller;
    private readonly Func<bool> _isEnabled;
    private readonly Action<AudioFrame> _onMicrophone;
    private readonly double _maxHoldSeconds;
    private readonly Lock _lock = new();
    private readonly Queue<AudioFrame> _microphone = new();
    private readonly LinkedList<AudioFrame> _reference = new();
    private DateTimeOffset _newestMicrophoneEnd;
    private DateTimeOffset? _referenceEnd;
    private int _referenceRate;
    private bool _referenceStarted;
    private double _queuedReferenceSeconds;

    public EchoCancellationStage(
        AcousticEchoCanceller canceller,
        Func<bool> isEnabled,
        Action<AudioFrame> onMicrophone,
        double maxHoldSeconds = DefaultMaxHoldSeconds)
    {
        ArgumentNullException.ThrowIfNull(canceller);
        ArgumentNullException.ThrowIfNull(isEnabled);
        ArgumentNullException.ThrowIfNull(onMicrophone);
        _canceller = canceller;
        _isEnabled = isEnabled;
        _onMicrophone = onMicrophone;
        _maxHoldSeconds = maxHoldSeconds;
    }

    /// <summary>Reference samples handed to the canceller since construction (diagnostics/tests).</summary>
    internal long ReferenceSamplesFed { get; private set; }

    public void PushReference(AudioFrame frame)
    {
        if (frame.Samples.IsEmpty || frame.SampleRate <= 0)
        {
            return;
        }

        lock (_lock)
        {
            if (!_isEnabled())
            {
                return;
            }

            // Drop the part that overlaps reference already accepted, so the sample index keeps tracking time.
            if (_referenceEnd is { } end && (end - frame.CapturedAt).TotalSeconds > ToleranceSeconds)
            {
                var skip = (int)Math.Round((end - frame.CapturedAt).TotalSeconds * frame.SampleRate);
                if (skip >= frame.Samples.Length)
                {
                    return;
                }

                frame = Skip(frame, skip);
            }

            _reference.AddLast(frame);
            _queuedReferenceSeconds += frame.DurationSeconds;
            _referenceEnd = EndOf(frame);
            _referenceRate = frame.SampleRate;
            while (_queuedReferenceSeconds > MaxReferenceSeconds && _reference.First is { } oldest)
            {
                _queuedReferenceSeconds -= oldest.Value.DurationSeconds;
                _reference.RemoveFirst();
            }

            DrainLocked();
        }
    }

    public void PushMicrophone(AudioFrame frame)
    {
        if (frame.Samples.IsEmpty || frame.SampleRate <= 0)
        {
            return;
        }

        lock (_lock)
        {
            if (!_isEnabled())
            {
                ReleaseRawLocked();
                ClearReferenceLocked();
                _onMicrophone(frame);
                return;
            }

            _microphone.Enqueue(frame);
            _newestMicrophoneEnd = EndOf(frame);
            DrainLocked();
        }
    }

    /// <summary>Output route changed: held frames pass through raw and the canceller starts over.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            ReleaseRawLocked();
            ClearReferenceLocked();
            _canceller.Reset();
        }
    }

    /// <summary>End of capture: processes any held microphone frames with the reference available.</summary>
    public void Flush()
    {
        lock (_lock)
        {
            while (_microphone.TryDequeue(out var frame))
            {
                ProcessLocked(frame);
            }
        }
    }

    private void DrainLocked()
    {
        while (_microphone.TryPeek(out var head))
        {
            var end = EndOf(head);
            var covered = _referenceEnd is { } referenceEnd && (end - referenceEnd).TotalSeconds <= ToleranceSeconds;
            var overdue = (_newestMicrophoneEnd - end).TotalSeconds >= _maxHoldSeconds;
            if (!covered && !overdue)
            {
                return;
            }

            _microphone.Dequeue();
            ProcessLocked(head);
        }
    }

    private void ProcessLocked(AudioFrame microphone)
    {
        var end = EndOf(microphone);
        FeedReferenceLocked(microphone.CapturedAt, end);

        // Reference that stopped arriving is silence; late samples for this span are then trimmed as overlap.
        if (_referenceStarted && _referenceEnd is { } referenceEnd)
        {
            var missing = (end - referenceEnd).TotalSeconds;
            if (missing > ToleranceSeconds)
            {
                var count = (int)Math.Round(Math.Min(missing, MaxReferenceSeconds) * _referenceRate);
                _canceller.FeedReference(new float[count], _referenceRate);
                ReferenceSamplesFed += count;
                _referenceEnd = end;
            }
        }

        if (_canceller.ProcessMicrophone(microphone) is { } cleaned)
        {
            _onMicrophone(cleaned);
        }
    }

    // Hands the canceller the queued reference captured before `to`.
    private void FeedReferenceLocked(DateTimeOffset from, DateTimeOffset to)
    {
        while (_reference.First is { } node)
        {
            var frame = node.Value;

            // The first reference after a reset starts where the microphone starts: that anchors the alignment.
            if (!_referenceStarted && frame.CapturedAt < from)
            {
                var skip = (int)Math.Round((from - frame.CapturedAt).TotalSeconds * frame.SampleRate);
                _queuedReferenceSeconds -= (double)Math.Min(skip, frame.Samples.Length) / frame.SampleRate;
                if (skip >= frame.Samples.Length)
                {
                    _reference.RemoveFirst();
                    continue;
                }

                frame = Skip(frame, skip);
                node.Value = frame;
            }

            var take = (int)Math.Min(frame.Samples.Length, Math.Round((to - frame.CapturedAt).TotalSeconds * frame.SampleRate));
            if (take <= 0)
            {
                return;
            }

            _canceller.FeedReference(frame.Samples.Span[..take], frame.SampleRate);
            _referenceStarted = true;
            ReferenceSamplesFed += take;
            _queuedReferenceSeconds -= (double)take / frame.SampleRate;
            if (take < frame.Samples.Length)
            {
                node.Value = Skip(frame, take);
                return;
            }

            _reference.RemoveFirst();
        }
    }

    private void ReleaseRawLocked()
    {
        while (_microphone.TryDequeue(out var frame))
        {
            _onMicrophone(frame);
        }
    }

    private void ClearReferenceLocked()
    {
        _reference.Clear();
        _queuedReferenceSeconds = 0;
        _referenceEnd = null;
        _referenceStarted = false;
    }

    private static DateTimeOffset EndOf(AudioFrame frame) => frame.CapturedAt.AddSeconds(frame.DurationSeconds);

    private static AudioFrame Skip(AudioFrame frame, int samples) => new(
        frame.Samples[samples..],
        frame.SampleRate,
        frame.CapturedAt.AddSeconds((double)samples / frame.SampleRate));
}
