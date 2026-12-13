// Windows: recorded and live sessions share a media-relative clock.
using System.Globalization;

namespace Cue.Core.Vision;

public sealed record Observation(int Ms, string Kind, string Text = "", double Value = 0, int End = 0,
    int Pitch = 0, double X = 0, double Y = 0)
{
    public string Label => Kind == "event" && Value > 0 ? $"{Text} · {Value:0.0}s" : Text;
    public string Time => TimeSpan.FromMilliseconds(Ms).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
}

public sealed class Review
{
    public const int Limit = 7_200_000;
    private readonly List<Observation> _frames = [];
    private readonly List<Observation> _audio = [];
    private readonly List<Observation> _entries = [];

    public IReadOnlyList<Observation> Frames => _frames;
    public IReadOnlyList<Observation> Audio => _audio;
    public IReadOnlyList<Observation> Entries => _entries;
    public int Duration { get; private set; }
    public int Progress { get; private set; }
    public string Notice { get; private set; } = "";

    public void Add(Observation item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Ms is < 0 or > Limit || item.End is < 0 or > Limit || item.Text is null or { Length: > 4096 }
            || !double.IsFinite(item.Value) || !double.IsFinite(item.X) || !double.IsFinite(item.Y))
        {
            throw new InvalidDataException();
        }
        Duration = Math.Max(Duration, Math.Max(item.End, item.Ms));
        switch (item.Kind)
        {
            case "duration": return;
            case "notice": Notice = item.Text; return;
            case "face" or "gap": Insert(_frames, item); break;
            case "audio": Insert(_audio, item); break;
            case "event" or "speech": Insert(_entries, item); break;
            default: throw new InvalidDataException();
        }
        Progress = Math.Max(Progress, Math.Max(item.Ms, item.End));
    }

    private static void Insert(List<Observation> items, Observation item) =>
        items.Insert(Through(items, item.Ms), item);

    // Number of samples at or before the playhead, including ties.
    private static int Through(List<Observation> items, int ms)
    {
        int lo = 0, hi = items.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (items[mid].Ms <= ms) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    public Observation? FrameAt(int ms) => Latest(_frames, ms, 550);
    public Observation? AudioAt(int ms) => Latest(_audio, ms, 300);
    public Observation? Recent(int ms, string kind, int age = 4000)
    {
        for (int i = Through(_entries, ms) - 1; i >= 0 && ms - _entries[i].Ms <= age; i--)
            if (_entries[i].Kind == kind) return _entries[i];
        return null;
    }

    public int WordsPerMinute(int ms)
    {
        if (ms < 10000) return 0;
        int words = 0;
        for (int i = Through(_entries, ms) - 1; i >= 0 && ms - _entries[i].Ms < 30000; i--)
        {
            var entry = _entries[i];
            if (entry.Kind != "speech" || entry.End > ms) continue;
            words += CountWords(entry.Text);
        }
        return (int)Math.Round(words * 60000d / Math.Min(ms, 30000));
    }

    internal static int CountWords(string text)
    {
        int start = text.IndexOf(": ", StringComparison.Ordinal);
        if (start >= 0) text = text[(start + 2)..];
        return text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static Observation? Latest(List<Observation> items, int ms, int age)
    {
        int i = Through(items, ms) - 1;
        return i >= 0 && ms - items[i].Ms <= age ? items[i] : null;
    }
}
