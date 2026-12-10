// Windows: replaces AnalysisContext.contextualStrings in AppleSpeechEngine.swift.
// The model ships tokens.txt but no bpe.vocab, so sherpa-onnx cannot encode plain-text hotwords; terms are
// pre-tokenized with a greedy longest match (ported from windows/spikes/SttSpike/Hotwords.cs).

using System.Globalization;
using System.Text;
using Cue.Core.Models;

namespace Cue.Speech;

/// <summary>Lines such as <c>▁PRI YA ▁RA MAN :2.0</c>, plus how many terms could not be tokenized.</summary>
internal sealed record EncodedHotwords(IReadOnlyList<string> Lines, int SkippedCount);

internal sealed class HotwordEncoder
{
    public const int MaxTerms = 200;
    public const float MinScore = 1.5f;
    public const float MaxScore = 2.0f;

    private const char WordStart = '▁';

    private readonly HashSet<string> _pieces;
    private readonly bool _upper;

    public HotwordEncoder(IEnumerable<string> tokensFileLines)
    {
        _pieces = tokensFileLines
            .Select(line => line.Split(' ')[0])
            .Where(piece => piece.Length > 0 && piece[0] != '<')
            .ToHashSet(StringComparer.Ordinal);
        _upper = _pieces.Contains("▁THE");
    }

    public static float ClampScore(float score) =>
        float.IsNaN(score) ? MaxScore : Math.Clamp(score, MinScore, MaxScore);

    public EncodedHotwords Encode(IEnumerable<string> terms, float score)
    {
        var suffix = " :" + ClampScore(score).ToString("0.0#", CultureInfo.InvariantCulture);
        var lines = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var skipped = 0;

        foreach (var term in VocabularyHelper.Normalize(terms, MaxTerms))
        {
            var pieces = Tokenize(term);
            if (pieces is null)
            {
                skipped++;
                continue;
            }

            var line = string.Join(' ', pieces) + suffix;
            if (seen.Add(line))
            {
                lines.Add(line);
            }
        }

        return new EncodedHotwords(lines, skipped);
    }

    /// <summary>Null when any part of the term has no token pieces: a partial phrase would bias the wrong words.</summary>
    private List<string>? Tokenize(string term)
    {
        var words = Words(term);
        if (words is null || words.Count == 0)
        {
            return null;
        }

        var pieces = new List<string>();
        foreach (var raw in words)
        {
            var word = WordStart + (_upper ? raw.ToUpperInvariant() : raw);
            var i = 0;
            while (i < word.Length)
            {
                var length = word.Length - i;
                while (length > 0 && !_pieces.Contains(word.Substring(i, length)))
                {
                    length--;
                }

                if (length == 0)
                {
                    return null;
                }

                pieces.Add(word.Substring(i, length));
                i += length;
            }
        }

        return pieces;
    }

    /// <summary>
    /// Lowercase words without diacritics; punctuation separates words. Null when the term holds a letter or digit
    /// that cannot be reduced to ASCII.
    /// </summary>
    private static List<string>? Words(string term)
    {
        var text = new StringBuilder(term.Length);
        foreach (var c in term.Normalize(NormalizationForm.FormD).ToLowerInvariant())
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsAsciiLetterOrDigit(c))
            {
                text.Append(c);
            }
            else if (c is '\'' or '’')
            {
                text.Append('\'');
            }
            else if (char.IsLetterOrDigit(c))
            {
                return null;
            }
            else
            {
                text.Append(' ');
            }
        }

        return text.ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.Trim('\''))
            .Where(word => word.Length > 0)
            .ToList();
    }
}
