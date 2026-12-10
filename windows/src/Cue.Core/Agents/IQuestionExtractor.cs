// Ported from macos/Sources/CueCore/Agents/QuestionExtractor.swift @ upstream 3c93cab
using Cue.Core.Models;

namespace Cue.Core.Agents;

/// <summary>
/// Seam for the Tier-0 on-device extractor (<c>AppleFoundationQuestionExtractor</c> upstream).
/// </summary>
/// <remarks>
/// Windows: there is no Apple Foundation Models equivalent, so <c>CallOrchestrator</c> takes
/// <c>null</c> by default and skips the Tier-0 branch (heuristic pre-filter plus Tier 1 only).
/// A later implementation only has to satisfy this contract.
/// </remarks>
public interface IQuestionExtractor
{
    bool IsAvailable { get; }

    Task PrewarmAsync();

    Task ResetAsync();

    /// <summary>Returns <c>null</c> when extraction is unavailable or failed.</summary>
    Task<QuestionExtractionResult?> ExtractAsync(
        IReadOnlyList<TranscriptSegment> recentTail,
        IReadOnlyList<TranscriptSegment> newDelta,
        string entityCheatSheet,
        IReadOnlyList<string> existingTopics,
        IReadOnlyList<string> vocabularyTerms,
        string userDisplayName,
        CancellationToken cancellationToken = default);
}
