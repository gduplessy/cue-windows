namespace Cue.Platform.Windows.Audio;

/// <summary>
/// Remote-silence warning state machine (Swift: ProcessAudioTap's silent-tap warning).
/// All-zero remote audio (zero-filled gaps included) for at least <see cref="WarningAfterSeconds"/> raises
/// the warning (<c>true</c>); any audible frame clears it (<c>false</c>). Each transition is reported once.
/// </summary>
/// <remarks>
/// Windows: Swift warns only after ~250 callbacks with no non-zero frame ever seen. Plan 015 uses a rolling
/// 5 s of zeros so the warning also recovers and re-arms. Because loopback delivers no packets while nothing
/// renders (gaps are zero-filled), it fires whenever no other app plays audio, as the macOS tap does.
/// </remarks>
internal sealed class RemoteSilenceMonitor
{
    public const double WarningAfterSeconds = 5;

    /// <summary>Swift threshold: RMS above this is audible.</summary>
    public const float SilenceRms = 0.0001f;

    private long _silentTicks; // 100 ns units, integer so 50 x 100 ms is exactly 5 s
    private bool _warningActive;

    public bool WarningActive => _warningActive;

    /// <summary>Feeds one frame; returns the new warning state on a transition, otherwise null.</summary>
    public bool? Add(ReadOnlySpan<float> samples, int sampleRate)
    {
        if (samples.IsEmpty || sampleRate <= 0)
        {
            return null;
        }

        double sumSquares = 0;
        foreach (var s in samples)
        {
            sumSquares += (double)s * s;
        }

        var rms = Math.Sqrt(sumSquares / samples.Length);
        if (rms > SilenceRms)
        {
            _silentTicks = 0;
            if (_warningActive)
            {
                _warningActive = false;
                return false;
            }

            return null;
        }

        _silentTicks += samples.Length * RemoteGapFiller.TicksPerSecond / sampleRate;
        if (!_warningActive && _silentTicks >= (long)(WarningAfterSeconds * RemoteGapFiller.TicksPerSecond))
        {
            _warningActive = true;
            return true;
        }

        return null;
    }
}
