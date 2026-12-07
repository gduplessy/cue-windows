// Support types for the Swift ports (not a ported file): the shared System.Text.Json
// configuration for every Codable model. Source-generated so Cue.Core stays trim-safe.

using System.Text.Json;
using System.Text.Json.Serialization;
using Cue.Core.Agents;
using Cue.Core.Memory;

namespace Cue.Core.Models;

/// <summary>JSON coding for the Codable models, byte-compatible with the macOS app's JSONEncoder/JSONDecoder.</summary>
public static class CueJson
{
    /// <summary>
    /// <see cref="JsonSerializerDefaults.Web"/> plus strict numbers, Swift date and UUID formats,
    /// and source-generated metadata for every Codable model.
    /// </summary>
    public static JsonSerializerOptions Options => CueJsonContext.Default.Options;

    public static T Deserialize<T>(string json) =>
        JsonSerializer.Deserialize(json, SwiftJson.TypeInfo<T>(Options))
            ?? throw new JsonException($"Expected {typeof(T).Name} but found null.");

    public static T Deserialize<T>(ReadOnlySpan<byte> utf8Json) =>
        JsonSerializer.Deserialize(utf8Json, SwiftJson.TypeInfo<T>(Options))
            ?? throw new JsonException($"Expected {typeof(T).Name} but found null.");

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, SwiftJson.TypeInfo<T>(Options));

    public static byte[] SerializeToUtf8Bytes<T>(T value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, SwiftJson.TypeInfo<T>(Options));
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    NumberHandling = JsonNumberHandling.Strict,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Converters = new[] { typeof(SwiftDateJsonConverter), typeof(SwiftUuidJsonConverter) })]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(AudioChannel))]
[JsonSerializable(typeof(TranscriptSegment))]
[JsonSerializable(typeof(TipKind))]
[JsonSerializable(typeof(TipPriority))]
[JsonSerializable(typeof(TipCard))]
[JsonSerializable(typeof(PreemptedQuestion))]
[JsonSerializable(typeof(WorkerState))]
[JsonSerializable(typeof(ResearchWorkerStatus))]
[JsonSerializable(typeof(CallDossier))]
[JsonSerializable(typeof(AgentBackendChoice))]
[JsonSerializable(typeof(PostCallReport))]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(LinkKind))]
[JsonSerializable(typeof(CardLink))]
[JsonSerializable(typeof(MetricItem))]
[JsonSerializable(typeof(TableVisual))]
[JsonSerializable(typeof(ChartStyle))]
[JsonSerializable(typeof(ChartPoint))]
[JsonSerializable(typeof(ChartVisual))]
[JsonSerializable(typeof(QuoteVisual))]
[JsonSerializable(typeof(PersonVisual))]
[JsonSerializable(typeof(ChecklistItem))]
[JsonSerializable(typeof(CardVisual))]
[JsonSerializable(typeof(LenientCardVisual))]
[JsonSerializable(typeof(MemoryEntityKind))]
[JsonSerializable(typeof(MemoryFrontmatter))]
[JsonSerializable(typeof(MemoryFactUpdate))]
[JsonSerializable(typeof(MemoryCommitmentUpdate))]
[JsonSerializable(typeof(MemoryLinkEntry))]
[JsonSerializable(typeof(MemoryEntityUpdate))]
[JsonSerializable(typeof(MemoryObjectionAnswer))]
[JsonSerializable(typeof(MemoryPatch))]
[JsonSerializable(typeof(MemoryFeedbackSignals))]
[JsonSerializable(typeof(CoachTurnOutput))]
[JsonSerializable(typeof(CardLinkPayload))]
[JsonSerializable(typeof(CoachTipPayload))]
[JsonSerializable(typeof(ResearchRequestPayload))]
[JsonSerializable(typeof(ResearchWorkerOutput))]
[JsonSerializable(typeof(ResearchFinding))]
[JsonSerializable(typeof(PreemptorOutput))]
[JsonSerializable(typeof(PreemptQuestionPayload))]
[JsonSerializable(typeof(DossierOutput))]
[JsonSerializable(typeof(PostCallSummaryOutput))]
internal sealed partial class CueJsonContext : JsonSerializerContext;
