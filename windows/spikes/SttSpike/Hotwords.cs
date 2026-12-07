namespace SttSpike;

/// <summary>
/// The sherpa-onnx streaming English models ship tokens.txt but no bpe.vocab, so the recognizer cannot BPE-encode
/// plain-text hotwords. sherpa-onnx accepts pre-tokenized hotwords (a line starting with a word-start piece "▁..."
/// whose pieces all exist in tokens.txt). We tokenize with greedy longest-match over tokens.txt - an approximation of
/// the real BPE segmentation that is good enough for biasing. Production (plan 020) should do the same or ship bpe.vocab.
/// </summary>
public static class Hotwords
{
    public static void Make(string tokensPath, IEnumerable<string> namesFiles, float score, string outPath)
    {
        var vocab = File.ReadAllLines(tokensPath).Select(l => l.Split(' ')[0]).ToHashSet();
        bool upper = vocab.Contains("▁THE");
        var lines = new List<string>();
        var phrases = namesFiles.SelectMany(File.ReadAllLines).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).Distinct();
        foreach (var phrase in phrases)
        {
            var pieces = new List<string>();
            foreach (var w in Metrics.Normalize(phrase))
            {
                var word = "▁" + (upper ? w.ToUpperInvariant() : w);
                int i = 0;
                while (i < word.Length)
                {
                    int len = word.Length - i;
                    while (len > 0 && !vocab.Contains(word.Substring(i, len))) len--;
                    if (len == 0) throw new Exception($"cannot tokenize '{word}' at {i}");
                    pieces.Add(word.Substring(i, len));
                    i += len;
                }
            }
            lines.Add(string.Join(' ', pieces) + $" :{score:0.0#}");
        }
        File.WriteAllLines(outPath, lines);
        Console.WriteLine($"{outPath}: {lines.Count} hotwords");
        foreach (var l in lines) Console.WriteLine("  " + l);
    }
}
