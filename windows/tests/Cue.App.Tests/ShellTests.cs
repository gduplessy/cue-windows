using System.IO;
using Cue.App.Services;
using Cue.App.Settings;
using Cue.Core.Agents;
using Cue.Core.Agents.Claude;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Audio;
using Cue.Core.Models;
using Cue.Platform.Windows.Hotkeys;
using Cue.Speech;

namespace Cue.App.Tests;

public sealed class ShellTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("cue-app-").FullName;

    [Fact]
    public void WindowsSettingsPersistAcrossInstances()
    {
        var store = new WindowsSettingsStore(_directory);
        var changes = 0;
        store.Changed += () => changes++;

        store.Update(s => s with
        {
            ShowHudHotkey = "Ctrl+Alt+H",
            TranscriptionMode = TranscriptionMode.HighAccuracy,
            ModelsRoot = _directory,
            FirstRunCompleted = true,
        });
        store.Update(s => s);

        Assert.Equal(1, changes);
        Assert.Equal(store.Current, new WindowsSettingsStore(_directory).Current);
    }

    [Fact]
    public void CorruptWindowsSettingsFallBackToDefaults()
    {
        File.WriteAllText(Path.Combine(_directory, WindowsSettingsStore.FileName), "{ not json");

        var settings = new WindowsSettingsStore(_directory).Current;

        Assert.Equal(new WindowsSettings(), settings);
        Assert.Equal("Ctrl+Shift+E", settings.Hotkeys()[HotkeyAction.EndAndExport]);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("models", null)]
    [InlineData(@"D:\models", @"D:\models")]
    public void OnlyAbsoluteModelRootsAreUsed(string configured, string? expected) =>
        Assert.Equal(expected, new WindowsSettings { ModelsRoot = configured }.ResolvedModelsRoot());

    [Fact]
    public void DefaultHotkeysAllParse() =>
        Assert.All(new WindowsSettings().Hotkeys().Values, text => Assert.True(HotkeyGesture.TryParse(text, out _)));

    [Fact]
    public async Task AuthFailuresAreReportedAndClearedByASuccessfulTurn()
    {
        var state = new ClaudeAuthState();
        var backend = new FakeBackend();
        var watched = new AuthWatchingAgentRuntime(new FakeRuntime(backend), state).CreateClaudeBackend("");
        var request = new AgentRunRequest(default, "p", "s", allowTools: false, workingDirectory: _directory);

        backend.Failure = "Failed to authenticate. API Error: 401";
        await Assert.ThrowsAsync<AgentBackendError.TurnFailed>(() => watched.RunAsync(request, null));
        Assert.True(state.Failed);

        backend.Failure = "Something else went wrong";
        await Assert.ThrowsAsync<AgentBackendError.TurnFailed>(() => watched.RunAsync(request, null));
        Assert.True(state.Failed);

        backend.Failure = null;
        await watched.RunAsync(request, null);
        Assert.False(state.Failed);
        Assert.Same(request, backend.LastRequest);
    }

    [Fact]
    public void KeepsTheFamilyKnownOnlyWhenTheCallMayContinue()
    {
        Assert.Equal("teams", CallController.PreservedCallKey(null, "teams"));
        Assert.Equal("teams", CallController.PreservedCallKey(new CallEndReason.DeepSilence("Teams"), "teams"));
        Assert.Equal("teams", CallController.PreservedCallKey(new CallEndReason.FarewellSilence(null), "teams"));
        Assert.Null(CallController.PreservedCallKey(new CallEndReason.AppTerminated("Teams"), "teams"));
        Assert.Null(CallController.PreservedCallKey(new CallEndReason.SystemSleep(), "teams"));
    }

    [Fact]
    public void PollsAccordingToTheMatchingSetting()
    {
        var settings = new AppSettings() with { AutoDetectCalls = true, AutoEndCalls = false };
        Assert.True(CallController.ShouldPoll(CallSessionState.Idle, settings));
        Assert.False(CallController.ShouldPoll(CallSessionState.Active, settings));
    }

    [Fact]
    public void ExplorerGetsOneQuotedArgument()
    {
        Assert.Equal("\"C:\\a, b\\c\"", ShellOpener.ExplorerArgument(@"C:\a, b\c\"));
        Assert.Throws<ArgumentException>(() => ShellOpener.ExplorerArgument("C:\\a\" /select,x"));
    }

    [Fact]
    public void SummarisesMemoryAndHotkeyState()
    {
        Assert.StartsWith("Vault ready", SettingsViewModel.MemoryStatsSummary(null), StringComparison.Ordinal);
        Assert.Equal("Memory is already clean", SettingsViewModel.CompactionMessage(0, 0, 0));
        Assert.Equal("Compacted 1 file, removed 2 duplicates", SettingsViewModel.CompactionMessage(1, 0, 2));
        Assert.Contains(
            "in use",
            SettingsViewModel.DescribeHotkey(new HotkeyStatus(HotkeyAction.ShowHud, "Ctrl+H", HotkeyState.Conflict)),
            StringComparison.Ordinal);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class FakeBackend : IAgentBackend
    {
        public string? Failure { get; set; }

        public AgentRunRequest? LastRequest { get; private set; }

        public string Name => "fake";

        public Task<AgentRunResponse> RunAsync(
            AgentRunRequest request,
            Action<string>? onStatus,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Failure is { } text
                ? Task.FromException<AgentRunResponse>(new AgentBackendError.TurnFailed(text))
                : Task.FromResult(new AgentRunResponse("ok", Name));
        }
    }

    private sealed class FakeRuntime(IAgentBackend backend) : IAgentRuntime
    {
        public IAgentBackend CreateClaudeBackend(string cliPathOverride) => backend;

        public IAgentBackend CreateCodexBackend(string cliPathOverride) => backend;

        public ClaudePersistentSession? CreatePersistentSession(PersistentSessionSpec spec) => null;
    }
}
