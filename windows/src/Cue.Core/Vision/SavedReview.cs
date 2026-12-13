namespace Cue.Core.Vision;

// Windows: persist derived data only. No source path, face geometry, pixels or voice samples.
public sealed record SavedReview(Guid Id, DateTimeOffset Saved, string Name, int Duration,
    int TrackedMs, SavedReview.Moment[] Moments, SavedReview.Level[] Levels)
{
    public sealed record Moment(int Ms, int End, bool Speech, string Text, double Value);
    public sealed record Level(int Ms, double Volume, int Pitch);
    public string Label => $"{Saved.LocalDateTime:g}   ·   {Name}   ·   {TimeSpan.FromMilliseconds(Duration):hh\\:mm\\:ss}";

    public static SavedReview Capture(Review review, string name)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        int tracked = 0;
        var frames = review.Frames;
        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i].Kind != "face") continue;
            int next = i + 1 == frames.Count ? review.Duration : frames[i + 1].Ms;
            tracked += Math.Min(500, next - frames[i].Ms);
        }
        return new(Guid.NewGuid(), DateTimeOffset.UtcNow, name, review.Duration, tracked,
            [.. review.Entries.Select(x => new Moment(x.Ms, x.End, x.Kind == "speech", x.Text, x.Value))],
            [.. review.Audio.Select(x => new Level(x.Ms, x.Value, x.Pitch))]);
    }

    public Review Restore()
    {
        if (Id == Guid.Empty || Name is null or { Length: > 120 } || Duration is <= 0 or > Review.Limit ||
            TrackedMs < 0 || TrackedMs > Duration || Moments is null || Levels is null)
            throw new InvalidDataException();
        var result = new Review();
        result.Add(new(Duration, "duration"));
        foreach (var x in Moments)
        {
            if (x is null || x.Ms > Duration || x.End > Duration) throw new InvalidDataException();
            result.Add(new(x.Ms, x.Speech ? "speech" : "event", x.Text, x.Value, x.End));
        }
        foreach (var x in Levels)
        {
            if (x is null || x.Ms > Duration || x.Volume is < 0 or > 1) throw new InvalidDataException();
            result.Add(new(x.Ms, "audio", Value: x.Volume, Pitch: x.Pitch));
        }
        return result;
    }

    public double? Rate(string label)
    {
        int exposure = label == "Quiet interval" ? Levels.Length == 0 ? 0 : Duration : TrackedMs;
        return exposure == 0 ? null : 60000d * Moments.Count(x => !x.Speech && x.Text == label) / exposure;
    }

    public double? WordsPerMinute => Moments.Any(x => x.Speech)
        ? Moments.Where(x => x.Speech).Sum(x => Review.CountWords(x.Text)) * 60000d / Duration
        : null;
}
