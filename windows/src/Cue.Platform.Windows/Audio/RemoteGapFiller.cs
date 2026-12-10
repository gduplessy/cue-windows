namespace Cue.Platform.Windows.Audio;

/// <summary>
/// Keeps the remote (process-loopback) channel continuous in time. Process loopback delivers no packets
/// (not silent packets, and no DATA_DISCONTINUITY flag) while nothing renders, so the gaps are detected from
/// each packet's QPC position (100 ns units, from <c>IAudioCaptureClient::GetBuffer</c>) and filled with zeros.
/// Pure: no COM, no clock reads; the caller passes every position.
/// </summary>
/// <remarks>
/// After a wait-timeout fill the next real packet can be stamped slightly before the filled position
/// (engine latency); such overlaps are not filled and the expected position re-anchors to the packet, so
/// <see cref="Cue.Core.Audio.AudioFrame.CapturedAt"/> stays on the device clock.
/// </remarks>
internal sealed class RemoteGapFiller
{
    public const long TicksPerSecond = 10_000_000; // 100 ns units

    private readonly int _sampleRate;
    private readonly long _toleranceTicks;
    private readonly long _maxFillFrames;
    private long _expectedPosition;
    private bool _reactivationPending;

    /// <param name="startPosition">QPC position (100 ns) of the session start; the first gap is measured from here.</param>
    /// <param name="sampleRate">Frames per second of the remote stream (48 kHz).</param>
    /// <param name="toleranceFrames">Gaps up to this many frames (one 10 ms packet) are jitter, not gaps.</param>
    /// <param name="maxFillSeconds">Cap for a single fill.</param>
    public RemoteGapFiller(long startPosition, int sampleRate = 48_000, int toleranceFrames = 480, double maxFillSeconds = 5)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        _sampleRate = sampleRate;
        _toleranceTicks = FramesToTicks(toleranceFrames);
        _maxFillFrames = (long)(maxFillSeconds * sampleRate);
        _expectedPosition = startPosition;
    }

    /// <summary>QPC position (100 ns) just after the last emitted sample.</summary>
    public long ExpectedPosition => _expectedPosition;

    /// <summary>Total zero frames inserted so far.</summary>
    public long TotalFilledFrames { get; private set; }

    /// <summary>
    /// Call before emitting a packet. Returns the number of zero frames to emit first; the zeros start at
    /// <see cref="ExpectedPosition"/> as read before this call.
    /// </summary>
    /// <param name="timestampReliable">False when the packet carries AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR: treat as contiguous.</param>
    public int OnPacket(long qpcPosition, int frames, bool timestampReliable = true)
    {
        if (!timestampReliable)
        {
            _expectedPosition += FramesToTicks(frames);
            return 0;
        }

        var fill = 0;
        var gap = qpcPosition - _expectedPosition;
        var tolerance = _reactivationPending ? 0 : _toleranceTicks;
        _reactivationPending = false;
        if (gap > tolerance)
        {
            fill = Cap(TicksToFrames(gap));
        }

        TotalFilledFrames += fill;
        _expectedPosition = qpcPosition + FramesToTicks(frames);
        return fill;
    }

    /// <summary>
    /// Call when the capture wait timed out (no packets). Returns zero frames to emit so the reader keeps flowing
    /// in wall-clock time; advances <see cref="ExpectedPosition"/> by them.
    /// </summary>
    public int OnWaitTimeout(long nowPosition)
    {
        var gap = nowPosition - _expectedPosition;
        if (gap <= _toleranceTicks)
        {
            return 0;
        }

        var fill = Cap(TicksToFrames(gap));
        TotalFilledFrames += fill;
        _expectedPosition += FramesToTicks(fill);
        return fill;
    }

    /// <summary>
    /// Call after a re-activation: the next packet fills the re-activation gap once, from the last emitted
    /// position (capped), and positions re-anchor to the new client's packets.
    /// </summary>
    public void ResetAfterReactivation()
    {
        // QPC is system-wide, so the expected position stays valid across clients.
        _reactivationPending = true;
    }

    private int Cap(long frames) => (int)Math.Min(frames, _maxFillFrames);

    private long TicksToFrames(long ticks) => (long)Math.Round((double)ticks * _sampleRate / TicksPerSecond);

    private long FramesToTicks(long frames) => (long)Math.Round((double)frames * TicksPerSecond / _sampleRate);
}
