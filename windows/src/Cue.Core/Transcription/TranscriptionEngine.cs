// Ported from macos/Sources/CueCore/Transcription/TranscriptionEngine.swift @ upstream 3c93cab

using System.Threading.Channels;
using Cue.Core.Audio;
using Cue.Core.Models;

namespace Cue.Core.Transcription;

public sealed record TranscriptionUpdate(AudioChannel Channel, string Text, bool IsFinal, DateTimeOffset Timestamp)
{
    /// <summary>Swift defaults <c>timestamp</c> to <c>Date()</c>.</summary>
    public TranscriptionUpdate(AudioChannel channel, string text, bool isFinal)
        : this(channel, text, isFinal, DateTimeOffset.Now)
    {
    }
}

/// <summary>
/// Pluggable local speech-to-text engine.
/// Windows: audio arrives as <see cref="AudioFrame"/>s from a <see cref="ChannelReader{T}"/>
/// instead of <c>AsyncStream&lt;AVAudioPCMBuffer&gt;</c>; engines resample at their own boundary.
/// </summary>
public interface ITranscriptionEngine
{
    string Name { get; }

    Task StartChannelAsync(
        AudioChannel channel,
        ChannelReader<AudioFrame> audioStream,
        Action<TranscriptionUpdate> onUpdate,
        CancellationToken ct = default);

    /// <summary>Swift's protocol extension supplies an empty default.</summary>
    Task UpdateVocabularyAsync(IReadOnlyList<string> terms) => Task.CompletedTask;

    Task StopAllAsync();
}
