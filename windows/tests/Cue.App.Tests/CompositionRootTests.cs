using System.IO;
using Cue.App.Banners;
using Cue.App.Composition;
using Cue.App.Hud;
using Cue.App.Readiness;
using Cue.App.Services;
using Cue.App.Settings;
using Cue.App.Updates;
using Cue.Core.Accounts;
using Cue.Core.Agents;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Audio;
using Cue.Core.Calendar;
using Cue.Core.Logging;
using Cue.Core.Models;
using Cue.Core.Platform;
using Cue.Core.Transcription;
using Cue.Core.Updates;
using Cue.Speech.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Cue.App.Tests;

public sealed class CompositionRootTests
{
    [Fact]
    public async Task ServiceContainerBuildsAndResolvesCoreSingletonsWithIsolatedDataRoot()
    {
        var root = Directory.CreateTempSubdirectory("cue-di-").FullName;
        var originalAppData = CuePaths.AppData;
        var originalLocalAppData = CuePaths.LocalAppData;
        var originalDocuments = CuePaths.Documents;
        ServiceProvider? provider = null;
        try
        {
            CuePaths.AppData = () => Path.Combine(root, "Roaming");
            CuePaths.LocalAppData = () => Path.Combine(root, "Local");
            CuePaths.Documents = () => Path.Combine(root, "Documents");

            var log = new CueLogger(Path.Combine(root, "logs"));
            var services = new ServiceCollection()
                .AddCue(log)
                .AddCueUpdates([])
                .AddCueHud(log);
            services.AddSingleton<SettingsViewModel>();
            services.AddSingleton(p => new CallController(
                p.GetRequiredService<SettingsStore>(),
                p.GetRequiredService<CallOrchestrator>(),
                p.GetRequiredService<CallDetector>(),
                p.GetRequiredService<INotifier>(),
                log,
                SynchronizationContext.Current!));

            provider = services.BuildServiceProvider();
            Sta.Run(() =>
            {
                Assert.NotNull(provider.GetRequiredService<SettingsStore>());
                Assert.NotNull(provider.GetRequiredService<WindowsSettingsStore>());
                Assert.NotNull(provider.GetRequiredService<CliHost>());
                Assert.NotNull(provider.GetRequiredService<CliEnvironment>());
                Assert.NotNull(provider.GetRequiredService<ClaudeAuthState>());
                Assert.NotNull(provider.GetRequiredService<IAgentRuntime>());
                Assert.NotNull(provider.GetRequiredService<ModelManager>());
                Assert.NotNull(provider.GetRequiredService<ITranscriptionEngine>());
                Assert.NotNull(provider.GetRequiredService<IDualAudioCapture>());
                Assert.NotNull(provider.GetRequiredService<ICalendarAccount>());
                Assert.NotNull(provider.GetRequiredService<ICalendarProvider>());
                Assert.NotNull(provider.GetRequiredService<CallOrchestrator>());
                Assert.NotNull(provider.GetRequiredService<ReadinessService>());
                Assert.NotNull(provider.GetRequiredService<IUpdateInstaller>());
                Assert.NotNull(provider.GetRequiredService<ReleaseUpdater>());
                Assert.NotNull(provider.GetRequiredService<UpdateViewModel>());
                Assert.NotNull(provider.GetRequiredService<AccountViewModel>());
                Assert.NotNull(provider.GetRequiredService<SettingsViewModel>());
                Assert.NotNull(provider.GetRequiredService<StealthStatus>());
                Assert.NotNull(provider.GetRequiredService<BannerController>());
                Assert.NotNull(provider.GetRequiredService<INotifier>());
                Assert.NotNull(provider.GetRequiredService<CallController>());
                Assert.NotNull(provider.GetRequiredService<HudCoordinator>());

                // Dispose WPF-bound singletons on the STA thread before async provider teardown.
                provider.GetRequiredService<HudCoordinator>().Dispose();
                provider.GetRequiredService<BannerController>().Dispose();
                provider.GetRequiredService<CallController>().Dispose();
                provider.GetRequiredService<SettingsViewModel>().Dispose();
                provider.GetRequiredService<CallOrchestrator>().Dispose();
            });
            log.Flush();
        }
        finally
        {
            if (provider is not null)
            {
                await provider.DisposeAsync();
            }
            CuePaths.AppData = originalAppData;
            CuePaths.LocalAppData = originalLocalAppData;
            CuePaths.Documents = originalDocuments;
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
