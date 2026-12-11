using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Cue.App.Readiness;
using Cue.App.Settings;
using Cue.App.Updates;
using Cue.Core.Accounts;
using Cue.Core.Agents;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Models;
using Cue.Core.Updates;
using Cue.Platform.Windows.Calendar;
using Cue.Platform.Windows.Google;
using Cue.Platform.Windows.Startup;
using Cue.Speech;
using Cue.Speech.Models;

namespace Cue.App.Tests;

public sealed class SettingsViewModelTests : IDisposable
{
    private static readonly byte[] ModelPayload = Encoding.UTF8.GetBytes("cue-model-test");
    private static readonly string ModelHash = Convert.ToHexStringLower(SHA256.HashData(ModelPayload));

    private readonly HudSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    [Fact]
    public async Task HighAccuracyDownloadWithoutZipformerDoesNotReportDownloadFailed()
    {
        using var fixture = CreateFixture();

        await fixture.ViewModel.FixAsync(new ReadinessRow(
            ReadinessService.HighAccuracyRow,
            "High-accuracy speech model",
            ReadinessStatus.Optional,
            "Not downloaded",
            "",
            ReadinessFix.DownloadHighAccuracyModel));

        Assert.False(fixture.ViewModel.IsDownloading);
        Assert.Equal(ModelState.Ready, fixture.Models.GetStatus(ModelManifest.ParakeetId).State);
        Assert.Equal(ModelState.Ready, fixture.Models.GetStatus(ModelManifest.SileroVadId).State);
        Assert.DoesNotContain("Download failed", fixture.ViewModel.DownloadMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("default speech model", fixture.ViewModel.DownloadMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HighAccuracyDownloadWithRestartNeededReportsRestartMessage()
    {
        using var fixture = CreateFixture();
        fixture.ViewModel.HighAccuracy = true;
        Assert.True(fixture.ViewModel.RestartNeeded);

        await fixture.ViewModel.FixAsync(new ReadinessRow(
            ReadinessService.HighAccuracyRow,
            "High-accuracy speech model",
            ReadinessStatus.NeedsAttention,
            "Not downloaded",
            "",
            ReadinessFix.DownloadHighAccuracyModel));

        Assert.False(fixture.ViewModel.IsDownloading);
        Assert.Equal("Downloaded. Restart Cue to use the new transcription settings.", fixture.ViewModel.DownloadMessage);
    }

    [Fact]
    public void DebouncedSaveDefersDiskWritesAndFlushesCleanly()
    {
        using var fixture = CreateFixture();
        var writesBefore = fixture.Storage.WriteCount;

        fixture.ViewModel.UserDisplayName = "Ada";
        fixture.ViewModel.UserContext = "Founder of Acme";
        fixture.ViewModel.CustomVocabulary = "Acme Corp, Priya Nair, SOC 2";
        fixture.ViewModel.CoachIntervalSeconds = 7;

        Assert.Equal(writesBefore, fixture.Storage.WriteCount);
        Assert.Equal("Ada", fixture.ViewModel.UserDisplayName);
        Assert.Equal($"3/{VocabularyHelper.DefaultLimit}", fixture.ViewModel.VocabularyCount);

        fixture.ViewModel.FlushPendingEdits();

        Assert.Equal(writesBefore + 1, fixture.Storage.WriteCount);
        Assert.Equal("Ada", fixture.Store.Settings.UserDisplayName);
        Assert.Equal("Founder of Acme", fixture.Store.Settings.UserContext);
        Assert.Equal("Acme Corp, Priya Nair, SOC 2", fixture.Store.Settings.CustomVocabulary);
        Assert.Equal(7, fixture.Store.Settings.CoachIntervalSeconds);
    }

    [Fact]
    public async Task ReadinessProbeCancellationSupersedesEarlierRunsAndSkipsProbesOnLocalEdits()
    {
        using var fixture = CreateFixture();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondGate = new TaskCompletionSource<CliProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        fixture.Cli.OnProbeClaude = (_, token) =>
        {
            var index = Interlocked.Increment(ref calls);
            if (index == 1)
            {
                firstStarted.TrySetResult();
                var wait = new TaskCompletionSource<CliProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                token.Register(() =>
                {
                    firstCancelled.TrySetResult();
                    wait.TrySetCanceled(token);
                });
                return wait.Task;
            }
            return secondGate.Task;
        };

        var first = fixture.ViewModel.RefreshReadinessAsync();
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = fixture.ViewModel.RefreshReadinessAsync();
        await firstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        secondGate.SetResult(new CliProbeResult(true, "2.0.0", "ok"));
        await Task.WhenAll(first, second);

        Assert.False(fixture.ViewModel.IsCheckingReadiness);
        Assert.Equal("2.0.0", fixture.ViewModel.Readiness.Single(r => r.Id == ReadinessService.ClaudeRow).Summary);
        Assert.Equal(2, calls);

        // Unrelated non-CLI edits refresh local rows in place without re-running CLI probes.
        fixture.ViewModel.UseCalendar = false;
        fixture.ViewModel.HighAccuracy = true;
        fixture.ViewModel.AgentAllowShell = true;

        Assert.Equal(2, calls);
        Assert.Equal("Turned off", fixture.ViewModel.Readiness.Single(r => r.Id == ReadinessService.CalendarRow).Summary);
        Assert.Equal(ReadinessStatus.NeedsAttention, fixture.ViewModel.Readiness.Single(r => r.Id == ReadinessService.HighAccuracyRow).Status);
        Assert.Equal("Shell commands allowed", fixture.ViewModel.Readiness.Single(r => r.Id == ReadinessService.ToolAccessRow).Summary);
    }

    private Fixture CreateFixture()
    {
        var storage = new CountingSettingsStorage();
        var store = new SettingsStore(storage);
        var windows = new WindowsSettingsStore(Path.Combine(_sandbox.Root, "win-" + Guid.NewGuid().ToString("N")));
        var cli = new FakeCli();
        var httpClient = new HttpClient(new StubModelHandler(ModelPayload));
        var manifest = new ModelDefinition[]
        {
            new(ModelManifest.ZipformerId, [new ModelFile("zip.bin", "https://example.test/zip.bin", ModelPayload.Length, ModelHash)]),
            new(ModelManifest.ParakeetId, [new ModelFile("parakeet.bin", "https://example.test/parakeet.bin", ModelPayload.Length, ModelHash)]),
            new(ModelManifest.SileroVadId, [new ModelFile("vad.bin", "https://example.test/vad.bin", ModelPayload.Length, ModelHash)]),
        };
        var modelsDir = Path.Combine(_sandbox.Root, "models-" + Guid.NewGuid().ToString("N"));
        var models = new ModelManager(modelsDir, httpClient, manifest, _sandbox.Log);
        var engine = new SherpaTranscriptionEngine(new SpeechOptions { ModelsRoot = modelsDir }, models, _sandbox.Log);
        var startup = new StartupRegistration(
            @"C:\Cue\Cue.App.exe",
            @"Software\CueTests\" + Guid.NewGuid().ToString("N"));
        var account = new StubCalendarAccount();
        var feed = new IcsFeed(new DpapiDataStore(Path.Combine(_sandbox.Root, "auth-" + Guid.NewGuid().ToString("N"))));
        var accountVm = new AccountViewModel(account, feed, store, _sandbox.Log, new InlineSyncContext());
        var updater = new ReleaseUpdater("1.0.0", UpdateIdentity.AssetPattern("win-x64"), log: _sandbox.Log);
        var updatesVm = new UpdateViewModel(updater);
        var readiness = new ReadinessService(
            new CliEnvironment(cli),
            cli,
            () => false,
            models.GetStatus,
            () => false,
            () => new CalendarSetup(account.IsConfigured, account.CurrentAccount.State, account.HasCalendarAccess, feed.Address is not null),
            () => windows.Current.ToolAccess());

        CallOrchestrator orchestrator = null!;
        Sta.Run(() => orchestrator = _sandbox.Orchestrator());
        var viewModel = new SettingsViewModel(
            store,
            windows,
            orchestrator,
            startup,
            readiness,
            models,
            engine,
            updatesVm,
            accountVm,
            _sandbox.Log);
        return new Fixture(storage, store, cli, models, engine, httpClient, updater, updatesVm, accountVm, viewModel);
    }

    private sealed class Fixture(
        CountingSettingsStorage storage,
        SettingsStore store,
        FakeCli cli,
        ModelManager models,
        SherpaTranscriptionEngine engine,
        HttpClient httpClient,
        ReleaseUpdater updater,
        UpdateViewModel updatesVm,
        AccountViewModel accountVm,
        SettingsViewModel viewModel) : IDisposable
    {
        public CountingSettingsStorage Storage { get; } = storage;

        public SettingsStore Store { get; } = store;

        public FakeCli Cli { get; } = cli;

        public ModelManager Models { get; } = models;

        public SettingsViewModel ViewModel { get; } = viewModel;

        public void Dispose()
        {
            ViewModel.Dispose();
            updatesVm.Dispose();
            updater.Dispose();
            accountVm.Dispose();
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Models.Dispose();
            httpClient.Dispose();
        }
    }

    private sealed class CountingSettingsStorage : ISettingsStorage
    {
        private byte[]? _data;

        public int WriteCount { get; private set; }

        public bool HasNonDataValue => false;

        public byte[]? Read() => _data;

        public void Write(byte[] data)
        {
            WriteCount++;
            _data = data;
        }

        public void WriteCorruptedBackup(byte[] data)
        {
        }
    }

    private sealed class InlineSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }

    private sealed class FakeCli : ICliLocator, ICliProbe
    {
        public Func<ResolvedCli, CancellationToken, Task<CliProbeResult>>? OnProbeClaude { get; set; }

        public ResolvedCli? Resolve(string name, string overridePath = "") =>
            new(name, default, @"C:\tools\" + name + ".exe");

        public Task<CliProbeResult> ProbeClaudeAsync(ResolvedCli claude, CancellationToken cancellationToken = default) =>
            OnProbeClaude is { } handler
                ? handler(claude, cancellationToken)
                : Task.FromResult(new CliProbeResult(true, "1.0.0", "ok"));

        public Task<CliProbeResult> ProbeCodexAsync(ResolvedCli codex, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CliProbeResult(true, "1.0.0", "ok"));

        public string? FindGitBash(string? configuredPath = null) => @"C:\Git\bin\bash.exe";
    }

    private sealed class StubModelHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            };
            response.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(response);
        }
    }

    private sealed class StubCalendarAccount : ICalendarAccount
    {
        public event Action? StateChanged
        {
            add { }
            remove { }
        }

        public bool IsConfigured => false;

        public AccountInfo CurrentAccount => AccountInfo.SignedOut;

        public bool HasCalendarAccess => false;

        public bool CanListCalendars => false;

        public IReadOnlyList<string> SelectedCalendarIds => [ICalendarAccount.PrimaryCalendarId];

        public Task<SignInResult> SignInAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SignInResult(SignInStatus.NotConfigured));

        public Task<SignInResult> EnsureCalendarScopeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SignInResult(SignInStatus.NotConfigured));

        public Task<SignInResult> EnsureCalendarListScopeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SignInResult(SignInStatus.NotConfigured));

        public Task<IReadOnlyList<CalendarChoice>?> ListCalendarsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CalendarChoice>?>([]);

        public void SetSelectedCalendarIds(IReadOnlyList<string> ids)
        {
        }

        public void CancelSignIn()
        {
        }

        public Task<bool> SignOutAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
}
