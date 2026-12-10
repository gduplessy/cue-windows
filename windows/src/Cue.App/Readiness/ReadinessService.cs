// Windows System Readiness (plan 021), the counterpart of the readiness pills in macos/Sources/CueApp/SettingsView.swift.
// Never reads credentials: the CLI checks are `--version` and flag probes that stop before authentication.

using Cue.Core.Accounts;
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
    SignInGoogle,
    ReconnectGoogle,
    ConnectCalendar,
}

/// <summary>What the calendar row is computed from.</summary>
public sealed record CalendarSetup(bool SignInConfigured, AccountState State, bool HasCalendarAccess, bool HasFeed);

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
    Func<bool> claudeAuthFailed,
    Func<CalendarSetup> calendarSetup,
    Func<ToolAccessPolicy> toolAccess)
{
    public const string ClaudeRow = "claude";
    public const string CodexRow = "codex";
    public const string GitRow = "git";
    public const string MicrophoneRow = "microphone";
    public const string SpeechRow = "speech";
    public const string HighAccuracyRow = "speech-high-accuracy";
    public const string CalendarRow = "calendar";
    public const string ToolAccessRow = "tool-access";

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
            Calendar(settings.UseAppleCalendar, calendarSetup()),
            ToolAccess(toolAccess()),
        ];
    }

    private static ReadinessRow ToolAccess(ToolAccessPolicy policy)
    {
        const string Title = "Agent tool access";
        var servers = WindowsToolPolicy.ValidMcpServers(policy.McpServers);
        var folders = WindowsToolPolicy.ValidFolders(policy.Folders).Count;
        var folderText = folders == 1 ? "1 readable folder" : $"{folders} readable folders";
        if (policy.AllowShell)
        {
            return new ReadinessRow(
                ToolAccessRow, Title, ReadinessStatus.Optional, "Shell commands allowed",
                "Briefing and research can run commands without asking. Turn this off under General > Assistant unless you need it.");
        }
        return servers.Count > 0
            ? new ReadinessRow(
                ToolAccessRow, Title, ReadinessStatus.Optional, $"MCP: {string.Join(", ", servers)}",
                $"Every tool of these servers runs without asking. No shell; {folderText} (Claude).")
            : new ReadinessRow(
                ToolAccessRow, Title, ReadinessStatus.Ready, "Restricted",
                $"No shell or MCP servers; {folderText} (Claude). Change under General > Assistant.");
    }

    private static ReadinessRow Calendar(bool enabled, CalendarSetup setup)
    {
        static ReadinessRow Row(ReadinessStatus status, string summary, string hint, ReadinessFix fix = ReadinessFix.None) =>
            new(CalendarRow, "Calendar and account", status, summary, hint, fix);

        if (!enabled)
        {
            return Row(ReadinessStatus.Optional, "Turned off", "Turn on Calendar context under General to name calls and brief you on attendees.");
        }
        if (setup.HasCalendarAccess)
        {
            return Row(ReadinessStatus.Ready, "Google Calendar connected", "Meetings and attendees are read for pre-call briefs.");
        }
        // A working address stands in; a broken sign-in still deserves a mention.
        if (setup.State == AccountState.NeedsReconnect)
        {
            return Row(
                ReadinessStatus.NeedsAttention, "Reconnect Google",
                setup.HasFeed
                    ? "Access was revoked or expired. The calendar address is used meanwhile."
                    : "Access was revoked or expired. Calls work without calendar context.",
                setup.SignInConfigured ? ReadinessFix.ReconnectGoogle : ReadinessFix.None);
        }
        if (setup.HasFeed)
        {
            return Row(ReadinessStatus.Ready, "Calendar address", "Events are read from your calendar address.");
        }
        if (setup.State == AccountState.SignedIn)
        {
            return Row(ReadinessStatus.Optional, "Calendar not allowed", "Allow read-only access to your events.", ReadinessFix.ConnectCalendar);
        }
        return setup.SignInConfigured
            ? Row(ReadinessStatus.Optional, "Not signed in", "Optional: names the call and briefs you on attendees.", ReadinessFix.SignInGoogle)
            : Row(ReadinessStatus.Optional, "Not set up", "Google sign-in is not set up in this build. A calendar address works without it.");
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
