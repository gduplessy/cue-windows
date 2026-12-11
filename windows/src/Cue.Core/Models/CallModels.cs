// Ported from macos/Sources/CueCore/Models/CallModels.swift @ upstream 3c93cab

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cue.Core.Platform;

namespace Cue.Core.Models;

[JsonConverter(typeof(RawValueEnumConverter<AudioChannel>))]
public enum AudioChannel
{
    [JsonStringEnumMemberName("localMic")] LocalMic,
    [JsonStringEnumMemberName("remoteSystem")] RemoteSystem,
}

public static class AudioChannelExtensions
{
    extension(AudioChannel channel)
    {
        public string RawValue => RawValueCache<AudioChannel>.RawValue(channel);

        public string DefaultSpeakerLabel => channel switch
        {
            AudioChannel.LocalMic => "You",
            AudioChannel.RemoteSystem => "Remote",
            _ => throw new ArgumentOutOfRangeException(nameof(channel)),
        };
        public static IReadOnlyList<AudioChannel> AllCases => RawValueCache<AudioChannel>.AllCases;

        public static AudioChannel? FromRawValue(string rawValue) => RawValueCache<AudioChannel>.FromRawValue(rawValue);
    }
}

[JsonConverter(typeof(TranscriptSegmentJsonConverter))]
public record struct TranscriptSegment
{
    public TranscriptSegment(
        AudioChannel channel,
        string text,
        string? speakerLabel = null,
        bool isFinal = true,
        DateTimeOffset? timestamp = null,
        Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Channel = channel;
        SpeakerLabel = speakerLabel ?? channel.DefaultSpeakerLabel;
        Text = text;
        IsFinal = isFinal;
        Timestamp = timestamp ?? DateTimeOffset.UtcNow;
    }

    public Guid Id { get; init; }

    public AudioChannel Channel { get; init; }

    public string SpeakerLabel { get; set; }

    public string Text { get; set; }

    public bool IsFinal { get; set; }

    public DateTimeOffset Timestamp { get; init; }

    /// <summary><c>[HH:mm:ss] Speaker: text</c> in the local time zone (Swift <c>Calendar.current</c>).</summary>
    public readonly string FormattedLine
    {
        get
        {
            var local = TimeZoneInfo.ConvertTime(Timestamp, TimeZoneInfo.Local);
            var time = local.ToString("HH':'mm':'ss", CultureInfo.InvariantCulture);
            return $"[{time}] {SpeakerLabel}: {Text}";
        }
    }
}

internal sealed class TranscriptSegmentJsonConverter : SwiftCodableConverter<TranscriptSegment>
{
    protected override TranscriptSegment Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new TranscriptSegment(
            id: c.Decode<Guid>("id"),
            channel: c.Decode<AudioChannel>("channel"),
            speakerLabel: c.Decode<string>("speakerLabel"),
            text: c.Decode<string>("text"),
            isFinal: c.Decode<bool>("isFinal"),
            timestamp: c.Decode<DateTimeOffset>("timestamp"));
    }

    protected override void Encode(KeyedEncoder e, TranscriptSegment value)
    {
        e.Encode("id", value.Id);
        e.Encode("channel", value.Channel);
        e.Encode("speakerLabel", value.SpeakerLabel);
        e.Encode("text", value.Text);
        e.Encode("isFinal", value.IsFinal);
        e.Encode("timestamp", value.Timestamp);
    }
}

[JsonConverter(typeof(RawValueEnumConverter<TipKind>))]
public enum TipKind
{
    /// <summary>Direct factual answer to a question just asked.</summary>
    [JsonStringEnumMemberName("answer")] Answer,

    /// <summary>Suggested question, framing, or tactical move.</summary>
    [JsonStringEnumMemberName("nudge")] Nudge,

    /// <summary>Discrepancy vs notes, prior emails, or commitments.</summary>
    [JsonStringEnumMemberName("contradiction")] Contradiction,

    /// <summary>Deep research worker result.</summary>
    [JsonStringEnumMemberName("research")] Research,

    /// <summary>Anticipated upcoming question + prepared answer.</summary>
    [JsonStringEnumMemberName("preempt")] Preempt,

    /// <summary>Pre-call briefing insight.</summary>
    [JsonStringEnumMemberName("dossier")] Dossier,
}

public static class TipKindExtensions
{
    extension(TipKind kind)
    {
        public string RawValue => RawValueCache<TipKind>.RawValue(kind);

        public string DisplayName => kind switch
        {
            TipKind.Answer => "Answer",
            TipKind.Nudge => "Tip",
            TipKind.Contradiction => "Check",
            TipKind.Research => "Research",
            TipKind.Preempt => "Next Q",
            TipKind.Dossier => "Brief",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        /// <summary>SF Symbol name on macOS; the Windows UI maps it to its own icon set.</summary>
        public string SymbolName => kind switch
        {
            TipKind.Answer => "bolt.fill",
            TipKind.Nudge => "lightbulb.fill",
            TipKind.Contradiction => "exclamationmark.triangle.fill",
            TipKind.Research => "doc.text.magnifyingglass",
            TipKind.Preempt => "sparkles",
            TipKind.Dossier => "person.text.rectangle",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        public static IReadOnlyList<TipKind> AllCases => RawValueCache<TipKind>.AllCases;

        public static TipKind? FromRawValue(string rawValue) => RawValueCache<TipKind>.FromRawValue(rawValue);
    }
}

/// <summary>Int-backed in Swift; encoded as its raw number. Comparable via the enum's numeric value.</summary>
[JsonConverter(typeof(TipPriorityJsonConverter))]
public enum TipPriority
{
    Low = 1,
    Medium = 2,
    High = 3,
}

internal sealed class TipPriorityJsonConverter : JsonConverter<TipPriority>
{
    public override TipPriority Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var raw) || raw is < 1 or > 3)
        {
            throw new JsonException("Cannot initialize TipPriority from invalid raw value.");
        }
        return (TipPriority)raw;
    }

    public override void Write(Utf8JsonWriter writer, TipPriority value, JsonSerializerOptions options) =>
        writer.WriteNumberValue((int)value);
}

[JsonConverter(typeof(TipCardJsonConverter))]
public record struct TipCard
{
    public TipCard(
        TipKind kind,
        string title,
        EquatableArray<string> bullets,
        string? detail = null,
        EquatableArray<string> sources = default,
        EquatableArray<CardLink> links = default,
        CardVisual? visual = null,
        TipPriority priority = TipPriority.Medium,
        DateTimeOffset? createdAt = null,
        bool isPinned = false,
        bool isDismissed = false,
        string? topicKey = null,
        int revision = 1,
        DateTimeOffset? updatedAt = null,
        bool isUpdating = false,
        Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Kind = kind;
        Title = title;
        Bullets = bullets;
        Detail = detail;
        Sources = sources;
        Links = links;
        Visual = visual;
        Priority = priority;
        CreatedAt = createdAt ?? DateTimeOffset.UtcNow;
        IsPinned = isPinned;
        IsDismissed = isDismissed;
        TopicKey = topicKey;
        Revision = revision;
        UpdatedAt = updatedAt ?? CreatedAt;
        IsUpdating = isUpdating;
    }

    public Guid Id { get; init; }

    public TipKind Kind { get; init; }

    public string Title { get; init; }

    public EquatableArray<string> Bullets { get; init; }

    public string? Detail { get; init; }

    public EquatableArray<string> Sources { get; init; }

    public EquatableArray<CardLink> Links { get; set; }

    public CardVisual? Visual { get; set; }

    public TipPriority Priority { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public bool IsPinned { get; set; }

    public bool IsDismissed { get; set; }

    public string? TopicKey { get; set; }

    public int Revision { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public bool IsUpdating { get; set; }
}

internal sealed class TipCardJsonConverter : SwiftCodableConverter<TipCard>
{
    protected override TipCard Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        var id = c.Decode<Guid>("id");
        var kind = c.Decode<TipKind>("kind");
        var title = c.Decode<string>("title");
        var bullets = c.DecodeArray<string>("bullets");
        var detail = c.DecodeIfPresent<string>("detail");
        var sources = c.DecodeArrayIfPresent<string>("sources") ?? default;
        var links = c.DecodeArrayIfPresent<CardLink>("links") ?? default;
        var visual = c.DecodeIfPresent<CardVisual>("visual");
        var priority = c.DecodeIfPresentValue<TipPriority>("priority") ?? TipPriority.Medium;
        var createdAt = c.Decode<DateTimeOffset>("createdAt");
        return new TipCard(
            id: id,
            kind: kind,
            title: title,
            bullets: bullets,
            detail: detail,
            sources: sources,
            links: links,
            visual: visual,
            priority: priority,
            createdAt: createdAt,
            isPinned: c.DecodeIfPresentValue<bool>("isPinned") ?? false,
            isDismissed: c.DecodeIfPresentValue<bool>("isDismissed") ?? false,
            topicKey: c.DecodeIfPresent<string>("topicKey"),
            revision: c.DecodeIfPresentValue<int>("revision") ?? 1,
            updatedAt: c.DecodeIfPresentValue<DateTimeOffset>("updatedAt") ?? createdAt,
            isUpdating: c.DecodeIfPresentValue<bool>("isUpdating") ?? false);
    }

    protected override void Encode(KeyedEncoder e, TipCard value)
    {
        e.Encode("id", value.Id);
        e.Encode("kind", value.Kind);
        e.Encode("title", value.Title);
        e.EncodeArray("bullets", value.Bullets);
        e.EncodeIfPresent("detail", value.Detail);
        e.EncodeArray("sources", value.Sources);
        e.EncodeArray("links", value.Links);
        e.EncodeIfPresent("visual", value.Visual);
        e.Encode("priority", value.Priority);
        e.Encode("createdAt", value.CreatedAt);
        e.Encode("isPinned", value.IsPinned);
        e.Encode("isDismissed", value.IsDismissed);
        e.EncodeIfPresent("topicKey", value.TopicKey);
        e.Encode("revision", value.Revision);
        e.Encode("updatedAt", value.UpdatedAt);
        e.Encode("isUpdating", value.IsUpdating);
    }
}

[JsonConverter(typeof(PreemptedQuestionJsonConverter))]
public sealed record PreemptedQuestion
{
    public PreemptedQuestion(
        string question,
        string preparedAnswer,
        EquatableArray<string> supportingFacts = default,
        DateTimeOffset? createdAt = null,
        Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Question = question;
        PreparedAnswer = preparedAnswer;
        SupportingFacts = supportingFacts;
        CreatedAt = createdAt ?? DateTimeOffset.UtcNow;
    }

    public Guid Id { get; init; }

    public string Question { get; init; }

    public string PreparedAnswer { get; init; }

    public EquatableArray<string> SupportingFacts { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
}

internal sealed class PreemptedQuestionJsonConverter : SwiftCodableConverter<PreemptedQuestion>
{
    protected override PreemptedQuestion Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new PreemptedQuestion(
            id: c.Decode<Guid>("id"),
            question: c.Decode<string>("question"),
            preparedAnswer: c.Decode<string>("preparedAnswer"),
            supportingFacts: c.DecodeArray<string>("supportingFacts"),
            createdAt: c.Decode<DateTimeOffset>("createdAt"));
    }

    protected override void Encode(KeyedEncoder e, PreemptedQuestion value)
    {
        e.Encode("id", value.Id);
        e.Encode("question", value.Question);
        e.Encode("preparedAnswer", value.PreparedAnswer);
        e.EncodeArray("supportingFacts", value.SupportingFacts);
        e.Encode("createdAt", value.CreatedAt);
    }
}

[JsonConverter(typeof(RawValueEnumConverter<WorkerState>))]
public enum WorkerState
{
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("completed")] Completed,
    [JsonStringEnumMemberName("failed")] Failed,
}

public static class WorkerStateExtensions
{
    extension(WorkerState state)
    {
        public string RawValue => RawValueCache<WorkerState>.RawValue(state);
        public static WorkerState? FromRawValue(string rawValue) => RawValueCache<WorkerState>.FromRawValue(rawValue);
    }
}

[JsonConverter(typeof(ResearchWorkerStatusJsonConverter))]
public record struct ResearchWorkerStatus
{
    public ResearchWorkerStatus(
        string query,
        string sourceHint,
        string backendName,
        WorkerState state = WorkerState.Running,
        DateTimeOffset? startedAt = null,
        DateTimeOffset? finishedAt = null,
        string? summary = null,
        Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Query = query;
        SourceHint = sourceHint;
        BackendName = backendName;
        State = state;
        StartedAt = startedAt ?? DateTimeOffset.UtcNow;
        FinishedAt = finishedAt;
        Summary = summary;
    }

    public Guid Id { get; init; }

    public string Query { get; init; }

    public string SourceHint { get; set; }

    public string BackendName { get; init; }

    public WorkerState State { get; set; }

    public DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? FinishedAt { get; set; }

    public string? Summary { get; set; }
}

internal sealed class ResearchWorkerStatusJsonConverter : SwiftCodableConverter<ResearchWorkerStatus>
{
    protected override ResearchWorkerStatus Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new ResearchWorkerStatus(
            id: c.Decode<Guid>("id"),
            query: c.Decode<string>("query"),
            sourceHint: c.Decode<string>("sourceHint"),
            backendName: c.Decode<string>("backendName"),
            state: c.Decode<WorkerState>("state"),
            startedAt: c.Decode<DateTimeOffset>("startedAt"),
            finishedAt: c.DecodeIfPresentValue<DateTimeOffset>("finishedAt"),
            summary: c.DecodeIfPresent<string>("summary"));
    }

    protected override void Encode(KeyedEncoder e, ResearchWorkerStatus value)
    {
        e.Encode("id", value.Id);
        e.Encode("query", value.Query);
        e.Encode("sourceHint", value.SourceHint);
        e.Encode("backendName", value.BackendName);
        e.Encode("state", value.State);
        e.Encode("startedAt", value.StartedAt);
        e.EncodeIfPresentValue("finishedAt", value.FinishedAt);
        e.EncodeIfPresent("summary", value.Summary);
    }
}

[JsonConverter(typeof(CallDossierJsonConverter))]
public record struct CallDossier
{
    public CallDossier(
        string meetingTitle,
        EquatableArray<string> attendees = default,
        string summary = "",
        EquatableArray<string> keyFacts = default,
        EquatableArray<string> openCommitments = default,
        EquatableArray<string> likelyTopics = default,
        EquatableArray<CardLink> links = default,
        DateTimeOffset? generatedAt = null)
    {
        MeetingTitle = meetingTitle;
        Attendees = attendees;
        Summary = summary;
        KeyFacts = keyFacts;
        OpenCommitments = openCommitments;
        LikelyTopics = likelyTopics;
        Links = links;
        GeneratedAt = generatedAt ?? DateTimeOffset.UtcNow;
    }

    public string MeetingTitle { get; set; }

    public EquatableArray<string> Attendees { get; set; }

    public string Summary { get; set; }

    public EquatableArray<string> KeyFacts { get; set; }

    public EquatableArray<string> OpenCommitments { get; set; }

    public EquatableArray<string> LikelyTopics { get; set; }

    public EquatableArray<CardLink> Links { get; set; }

    public DateTimeOffset GeneratedAt { get; set; }
}

internal sealed class CallDossierJsonConverter : SwiftCodableConverter<CallDossier>
{
    protected override CallDossier Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new CallDossier(
            meetingTitle: c.Decode<string>("meetingTitle"),
            attendees: c.DecodeArray<string>("attendees"),
            summary: c.Decode<string>("summary"),
            keyFacts: c.DecodeArray<string>("keyFacts"),
            openCommitments: c.DecodeArray<string>("openCommitments"),
            likelyTopics: c.DecodeArray<string>("likelyTopics"),
            links: c.DecodeArray<CardLink>("links"),
            generatedAt: c.Decode<DateTimeOffset>("generatedAt"));
    }

    protected override void Encode(KeyedEncoder e, CallDossier value)
    {
        e.Encode("meetingTitle", value.MeetingTitle);
        e.EncodeArray("attendees", value.Attendees);
        e.Encode("summary", value.Summary);
        e.EncodeArray("keyFacts", value.KeyFacts);
        e.EncodeArray("openCommitments", value.OpenCommitments);
        e.EncodeArray("likelyTopics", value.LikelyTopics);
        e.EncodeArray("links", value.Links);
        e.Encode("generatedAt", value.GeneratedAt);
    }
}

/// <summary>A detected call. Not Codable. <see cref="BundleID"/> holds the Windows process image name.</summary>
public sealed record DetectedCall
{
    public DetectedCall(
        string appName,
        string bundleID,
        int pid,
        bool cameraActive,
        bool micActive,
        DateTimeOffset? detectedAt = null,
        Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        AppName = appName;
        BundleID = bundleID;
        Pid = pid;
        CameraActive = cameraActive;
        MicActive = micActive;
        DetectedAt = detectedAt ?? DateTimeOffset.UtcNow;
    }

    public Guid Id { get; init; }

    public string AppName { get; init; }

    public string BundleID { get; init; }

    public int Pid { get; init; }

    public bool CameraActive { get; init; }

    public bool MicActive { get; init; }

    public DateTimeOffset DetectedAt { get; init; }
}

[JsonConverter(typeof(RawValueEnumConverter<AgentBackendChoice>))]
public enum AgentBackendChoice
{
    [JsonStringEnumMemberName("claude")] ClaudeOnly,
    [JsonStringEnumMemberName("codex")] CodexOnly,
    [JsonStringEnumMemberName("hybrid")] HybridClaudeCodex,
}

public static class AgentBackendChoiceExtensions
{
    extension(AgentBackendChoice choice)
    {
        public string RawValue => RawValueCache<AgentBackendChoice>.RawValue(choice);

        public string Id => choice.RawValue;

        public string DisplayName => choice switch
        {
            AgentBackendChoice.ClaudeOnly => "Claude Code (Default)",
            AgentBackendChoice.CodexOnly => "Codex CLI",
            AgentBackendChoice.HybridClaudeCodex => "Hybrid (Claude Fast + Codex Deep)",
            _ => throw new ArgumentOutOfRangeException(nameof(choice)),
        };

        public string ShortLabel => choice switch
        {
            AgentBackendChoice.ClaudeOnly => "Claude",
            AgentBackendChoice.CodexOnly => "Codex",
            AgentBackendChoice.HybridClaudeCodex => "Claude + Codex",
            _ => throw new ArgumentOutOfRangeException(nameof(choice)),
        };
        public static IReadOnlyList<AgentBackendChoice> AllCases => RawValueCache<AgentBackendChoice>.AllCases;

        public static AgentBackendChoice? FromRawValue(string rawValue) =>
            RawValueCache<AgentBackendChoice>.FromRawValue(rawValue);
    }
}

[JsonConverter(typeof(PostCallReportJsonConverter))]
public record struct PostCallReport
{
    public PostCallReport(
        string title,
        DateTimeOffset startedAt,
        DateTimeOffset endedAt,
        string summary,
        string markdownPath,
        EquatableArray<string> keyDecisions = default,
        EquatableArray<string> actionItems = default,
        bool syncedWithAgent = false,
        string? syncOutput = null,
        string? autoEndReasonLabel = null,
        bool memoryUpdated = false,
        EquatableArray<string> memoryChanges = default,
        bool canUndoMemory = false,
        bool memoryUndone = false,
        Guid? id = null)
    {
        Id = id ?? Guid.NewGuid();
        Title = title;
        StartedAt = startedAt;
        EndedAt = endedAt;
        Summary = summary;
        KeyDecisions = keyDecisions;
        ActionItems = actionItems;
        MarkdownPath = markdownPath;
        SyncedWithAgent = syncedWithAgent;
        SyncOutput = syncOutput;
        AutoEndReasonLabel = autoEndReasonLabel;
        MemoryUpdated = memoryUpdated;
        MemoryChanges = memoryChanges;
        CanUndoMemory = canUndoMemory;
        MemoryUndone = memoryUndone;
    }

    public Guid Id { get; init; }

    public string Title { get; init; }

    public DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset EndedAt { get; init; }

    public string Summary { get; init; }

    public EquatableArray<string> KeyDecisions { get; init; }

    public EquatableArray<string> ActionItems { get; init; }

    public string MarkdownPath { get; init; }

    public bool SyncedWithAgent { get; set; }

    public string? SyncOutput { get; set; }

    public string? AutoEndReasonLabel { get; init; }

    public bool MemoryUpdated { get; set; }

    public EquatableArray<string> MemoryChanges { get; set; }

    public bool CanUndoMemory { get; set; }

    public bool MemoryUndone { get; set; }
}

internal sealed class PostCallReportJsonConverter : SwiftCodableConverter<PostCallReport>
{
    protected override PostCallReport Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        return new PostCallReport(
            id: c.DecodeIfPresentValue<Guid>("id") ?? Guid.NewGuid(),
            title: c.Decode<string>("title"),
            startedAt: c.Decode<DateTimeOffset>("startedAt"),
            endedAt: c.Decode<DateTimeOffset>("endedAt"),
            summary: c.Decode<string>("summary"),
            keyDecisions: c.DecodeArrayIfPresent<string>("keyDecisions") ?? default,
            actionItems: c.DecodeArrayIfPresent<string>("actionItems") ?? default,
            markdownPath: c.Decode<string>("markdownPath"),
            syncedWithAgent: c.DecodeIfPresentValue<bool>("syncedWithAgent") ?? false,
            syncOutput: c.DecodeIfPresent<string>("syncOutput"),
            autoEndReasonLabel: c.DecodeIfPresent<string>("autoEndReasonLabel"),
            memoryUpdated: c.DecodeIfPresentValue<bool>("memoryUpdated") ?? false,
            memoryChanges: c.DecodeArrayIfPresent<string>("memoryChanges") ?? default,
            canUndoMemory: c.DecodeIfPresentValue<bool>("canUndoMemory") ?? false,
            memoryUndone: c.DecodeIfPresentValue<bool>("memoryUndone") ?? false);
    }

    protected override void Encode(KeyedEncoder e, PostCallReport value)
    {
        e.Encode("id", value.Id);
        e.Encode("title", value.Title);
        e.Encode("startedAt", value.StartedAt);
        e.Encode("endedAt", value.EndedAt);
        e.Encode("summary", value.Summary);
        e.EncodeArray("keyDecisions", value.KeyDecisions);
        e.EncodeArray("actionItems", value.ActionItems);
        e.Encode("markdownPath", value.MarkdownPath);
        e.Encode("syncedWithAgent", value.SyncedWithAgent);
        e.EncodeIfPresent("syncOutput", value.SyncOutput);
        e.EncodeIfPresent("autoEndReasonLabel", value.AutoEndReasonLabel);
        e.Encode("memoryUpdated", value.MemoryUpdated);
        e.EncodeArray("memoryChanges", value.MemoryChanges);
        e.Encode("canUndoMemory", value.CanUndoMemory);
        e.Encode("memoryUndone", value.MemoryUndone);
    }
}

[JsonConverter(typeof(AppSettingsJsonConverter))]
public partial record struct AppSettings
{
    public const int CurrentSettingsVersion = 3;

    public const string DefaultResearchInstructions =
        "Use whatever local skills, MCP tools, CLI utilities, and workspace files are already available in your environment to gather real context for the user:\n"
        + "- Check calendar events around the current time to identify the meeting title, attendees, and agenda.\n"
        + "- Search personal notes, CRMs, email threads, docs, past sessions, and local files relevant to the attendees or topics discussed.\n"
        + "- Strictly READ-ONLY during a live call: never send messages/emails, edit files, or mutate databases.";

    public const string DefaultPostCallSyncPrompt =
        "Review the saved call summary and transcript file below. Using any personal notes, CRM, or knowledge-base skills installed in your environment, record this call and its action items cleanly (avoiding duplicates). Report concisely what was saved.";

    // Windows: %USERPROFILE%\Documents is often protected by Windows Defender Controlled Folder Access
    // and OneDrive Known Folder Move, so default call reports and memory to %LOCALAPPDATA%\Cue.
    public static string DefaultExportDirectory => Path.Combine(CuePaths.LocalAppData(), "Cue", "Calls");

    // Windows: defaults alongside call reports under %LOCALAPPDATA%\Cue instead of Documents\Cue Calls\Memory.
    public static string DefaultMemoryDirectory => Path.Combine(CuePaths.LocalAppData(), "Cue", "Memory");

    // Windows: previous default folders under Documents, used by one-time startup migration.
    public static string LegacyDocumentsExportDirectory => Path.Combine(CuePaths.Documents(), "Cue Calls");

    public static string LegacyDocumentsMemoryDirectory => Path.Combine(CuePaths.Documents(), "Cue Calls", "Memory");

    public static AppSettings Default
    {
        get
        {
            var home = CuePaths.Home();
            var fullName = SwiftText.TrimWhitespaceAndNewlines(CuePaths.UserFullName());
            var firstName = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "You";
            return new AppSettings(
                backendChoice: AgentBackendChoice.ClaudeOnly,
                claudeCLIPath: "",
                codexCLIPath: "",
                claudeFastModel: "claude-haiku-4-5",
                claudeDeepModel: "sonnet",
                codexModel: "",
                stealthModeEnabled: true,
                autoDetectCalls: true,
                autoEndCalls: true,
                autoCheckForUpdates: true,
                allowWebSearch: true,
                useAppleCalendar: true,
                useOnDeviceExtractor: false,
                logLLMPrompts: false,
                coachIntervalSeconds: 3,
                preemptIntervalSeconds: 45,
                maxConcurrentWorkers: 3,
                exportDirectory: DefaultExportDirectory,
                workingDirectory: home,
                userDisplayName: firstName,
                userContext: "",
                researchInstructions: DefaultResearchInstructions,
                postCallSyncPrompt: DefaultPostCallSyncPrompt,
                customVocabulary: "",
                memoryEnabled: true,
                autoUpdateMemory: true,
                memoryDirectory: DefaultMemoryDirectory,
                memoryCompactionIntervalCalls: 10,
                settingsVersion: CurrentSettingsVersion);
        }
    }

    public AppSettings(
        AgentBackendChoice backendChoice,
        string claudeFastModel,
        string claudeDeepModel,
        string codexModel,
        bool stealthModeEnabled,
        bool autoDetectCalls,
        double coachIntervalSeconds,
        double preemptIntervalSeconds,
        int maxConcurrentWorkers,
        string exportDirectory,
        string workingDirectory,
        string userDisplayName,
        string claudeCLIPath = "",
        string codexCLIPath = "",
        bool autoEndCalls = true,
        bool autoCheckForUpdates = true,
        bool allowWebSearch = true,
        bool useAppleCalendar = true,
        bool useOnDeviceExtractor = false,
        bool logLLMPrompts = false,
        string userContext = "",
        string researchInstructions = DefaultResearchInstructions,
        string postCallSyncPrompt = DefaultPostCallSyncPrompt,
        string customVocabulary = "",
        bool memoryEnabled = true,
        bool autoUpdateMemory = true,
        string? memoryDirectory = null,
        int memoryCompactionIntervalCalls = 10,
        int settingsVersion = CurrentSettingsVersion)
    {
        SettingsVersion = settingsVersion;
        BackendChoice = backendChoice;
        ClaudeCLIPath = claudeCLIPath;
        CodexCLIPath = codexCLIPath;
        ClaudeFastModel = claudeFastModel;
        ClaudeDeepModel = claudeDeepModel;
        CodexModel = codexModel;
        StealthModeEnabled = stealthModeEnabled;
        AutoDetectCalls = autoDetectCalls;
        AutoEndCalls = autoEndCalls;
        AutoCheckForUpdates = autoCheckForUpdates;
        AllowWebSearch = allowWebSearch;
        UseAppleCalendar = useAppleCalendar;
        UseOnDeviceExtractor = useOnDeviceExtractor;
        LogLLMPrompts = logLLMPrompts;
        CoachIntervalSeconds = double.IsFinite(coachIntervalSeconds) ? Math.Max(2, coachIntervalSeconds) : 3;
        PreemptIntervalSeconds = double.IsFinite(preemptIntervalSeconds) ? Math.Max(20, preemptIntervalSeconds) : 45;
        MaxConcurrentWorkers = Math.Max(1, Math.Min(5, maxConcurrentWorkers));
        ExportDirectory = exportDirectory;
        WorkingDirectory = workingDirectory;
        UserDisplayName = userDisplayName;
        UserContext = userContext;
        ResearchInstructions = researchInstructions;
        PostCallSyncPrompt = postCallSyncPrompt;
        CustomVocabulary = customVocabulary;
        MemoryEnabled = memoryEnabled;
        AutoUpdateMemory = autoUpdateMemory;
        var trimmedMemoryDir = SwiftText.TrimWhitespaceAndNewlines(memoryDirectory ?? "");
        MemoryDirectory = trimmedMemoryDir.Length == 0 ? DefaultMemoryDirectory : trimmedMemoryDir;
        MemoryCompactionIntervalCalls = Math.Max(3, Math.Min(100, memoryCompactionIntervalCalls));
    }

    public int SettingsVersion { get; set; }

    public AgentBackendChoice BackendChoice { get; set; }

    public string ClaudeCLIPath { get; set; }

    public string CodexCLIPath { get; set; }

    public string ClaudeFastModel { get; set; }

    public string ClaudeDeepModel { get; set; }

    public string CodexModel { get; set; }

    public bool StealthModeEnabled { get; set; }

    public bool AutoDetectCalls { get; set; }

    /// <summary>When enabled, automatically stops listening and exports notes after the active call ends or goes quiet.</summary>
    public bool AutoEndCalls { get; set; }

    public bool AutoCheckForUpdates { get; set; }

    public bool AllowWebSearch { get; set; }

    /// <summary>
    /// On Windows: enables calendar context from the signed-in calendar provider.
    /// (macOS: reads active Calendar meetings via EventKit.) The name is kept for JSON schema parity.
    /// </summary>
    public bool UseAppleCalendar { get; set; }

    public bool UseOnDeviceExtractor { get; set; }

    /// <summary>
    /// When enabled, writes full LLM system prompts, contexts, tool inputs/outputs, and raw responses
    /// to owner-only per-session JSONL files for debugging.
    /// </summary>
    public bool LogLLMPrompts { get; set; }

    public double CoachIntervalSeconds { get; set; }

    public double PreemptIntervalSeconds { get; set; }

    public int MaxConcurrentWorkers { get; set; }

    public string ExportDirectory { get; set; }

    public string WorkingDirectory { get; set; }

    public string UserDisplayName { get; set; }

    /// <summary>
    /// Brief local profile of the user's role, company, and current focus injected into live-call
    /// agents so they stay grounded from second 0.
    /// </summary>
    public string UserContext { get; set; }

    /// <summary>User-customizable prompt instructions telling the CLI agent how to use their installed skills, notes, calendar, CRM, and local files.</summary>
    public string ResearchInstructions { get; set; }

    /// <summary>Optional prompt run on demand after a call ends (e.g. to sync the saved Markdown report into the user's CRM or notes skill).</summary>
    public string PostCallSyncPrompt { get; set; }

    /// <summary>
    /// Comma- or newline-separated custom vocabulary (names, companies, acronyms, technical terms)
    /// used to bias live speech recognition and provide spelling hints.
    /// </summary>
    public string CustomVocabulary { get; set; }

    /// <summary>When enabled, Cue hydrates relevant local Markdown memory files before/during calls.</summary>
    public bool MemoryEnabled { get; set; }

    /// <summary>When enabled, Cue automatically extracts durable learnings into Markdown memory after each call.</summary>
    public bool AutoUpdateMemory { get; set; }

    /// <summary>Local folder storing <c>MEMORY.md</c>, <c>vocabulary.md</c>, and <c>people/</c>, <c>orgs/</c>, <c>topics/</c> Markdown files.</summary>
    public string MemoryDirectory { get; set; }

    /// <summary>Number of recorded calls between automatic deterministic memory compactions (clamped to 3...100).</summary>
    public int MemoryCompactionIntervalCalls { get; set; }
}

internal sealed class AppSettingsJsonConverter : SwiftCodableConverter<AppSettings>
{
    protected override AppSettings Decode(JsonElement element, JsonSerializerOptions options)
    {
        var c = new KeyedDecoder(element, options);
        var d = AppSettings.Default;
        var rawCoach = c.DecodeIfPresentValue<double>("coachIntervalSeconds") ?? d.CoachIntervalSeconds;
        var rawPreempt = c.DecodeIfPresentValue<double>("preemptIntervalSeconds") ?? d.PreemptIntervalSeconds;
        var rawMemoryDir = c.DecodeIfPresent<string>("memoryDirectory") is { } dir
            ? SwiftText.TrimWhitespaceAndNewlines(dir)
            : null;
        var rawCompactionInterval = c.DecodeIfPresentValue<int>("memoryCompactionIntervalCalls")
            ?? d.MemoryCompactionIntervalCalls;

        // Assigned through properties (not the init) so each fallback matches Swift's init(from:) exactly.
        return d with
        {
            SettingsVersion = c.DecodeIfPresentValue<int>("settingsVersion") ?? 1,
            BackendChoice = c.DecodeIfPresentValue<AgentBackendChoice>("backendChoice") ?? d.BackendChoice,
            ClaudeCLIPath = c.DecodeIfPresent<string>("claudeCLIPath") ?? d.ClaudeCLIPath,
            CodexCLIPath = c.DecodeIfPresent<string>("codexCLIPath") ?? d.CodexCLIPath,
            ClaudeFastModel = c.DecodeIfPresent<string>("claudeFastModel") ?? d.ClaudeFastModel,
            ClaudeDeepModel = c.DecodeIfPresent<string>("claudeDeepModel") ?? d.ClaudeDeepModel,
            CodexModel = c.DecodeIfPresent<string>("codexModel") ?? d.CodexModel,
            StealthModeEnabled = c.DecodeIfPresentValue<bool>("stealthModeEnabled") ?? d.StealthModeEnabled,
            AutoDetectCalls = c.DecodeIfPresentValue<bool>("autoDetectCalls") ?? d.AutoDetectCalls,
            AutoEndCalls = c.DecodeIfPresentValue<bool>("autoEndCalls") ?? true,
            AutoCheckForUpdates = c.DecodeIfPresentValue<bool>("autoCheckForUpdates") ?? true,
            AllowWebSearch = c.DecodeIfPresentValue<bool>("allowWebSearch") ?? d.AllowWebSearch,
            UseAppleCalendar = c.DecodeIfPresentValue<bool>("useAppleCalendar") ?? true,
            UseOnDeviceExtractor = c.DecodeIfPresentValue<bool>("useOnDeviceExtractor") ?? false,
            LogLLMPrompts = c.DecodeIfPresentValue<bool>("logLLMPrompts") ?? false,
            CoachIntervalSeconds = double.IsFinite(rawCoach) ? Math.Max(2, rawCoach) : d.CoachIntervalSeconds,
            PreemptIntervalSeconds = double.IsFinite(rawPreempt) ? Math.Max(20, rawPreempt) : d.PreemptIntervalSeconds,
            MaxConcurrentWorkers = Math.Max(1, Math.Min(5, c.DecodeIfPresentValue<int>("maxConcurrentWorkers") ?? d.MaxConcurrentWorkers)),
            ExportDirectory = c.DecodeIfPresent<string>("exportDirectory") ?? d.ExportDirectory,
            WorkingDirectory = c.DecodeIfPresent<string>("workingDirectory") ?? d.WorkingDirectory,
            UserDisplayName = c.DecodeIfPresent<string>("userDisplayName") ?? d.UserDisplayName,
            UserContext = c.DecodeIfPresent<string>("userContext") ?? "",
            ResearchInstructions = c.DecodeIfPresent<string>("researchInstructions") ?? d.ResearchInstructions,
            PostCallSyncPrompt = c.DecodeIfPresent<string>("postCallSyncPrompt") ?? d.PostCallSyncPrompt,
            CustomVocabulary = c.DecodeIfPresent<string>("customVocabulary") ?? "",
            MemoryEnabled = c.DecodeIfPresentValue<bool>("memoryEnabled") ?? d.MemoryEnabled,
            // Upgraded installs missing `autoUpdateMemory` default to off (opt-in) so existing users
            // are not surprised by an extra deep-model pass or automatic writes to Documents;
            // brand-new installs still get AppSettings.Default.AutoUpdateMemory == true.
            AutoUpdateMemory = c.DecodeIfPresentValue<bool>("autoUpdateMemory") ?? false,
            MemoryDirectory = string.IsNullOrEmpty(rawMemoryDir) ? d.MemoryDirectory : rawMemoryDir,
            MemoryCompactionIntervalCalls = Math.Max(3, Math.Min(100, rawCompactionInterval)),
        };
    }

    // Keys are written in sorted order, matching SettingsStore's `.sortedKeys` encoder on macOS.
    protected override void Encode(KeyedEncoder e, AppSettings value)
    {
        e.Encode("allowWebSearch", value.AllowWebSearch);
        e.Encode("autoCheckForUpdates", value.AutoCheckForUpdates);
        e.Encode("autoDetectCalls", value.AutoDetectCalls);
        e.Encode("autoEndCalls", value.AutoEndCalls);
        e.Encode("autoUpdateMemory", value.AutoUpdateMemory);
        e.Encode("backendChoice", value.BackendChoice);
        e.Encode("claudeCLIPath", value.ClaudeCLIPath);
        e.Encode("claudeDeepModel", value.ClaudeDeepModel);
        e.Encode("claudeFastModel", value.ClaudeFastModel);
        e.Encode("coachIntervalSeconds", value.CoachIntervalSeconds);
        e.Encode("codexCLIPath", value.CodexCLIPath);
        e.Encode("codexModel", value.CodexModel);
        e.Encode("customVocabulary", value.CustomVocabulary);
        e.Encode("exportDirectory", value.ExportDirectory);
        e.Encode("logLLMPrompts", value.LogLLMPrompts);
        e.Encode("maxConcurrentWorkers", value.MaxConcurrentWorkers);
        e.Encode("memoryCompactionIntervalCalls", value.MemoryCompactionIntervalCalls);
        e.Encode("memoryDirectory", value.MemoryDirectory);
        e.Encode("memoryEnabled", value.MemoryEnabled);
        e.Encode("postCallSyncPrompt", value.PostCallSyncPrompt);
        e.Encode("preemptIntervalSeconds", value.PreemptIntervalSeconds);
        e.Encode("researchInstructions", value.ResearchInstructions);
        e.Encode("settingsVersion", value.SettingsVersion);
        e.Encode("stealthModeEnabled", value.StealthModeEnabled);
        e.Encode("useAppleCalendar", value.UseAppleCalendar);
        e.Encode("useOnDeviceExtractor", value.UseOnDeviceExtractor);
        e.Encode("userContext", value.UserContext);
        e.Encode("userDisplayName", value.UserDisplayName);
        e.Encode("workingDirectory", value.WorkingDirectory);
    }
}
