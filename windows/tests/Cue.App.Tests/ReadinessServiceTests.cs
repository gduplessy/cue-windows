using Cue.App.Readiness;
using Cue.Core.Agents;
using Cue.Core.Models;
using Cue.Speech;
using Cue.Speech.Models;

namespace Cue.App.Tests;

public sealed class ReadinessServiceTests
{
    private readonly FakeCli _cli = new();
    private bool _microphoneDenied;
    private bool _authFailed;
    private ModelState _models = ModelState.Ready;

    [Fact]
    public async Task MissingClaudeShowsNotFoundWithAHintThenRecovers()
    {
        _cli.Installed.Remove("claude");
        var row = await Row(ReadinessService.ClaudeRow);
        Assert.Equal((ReadinessStatus.NeedsAttention, "Not found", ReadinessFix.InstallClaude), (row.Status, row.Summary, row.Fix));
        Assert.Contains("Re-check", row.Hint, StringComparison.Ordinal);

        _cli.Installed.Add("claude");
        row = await Row(ReadinessService.ClaudeRow);
        Assert.Equal((ReadinessStatus.Ready, "9.9.9"), (row.Status, row.Summary));
    }

    [Fact]
    public async Task ReportsAFailedLogin()
    {
        _authFailed = true;
        var row = await Row(ReadinessService.ClaudeRow);
        Assert.Equal("Not signed in", row.Summary);
        Assert.Contains("/login", row.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnsupportedClaudeShowsTheRequirement()
    {
        _cli.Supported = false;
        var row = await Row(ReadinessService.ClaudeRow);
        Assert.Equal((ReadinessStatus.NeedsAttention, "detail"), (row.Status, row.Summary));
    }

    [Theory]
    [InlineData(AgentBackendChoice.ClaudeOnly, ReadinessStatus.Optional)]
    [InlineData(AgentBackendChoice.CodexOnly, ReadinessStatus.NeedsAttention)]
    public async Task CodexIsRequiredOnlyWhenChosen(AgentBackendChoice backend, ReadinessStatus expected)
    {
        _cli.Installed.Remove("codex");
        var settings = new AppSettings() with { BackendChoice = backend };
        Assert.Equal(expected, (await Row(ReadinessService.CodexRow, settings)).Status);
    }

    [Fact]
    public async Task GitIsNeverABlocker()
    {
        _cli.GitBash = null;
        Assert.Equal(ReadinessStatus.Optional, (await Row(ReadinessService.GitRow)).Status);
    }

    [Fact]
    public async Task BlockedMicrophoneOffersPrivacySettings()
    {
        _microphoneDenied = true;
        var row = await Row(ReadinessService.MicrophoneRow);
        Assert.Equal((ReadinessStatus.NeedsAttention, ReadinessFix.MicrophonePrivacy), (row.Status, row.Fix));
    }

    [Fact]
    public async Task HighAccuracyModelIsOptionalUntilSelected()
    {
        _models = ModelState.NotInstalled;
        Assert.Equal(ReadinessStatus.NeedsAttention, (await Row(ReadinessService.SpeechRow)).Status);
        Assert.Equal(ReadinessStatus.Optional, (await Row(ReadinessService.HighAccuracyRow)).Status);

        var selected = await Row(ReadinessService.HighAccuracyRow, mode: TranscriptionMode.HighAccuracy);
        Assert.Equal((ReadinessStatus.NeedsAttention, ReadinessFix.DownloadHighAccuracyModel), (selected.Status, selected.Fix));
    }

    private async Task<ReadinessRow> Row(
        string id,
        AppSettings? settings = null,
        TranscriptionMode mode = TranscriptionMode.Default)
    {
        var service = new ReadinessService(
            new CliEnvironment(_cli),
            _cli,
            () => _microphoneDenied,
            _ => new ModelStatus(_models),
            () => _authFailed);
        var rows = await service.EvaluateAsync(settings ?? new AppSettings(), mode);
        return rows.Single(r => r.Id == id);
    }

    private sealed class FakeCli : ICliLocator, ICliProbe
    {
        public HashSet<string> Installed { get; } = ["claude", "codex"];

        public bool Supported { get; set; } = true;

        public string? GitBash { get; set; } = @"C:\Git\bin\bash.exe";

        public ResolvedCli? Resolve(string name, string overridePath = "") =>
            Installed.Contains(name) ? new ResolvedCli(name, default, @"C:\tools\" + name + ".exe") : null;

        public Task<CliProbeResult> ProbeClaudeAsync(ResolvedCli claude, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CliProbeResult(Supported, "9.9.9", "detail"));

        public Task<CliProbeResult> ProbeCodexAsync(ResolvedCli codex, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CliProbeResult(Supported, "1.0.0", "detail"));

        public string? FindGitBash(string? configuredPath = null) => GitBash;
    }
}
