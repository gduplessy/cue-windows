using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Cue.Core.Audio;
using Cue.Core.Transcription;
using Cue.Speech;
using Cue.Speech.Models;

namespace Cue.Platform.Tests.Speech;

/// <summary>
/// Finds already-downloaded models: <c>%LOCALAPPDATA%\Cue\models</c>, else the spike 005 folder
/// <c>%LOCALAPPDATA%\CueSpike\models</c>. Tests never download; they are skipped when files are absent.
/// </summary>
internal static class TestModels
{
    private static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string Installed = ModelManager.DefaultModelsRoot();
    private static readonly string Spike = Path.Combine(LocalAppData, "CueSpike", "models");

    public static string? Zipformer { get; } = Find(ModelManifest.ZipformerId, "sherpa-onnx-streaming-zipformer-en-2023-06-21");

    public static string? Parakeet { get; } = Find(ModelManifest.ParakeetId, "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8");

    public static string? VadDirectory { get; } = Find(ModelManifest.SileroVadId, "");

    public static SpeechOptions Options(TranscriptionMode mode) => new()
    {
        Mode = mode,
        StreamingModelDirectory = Zipformer,
        ParakeetModelDirectory = Parakeet,
        SileroVadPath = VadDirectory is null ? null : Path.Combine(VadDirectory, ModelManifest.SileroVadFile),
    };

    private static string? Find(string modelId, string spikeFolder)
    {
        var files = ModelManifest.All.Single(m => m.Id == modelId).Files;
        return new[] { Path.Combine(Installed, modelId), Path.Combine(Spike, spikeFolder) }.FirstOrDefault(
            directory => files.All(f => new FileInfo(Path.Combine(directory, f.Name)) is { Exists: true } info && info.Length == f.Size));
    }
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class ModelFactAttribute : FactAttribute
{
    public ModelFactAttribute()
    {
        if (TestModels.Zipformer is null)
        {
            Skip = "Speech model zipformer-en-2023-06-21 is not downloaded on this machine.";
        }
    }
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class HighAccuracyModelFactAttribute : FactAttribute
{
    public HighAccuracyModelFactAttribute()
    {
        if (TestModels.Zipformer is null || TestModels.Parakeet is null || TestModels.VadDirectory is null)
        {
            Skip = "The high-accuracy download (Parakeet and Silero VAD) is not on this machine.";
        }
    }
}

internal static class TestAudio
{
    /// <summary>16 kHz mono 16-bit PCM, as generated with Windows TTS (System.Speech).</summary>
    public static float[] Load(string name)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Speech", "assets", name));
        for (var offset = 12; offset + 8 <= bytes.Length;)
        {
            var size = BitConverter.ToInt32(bytes, offset + 4);
            if (bytes.AsSpan(offset, 4).SequenceEqual("data"u8))
            {
                return [.. Enumerable.Range(0, size / 2).Select(i => BitConverter.ToInt16(bytes, offset + 8 + (2 * i)) / 32768f)];
            }

            offset += 8 + size + (size & 1);
        }

        throw new InvalidDataException($"No data chunk in {name}.");
    }

    public static float[] Silence(double seconds) => new float[(int)(16_000 * seconds)];

    /// <summary>Writes the audio as 10 ms capture frames.</summary>
    public static void Write(ChannelWriter<AudioFrame> writer, float[] samples, int rate = 16_000)
    {
        var frame = rate / 100;
        for (var i = 0; i < samples.Length; i += frame)
        {
            var block = samples.AsMemory(i, Math.Min(frame, samples.Length - i));
            Assert.True(writer.TryWrite(new AudioFrame(block, rate, DateTimeOffset.Now)));
        }
    }

    public static float[] Upsample(float[] samples16k, int rate)
    {
        var resampler = new StreamingSincResampler(rate);
        var output = new List<float>();
        resampler.Process(samples16k, 16_000, output);
        resampler.Flush(output);
        return [.. output];
    }
}

internal sealed class Transcript
{
    private readonly List<TranscriptionUpdate> _updates = [];

    public IReadOnlyList<TranscriptionUpdate> Updates
    {
        get
        {
            lock (_updates)
            {
                return [.. _updates];
            }
        }
    }

    public string Finals => string.Join(' ', Updates.Where(u => u.IsFinal).Select(u => u.Text));

    public void Add(TranscriptionUpdate update)
    {
        lock (_updates)
        {
            _updates.Add(update);
        }
    }

    public async Task WaitForAsync(Func<Transcript, bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition(this))
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "Timed out. Updates: " + string.Join(" | ", Updates.Select(u => u.Text)));
            await Task.Delay(50);
        }
    }
}

/// <summary>Copied from windows/spikes/SttSpike/Metrics.cs.</summary>
internal static partial class Metrics
{
    [GeneratedRegex(@"[^a-z0-9' ]+")]
    private static partial Regex NonWord();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    public static string[] Normalize(string text)
    {
        var t = text.ToLowerInvariant().Replace('’', '\'').Replace('-', ' ');
        t = NonWord().Replace(t, " ");
        return [.. Whitespace().Split(t.Trim()).Select(w => w.Trim('\'')).Where(w => w.Length > 0)];
    }

    public static double Wer(string reference, string hypothesis)
    {
        var r = Normalize(reference);
        var h = Normalize(hypothesis);
        var previous = new int[h.Length + 1];
        var current = new int[h.Length + 1];
        for (var j = 0; j <= h.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= r.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= h.Length; j++)
            {
                var substitution = previous[j - 1] + (r[i - 1] == h[j - 1] ? 0 : 1);
                current[j] = Math.Min(substitution, Math.Min(previous[j] + 1, current[j - 1] + 1));
            }

            (previous, current) = (current, previous);
        }

        return r.Length == 0 ? 0 : (double)previous[h.Length] / r.Length;
    }

    public static bool ContainsName(string hypothesis, string name) =>
        $" {string.Join(' ', Normalize(hypothesis))} ".Contains($" {string.Join(' ', Normalize(name))} ", StringComparison.Ordinal);
}
