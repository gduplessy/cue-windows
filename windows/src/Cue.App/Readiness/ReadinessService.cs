// Windows System Readiness (plan 021), the counterpart of the readiness pills in Sources/CueApp/SettingsView.swift.
// Never reads credentials: the CLI checks are `--version` and flag probes that stop before authentication.

using Cue.Core.Agents;
using Cue.Core.Models;
using Cue.Speech;
using Cue.Speech.Models;

namespace Cue.App.Readiness;

public enum ReadinessStatus
{
    Ready,
    NeedsAttention,

    /// <summary>Missing or unverified, but Cue works without it.</summary>
    Optional,
}

public enum ReadinessFix
{
    None,
    InstallClaude,
    InstallCodex,
    InstallGit,
    MicrophonePrivacy,
    DownloadDefaultModel,
    DownloadHighAccuracyModel,
}

public sealed record ReadinessRow(
    string Id,
    string Title,
    ReadinessStatus Status,
    string Summary,
    string Hint,
    ReadinessFix Fix = ReadinessFix.None);

public sealed class ReadinessService(
    CliEnvironment cliEnvironment,
    ICliProbe probe,
    Func<bool> microphoneDenied,
    Func<string, ModelStatus> modelStatus,
    Func<bool> claudeAuthFailed)
{
    public const string ClaudeRow = "claude";
    public const string CodexRow = "codex";
    public const string GitRow = "git";
    public const string MicrophoneRow = "microphone";
    public const string SpeechRow = "speech";
    public const string HighAccuracyRow = "speech-high-accuracy";
    public const string CalendarRow = "calendar";

    public async Task<IReadOnlyList<ReadinessRow>> EvaluateAsync(
        AppSettings settings,
        TranscriptionMode mode,
        CancellationToken cancellationToken = default)
    {
        var report = await cliEnvironment
            .CheckReadinessAsync(settings, probe, gitBashPath: null, cancellationToken)
            .ConfigureAwait(false);

        var claudeRequired = settings.BackendChoice != AgentBackendChoice.CodexOnly;
        var codexRequired = settings.BackendChoice != AgentBackendChoice.ClaudeOnly;
        var highAccuracy = mode == TranscriptionMode.HighAccuracy;

        return
        [
            Claude(report, claudeRequired),
            Codex(report, codexRequired),
            Git(report),
            Microphone(),
            Speech(SpeechRow, "Speech model", [ModelManifest.ZipformerId], required: true, ReadinessFix.DownloadDefaultModel),
            Speech(
                HighAccuracyRow,
                "High-accuracy speech model",
                [ModelManifest.ParakeetId, ModelManifest.SileroVadId],
                highAccuracy,
                ReadinessFix.DownloadHighAccuracyModel),
            new ReadinessRow(
                CalendarRow,
                "Calendar and account",
                ReadinessStatus.Optional,
                "Not available yet",
                "Google sign-in and calendar context arrive in a later release."),
        ];
    }

    private ReadinessRow Claude(CliReadinessReport report, bool required)
    {
        const string Title = "Claude Code CLI";
        var missing = required ? ReadinessStatus.NeedsAttention : ReadinessStatus.Optional;
        if (report.Installation.ClaudePath is not { } path || report.Claude is not { } result)
        {
            return new ReadinessRow(
                ClaudeRow, Title, missing, "Not found",
                "Install Claude Code, or set its path under General > Advanced, then Re-check.",
                ReadinessFix.InstallClaude);
        }
        if (!result.Supported)
        {
            return new ReadinessRow(
                ClaudeRow, Title, missing, result.Detail,
                $"Found {result.Version ?? "an unknown version"} at {path}. Run `claude update`, then Re-check.",
                ReadinessFix.InstallClaude);
        }
        if (claudeAuthFailed())
        {
            return new ReadinessRow(ClaudeRow, Title, missing, "Not signed in", "Open a terminal, run `claude`, then /login.");
        }
        return new ReadinessRow(
            ClaudeRow, Title, ReadinessStatus.Ready, result.Version ?? "Found",
            $"{path}. Sign-in is checked on first use; Cue never reads your credentials.");
    }

    private static ReadinessRow Codex(CliReadinessReport report, bool required)
    {
        const string Title = "Codex CLI";
        var missing = required ? ReadinessStatus.NeedsAttention : ReadinessStatus.Optional;
        if (report.Installation.CodexPath is not { } path || report.Codex is not { } result)
        {
            return new ReadinessRow(
                CodexRow, Title, missing, "Not found",
                required
                    ? "Your backend choice needs Codex. Install it or set its path under General > Advanced."
                    : "Only needed for the Codex and Hybrid backends.",
                ReadinessFix.InstallCodex);
        }
        return result.Supported
            ? new ReadinessRow(CodexRow, Title, ReadinessStatus.Ready, result.Version ?? "Found", path)
            : new ReadinessRow(CodexRow, Title, missing, result.Detail, path, ReadinessFix.InstallCodex);
    }

    private static ReadinessRow Git(CliReadinessReport report) =>
        report.GitBashPath is { } bash
            ? new ReadinessRow(GitRow, "Git for Windows", ReadinessStatus.Ready, "Found", bash)
            : new ReadinessRow(
                GitRow, "Git for Windows", ReadinessStatus.Optional, "Not found",
                "Recommended for Claude's Bash tool. Cue works without it.", ReadinessFix.InstallGit);

    private ReadinessRow Microphone()
    {
        const string Title = "Microphone privacy";
        return microphoneDenied()
            ? new ReadinessRow(
                MicrophoneRow, Title, ReadinessStatus.NeedsAttention, "Blocked",
                "Turn on microphone access, including \"Let desktop apps access your microphone\".",
                ReadinessFix.MicrophonePrivacy)
            : new ReadinessRow(
                MicrophoneRow, Title, ReadinessStatus.Ready, "Allowed",
                "Windows allows desktop apps to use the microphone.");
    }

    private ReadinessRow Speech(string id, string title, string[] modelIds, bool required, ReadinessFix download)
    {
        var statuses = modelIds.Select(modelStatus).ToArray();
        if (statuses.All(s => s.State == ModelState.Ready))
        {
            return new ReadinessRow(id, title, ReadinessStatus.Ready, "Installed", "Runs on this PC.");
        }

        var missing = required ? ReadinessStatus.NeedsAttention : ReadinessStatus.Optional;
        if (statuses.Any(s => s.State == ModelState.Downloading))
        {
            return new ReadinessRow(id, title, missing, "Downloading", "The download resumes if it is interrupted.");
        }
        var summary = statuses.Any(s => s.State == ModelState.Corrupt) ? "Damaged" : "Not downloaded";
        var hint = required ? "Download to enable live transcription." : "Optional download for higher accuracy.";
        return new ReadinessRow(id, title, missing, summary, hint, download);
    }
}
