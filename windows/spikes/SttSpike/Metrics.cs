using System.Text;
using System.Text.RegularExpressions;

namespace SttSpike;

public static partial class Metrics
{
    [GeneratedRegex(@"[^a-z0-9' ]+")] private static partial Regex NonWord();
    [GeneratedRegex(@"\s+")] private static partial Regex Ws();

    /// <summary>Lowercase, strip punctuation (hyphens become spaces), collapse whitespace, drop edge apostrophes.</summary>
    public static string[] Normalize(string text)
    {
        var t = text.ToLowerInvariant().Replace('’', '\'').Replace('-', ' ');
        t = NonWord().Replace(t, " ");
        return Ws().Split(t.Trim())
            .Select(w => w.Trim('\''))
            .Where(w => w.Length > 0)
            .ToArray();
    }

    public static (int Errors, int RefWords) WordErrors(string[] r, string[] h)
    {
        var prev = new int[h.Length + 1];
        var cur = new int[h.Length + 1];
        for (int j = 0; j <= h.Length; j++) prev[j] = j;
        for (int i = 1; i <= r.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= h.Length; j++)
            {
                int sub = prev[j - 1] + (r[i - 1] == h[j - 1] ? 0 : 1);
                cur[j] = Math.Min(sub, Math.Min(prev[j] + 1, cur[j - 1] + 1));
            }
            (prev, cur) = (cur, prev);
        }
        return (prev[h.Length], r.Length);
    }

    public static double Wer(string reference, string hypothesis)
    {
        var (e, n) = WordErrors(Normalize(reference), Normalize(hypothesis));
        return n == 0 ? 0 : (double)e / n;
    }

    /// <summary>
    /// Name recall: for each name phrase, min(occurrences in hyp, occurrences in ref) / occurrences in ref,
    /// summed over all names that occur in the reference.
    /// </summary>
    public static (int Hit, int Total, List<string> Missed) NameRecall(string reference, string hypothesis, IEnumerable<string> names)
    {
        var r = Normalize(reference); var h = Normalize(hypothesis);
        int hit = 0, total = 0; var missed = new List<string>();
        foreach (var name in names)
        {
            var p = Normalize(name);
            if (p.Length == 0) continue;
            int rc = Count(r, p);
            if (rc == 0) continue;
            int hc = Count(h, p);
            total += rc; hit += Math.Min(rc, hc);
            if (hc < rc) missed.Add($"{name} ({hc}/{rc})");
        }
        return (hit, total, missed);
    }

    private static int Count(string[] words, string[] phrase)
    {
        int c = 0;
        for (int i = 0; i + phrase.Length <= words.Length; i++)
        {
            bool ok = true;
            for (int k = 0; k < phrase.Length && ok; k++) ok = words[i + k] == phrase[k];
            if (ok) c++;
        }
        return c;
    }

    public static double Percentile(List<double> xs, double p)
    {
        if (xs.Count == 0) return double.NaN;
        var s = xs.OrderBy(x => x).ToList();
        double idx = p * (s.Count - 1);
        int lo = (int)Math.Floor(idx), hi = (int)Math.Ceiling(idx);
        return s[lo] + (s[hi] - s[lo]) * (idx - lo);
    }

    /// <summary>Sanity check required by the plan's test section.</summary>
    public static void SelfTest()
    {
        double w = Wer("a b c", "a x c");
        Console.WriteLine($"selftest WER('a b c','a x c') = {w * 100:F1}%  (expected 33.3%)");
        if (Math.Abs(w - 1.0 / 3) > 1e-9) throw new Exception("WER self-test failed");
        var nr = NameRecall("Hi Priya Raman, this is Okonkwo", "hi priya raman this is okonkwo", ["Priya Raman", "Okonkwo", "Zendesk"]);
        if (nr.Hit != 2 || nr.Total != 2) throw new Exception("name recall self-test failed");
        Console.WriteLine("selftest name recall = 2/2 OK");
    }
}
