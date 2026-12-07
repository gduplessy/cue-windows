using System.Diagnostics;

namespace Cue.Platform.Windows.Audio;

/// <summary>
/// Session time anchor: a wall-clock instant and a QPC reading captured together at start, used to convert
/// QPC positions (100 ns units, as WASAPI reports them) to <see cref="DateTimeOffset"/>.
/// </summary>
internal sealed class AudioClock
{
    private readonly DateTimeOffset _anchorWall;
    private readonly long _anchorQpc100ns;

    public AudioClock()
        : this(DateTimeOffset.UtcNow, Now100ns())
    {
    }

    public AudioClock(DateTimeOffset anchorWall, long anchorQpc100ns)
    {
        _anchorWall = anchorWall;
        _anchorQpc100ns = anchorQpc100ns;
    }

    public long AnchorPosition => _anchorQpc100ns;

    /// <summary>Current QPC in 100 ns units (the unit of <c>GetBuffer</c>'s <c>pu64QPCPosition</c>).</summary>
    public static long Now100ns()
    {
        var ts = Stopwatch.GetTimestamp();
        return Stopwatch.Frequency == RemoteGapFiller.TicksPerSecond
            ? ts
            : (long)((double)ts * RemoteGapFiller.TicksPerSecond / Stopwatch.Frequency);
    }

    public DateTimeOffset ToDateTimeOffset(long qpc100ns) => _anchorWall.AddTicks(qpc100ns - _anchorQpc100ns);
}
