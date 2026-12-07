// Windows: no upstream counterpart (SpeechTranscriber has nothing to configure).

namespace Cue.Speech;

public enum TranscriptionMode
{
    /// <summary>Streaming Zipformer: partials, and finals on endpoint.</summary>
    Default,

    /// <summary>Two-pass: Zipformer partials, Parakeet finals on Silero VAD segments. Optional download.</summary>
    HighAccuracy,
}

public sealed record SpeechOptions
{
    /// <summary>
    /// The shipped default. The single value to change if real-call validation (plan 020 step 6) calls for two-pass.
    /// </summary>
    public const TranscriptionMode DefaultMode = TranscriptionMode.Default;

    public TranscriptionMode Mode { get; init; } = DefaultMode;

    /// <summary>Models root for the engine's own <c>ModelManager</c>; null means <c>%LOCALAPPDATA%\Cue\models</c>.</summary>
    public string? ModelsRoot { get; init; }

    /// <summary>A manually provisioned streaming model folder (for example the low-end zip20m fallback).</summary>
    public string? StreamingModelDirectory { get; init; }

    public string? ParakeetModelDirectory { get; init; }

    public string? SileroVadPath { get; init; }

    /// <summary>Clamped to 1.5-2.0.</summary>
    public float HotwordsScore { get; init; } = 2.0f;

    /// <summary>
    /// Vocabulary biasing. On: the streaming model is loaded with <c>modified_beam_search</c>, because the decoding
    /// method is fixed at load and the first vocabulary may arrive later. Off: <c>greedy_search</c>, no biasing.
    /// </summary>
    public bool EnableHotwords { get; init; } = true;
}
