// Windows: replaces the AEC forwarding tasks of macos/Sources/CueCore/Audio/DualAudioCaptureManager.swift.
// Swift feeds the canceller in arrival order. The canceller aligns by sample count, and WASAPI process loopback
// delivers silence in bursts of about 100 ms (and re-stamps the first packet after a zero fill slightly into the
// filled range), so arrival order would leave the reference up to 100 ms behind the microphone: non-causal for
// short echo paths. This stage re-orders both streams by AudioFrame.CapturedAt before the canceller sees them.
//
// Plan 028: the microphone and render devices run on separate clocks. Feeding reference "up to the microphone's
// capture time" hands the canceller more (or fewer) reference than microphone samples, so its sample-count
// alignment walks until it either starves the cursor or passes the 100 ms resync. Instead, the canceller gets
// exactly one reference duration per microphone duration, and the reference is read along its own timestamps at a
// slightly adjusted rate that follows the microphone's capture times.

namespace Cue.Core.Audio;

/// <summary>
/// Orders reference ("Remote") and microphone frames by capture time and runs the microphone through an
/// <see cref="AcousticEchoCanceller"/>, resampling the reference to the microphone's clock. A microphone frame is held until the reference covers it, for at most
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

    // Bounds the reference queue while no microphone frames arrive.
    private const double MaxReferenceSeconds = 5;

    // A frame is processed once the reference reaches this close to what will be read for it.
    private const double CoveredToleranceSeconds = 0.0001;

    // Clock-tracking loop (critically damped enough at 0.707): natural frequency in rad/s. Slow on purpose, because
    // microphone capture times are callback times with milliseconds of jitter.
    private const double LoopFrequency = 0.02;
    private const double LoopDamping = 0.707;

    // Largest rate correction for each loop term; consumer audio clocks differ by far less.
    private const double MaxRateCorrection = 0.001;

    // An error this large for this much microphone audio is a jump (dropped audio, re-open), not drift or jitter.
    private const double ResyncErrorSeconds = 0.03;
    private const double ResyncAfterSeconds = 0.5;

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
    private DateTimeOffset _epoch;
    private double _readSeconds; // next reference instant to read, in seconds after _epoch
    private double _sampleCarry;
    private double _rateOffset;
    private double _outlierSeconds;
    private float[] _scratch = [];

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

    /// <summary>
    /// Estimated rate correction of the reference against the microphone, in parts per million: positive when the
    /// microphone clock runs slow against capture time (diagnostics).
    /// </summary>
    public double ClockCorrectionPpm
    {
        get
        {
            lock (_lock)
            {
                return _rateOffset * 1e6;
            }
        }
    }

    /// <summary>Times the reference jumped to catch up with a discontinuity in capture time (diagnostics).</summary>
    public int Resyncs { get; private set; }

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
            _referenceEnd = EndOf(frame);
            _referenceRate = frame.SampleRate;
            while (_reference.First is { } oldest && (_referenceEnd.Value - oldest.Value.CapturedAt).TotalSeconds > MaxReferenceSeconds)
            {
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
            var covered = _referenceEnd is { } referenceEnd && (_referenceStarted
                ? SecondsAfterEpoch(referenceEnd) >= _readSeconds + (head.DurationSeconds * (1 + _rateOffset)) - CoveredToleranceSeconds
                : (end - referenceEnd).TotalSeconds <= ToleranceSeconds);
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
        FeedReferenceLocked(microphone);
        if (_canceller.ProcessMicrophone(microphone) is { } cleaned)
        {
            _onMicrophone(cleaned);
        }
    }

    // Hands the canceller as much reference as this microphone frame lasts by the microphone's own clock.
    private void FeedReferenceLocked(AudioFrame microphone)
    {
        var duration = microphone.DurationSeconds;
        if (!_referenceStarted)
        {
            if (_reference.First is not { } first
                || first.Value.CapturedAt >= EndOf(microphone)
                || _referenceEnd <= microphone.CapturedAt)
            {
                return;
            }

            // The first reference after a reset starts where the microphone starts: that anchors the alignment.
            _referenceStarted = true;
            _epoch = microphone.CapturedAt;
            _readSeconds = 0;
        }

        var samples = _sampleCarry + (duration * _referenceRate);
        var count = (int)(samples + 1e-6);
        _sampleCarry = samples - count;
        if (count <= 0)
        {
            return;
        }

        var rate = TrackClockLocked(SecondsAfterEpoch(microphone.CapturedAt), duration);
        if (_scratch.Length < count)
        {
            _scratch = new float[count];
        }

        var step = rate / _referenceRate;
        ReadReferenceLocked(_scratch.AsSpan(0, count), step);
        _readSeconds += count * step;
        _canceller.FeedReference(_scratch.AsSpan(0, count), _referenceRate);
        ReferenceSamplesFed += count;

        // Drop reference that is entirely behind the read position.
        while (_reference.First is { } node && SecondsAfterEpoch(EndOf(node.Value)) < _readSeconds - ToleranceSeconds)
        {
            _reference.RemoveFirst();
        }
    }

    // Returns reference seconds to read per second of microphone audio, from how far the read position would end up
    // from the microphone frame's capture end.
    private double TrackClockLocked(double microphoneStart, double duration)
    {
        var error = microphoneStart + duration - (_readSeconds + (duration * (1 + _rateOffset)));
        if (Math.Abs(error) <= ResyncErrorSeconds)
        {
            _outlierSeconds = 0;
        }
        else
        {
            // A single late callback must not move anything: coast until the error has persisted.
            _outlierSeconds += duration;
            if (_outlierSeconds >= ResyncAfterSeconds)
            {
                _readSeconds = microphoneStart;
                _outlierSeconds = 0;
                Resyncs++;
            }

            return 1 + _rateOffset;
        }

        _rateOffset = Math.Clamp(_rateOffset + (LoopFrequency * LoopFrequency * duration * error), -MaxRateCorrection, MaxRateCorrection);
        var proportional = Math.Clamp(2 * LoopDamping * LoopFrequency * error, -MaxRateCorrection, MaxRateCorrection);
        return 1 + _rateOffset + proportional;
    }

    // Samples the queued reference at _readSeconds, _readSeconds + step, ... with linear interpolation. Instants no
    // frame covers are silence; late frames for them are dropped afterwards.
    private void ReadReferenceLocked(Span<float> destination, double step)
    {
        var node = _reference.First;
        var nodeStart = node is null ? 0 : SecondsAfterEpoch(node.Value.CapturedAt);
        for (var i = 0; i < destination.Length; i++)
        {
            var time = _readSeconds + (i * step);
            while (node?.Next is { } next && SecondsAfterEpoch(next.Value.CapturedAt) is var nextStart && time >= nextStart)
            {
                node = next;
                nodeStart = nextStart;
            }

            destination[i] = node is null ? 0 : SampleAt(node, (time - nodeStart) * node.Value.SampleRate);
        }
    }

    private static float SampleAt(LinkedListNode<AudioFrame> node, double position)
    {
        var frame = node.Value;
        var samples = frame.Samples.Span;

        // Timestamp jitter within the tolerance holds the edge sample instead of punching a hole.
        var slack = ToleranceSeconds * frame.SampleRate;
        if (position < -slack || position > samples.Length + slack)
        {
            return 0;
        }

        position = Math.Max(0, position);
        var index = (int)position;
        if (index >= samples.Length)
        {
            return samples[^1];
        }

        var following = index + 1 < samples.Length ? samples[index + 1]
            : node.Next is { } next ? next.Value.Samples.Span[0]
            : samples[index];
        return samples[index] + ((float)(position - index) * (following - samples[index]));
    }

    private double SecondsAfterEpoch(DateTimeOffset instant) => (instant - _epoch).TotalSeconds;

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
        _referenceEnd = null;
        _referenceStarted = false;
        _sampleCarry = 0;
        _rateOffset = 0;
        _outlierSeconds = 0;
    }

    private static DateTimeOffset EndOf(AudioFrame frame) => frame.CapturedAt.AddSeconds(frame.DurationSeconds);

    private static AudioFrame Skip(AudioFrame frame, int samples) => new(
        frame.Samples[samples..],
        frame.SampleRate,
        frame.CapturedAt.AddSeconds((double)samples / frame.SampleRate));
}
