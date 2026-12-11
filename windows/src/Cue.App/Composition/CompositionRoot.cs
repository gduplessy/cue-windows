// Windows-only (plan 021): the single place that wires the concrete platform types.

using Cue.App.Banners;
using Cue.App.Hud;
using Cue.App.Readiness;
using Cue.App.Services;
using Cue.App.Settings;
using Cue.Core.Accounts;
using Cue.Core.Agents;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Audio;
using Cue.Core.Calendar;
using Cue.Core.Logging;
using Cue.Core.Models;
using Cue.Core.Transcription;
using Cue.Platform.Windows.Audio;
using Cue.Platform.Windows.Calendar;
using Cue.Platform.Windows.Detection;
using Cue.Platform.Windows.Google;
using Cue.Platform.Windows.Processes;
using Cue.Platform.Windows.Security;
using Cue.Platform.Windows.Startup;
using Cue.Speech;
using Cue.Speech.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Cue.App.Composition;

public static class CompositionRoot
{
    /// <summary>
    /// Registers every service. Resolve <see cref="CallOrchestrator"/> on the UI thread: it captures the
    /// current <see cref="SynchronizationContext"/>.
    /// </summary>
    public static IServiceCollection AddCue(this IServiceCollection services, CueLogger log)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(log);

        services.AddSingleton(log);
        services.AddSingleton(_ => WindowsSettingsStore.CreateDefault(log));
        services.AddSingleton(p =>
        {
            var settings = new SettingsStore(FileSettingsStorage.CreateDefault(), log);
            LegacyFolderMigration.MigrateIfNeeded(settings, p.GetRequiredService<WindowsSettingsStore>(), log);
            return settings;
        });
        services.AddSingleton(_ => new StartupRegistration(Environment.ProcessPath!));

        services.AddSingleton<IProcessLauncher>(_ => new JobObjectProcessLauncher());
        services.AddSingleton<ICliLocator>(_ => new WindowsCliLocator());
        services.AddSingleton(p => new CliHost(
            p.GetRequiredService<IProcessLauncher>(),
            p.GetRequiredService<ICliLocator>())
        {
            Logger = log,
            ToolAccess = () => p.GetRequiredService<WindowsSettingsStore>().Current.ToolAccess(),
        });
        services.AddSingleton<ICliProbe>(p => new WindowsCliProbe(p.GetRequiredService<CliHost>()));
        services.AddSingleton(p => new CliEnvironment(p.GetRequiredService<ICliLocator>()));
        services.AddSingleton<ClaudeAuthState>();
        services.AddSingleton<IAgentRuntime>(p => new AuthWatchingAgentRuntime(
            new CliAgentRuntime(p.GetRequiredService<CliHost>()),
            p.GetRequiredService<ClaudeAuthState>()));

        services.AddSingleton(p => new ModelManager(
            p.GetRequiredService<WindowsSettingsStore>().Current.ResolvedModelsRoot(),
            log: log));
        services.AddSingleton(p =>
        {
            var windows = p.GetRequiredService<WindowsSettingsStore>().Current;
            var options = new SpeechOptions { Mode = windows.TranscriptionMode, ModelsRoot = windows.ResolvedModelsRoot() };
            return new SherpaTranscriptionEngine(
                options,
                p.GetRequiredService<ModelManager>(),
                log,
                modeProvider: () => p.GetRequiredService<WindowsSettingsStore>().Current.TranscriptionMode);
        });
        services.AddSingleton<ITranscriptionEngine>(p => p.GetRequiredService<SherpaTranscriptionEngine>());

        services.AddSingleton<IDualAudioCapture>(_ => new WindowsDualAudioCapture(log));
        services.AddSingleton(_ => new WindowsAudioProcessInspector(log));
        services.AddSingleton(_ => new WindowsSystemEvents(log));
        services.AddSingleton(p => new CallDetector(
            p.GetRequiredService<WindowsAudioProcessInspector>(),
            systemEvents: p.GetRequiredService<WindowsSystemEvents>(),
            log: log));
        services.AddSingleton(p =>
        {
            var inspector = p.GetRequiredService<WindowsAudioProcessInspector>();
            return new CallEndMonitor(
                wakeOSAbsentChecker: (key, dedicated) =>
                    CallEndMonitor.DefaultWakeOSAbsentCheck(inspector.CaptureSnapshot().Processes, key, dedicated),
                log: log);
        });

        services.AddCueCalendar(log);
        services.AddSingleton(p => new CallOrchestrator(
            p.GetRequiredService<SettingsStore>(),
            p.GetRequiredService<ITranscriptionEngine>(),
            p.GetRequiredService<IDualAudioCapture>(),
            SynchronizationContext.Current!,
            p.GetRequiredService<CallEndMonitor>(),
            backendFactory: null,
            agentRuntime: p.GetRequiredService<IAgentRuntime>(),
            questionExtractor: null,
            calendarProvider: p.GetRequiredService<ICalendarProvider>(),
            logger: log,
            toolAccessProvider: () => p.GetRequiredService<WindowsSettingsStore>().Current.ToolAccess()));

        services.AddSingleton(p => new ReadinessService(
            p.GetRequiredService<CliEnvironment>(),
            p.GetRequiredService<ICliProbe>(),
            MicrophonePrivacy.IsDenied,
            p.GetRequiredService<ModelManager>().GetStatus,
            () => p.GetRequiredService<ClaudeAuthState>().Failed,
            () =>
            {
                var account = p.GetRequiredService<ICalendarAccount>();
                return new CalendarSetup(
                    account.IsConfigured,
                    account.CurrentAccount.State,
                    account.HasCalendarAccess,
                    p.GetRequiredService<IcsFeed>().Address is not null);
            },
            () => p.GetRequiredService<WindowsSettingsStore>().Current.ToolAccess()));

        return services;
    }

    /// <summary>Sign in with Google and the calendar sources (plan 023).</summary>
    private static void AddCueCalendar(this IServiceCollection services, CueLogger log)
    {
        services.AddSingleton(_ => new DpapiDataStore(DpapiDataStore.DefaultFolder));
        services.AddSingleton(p => new GoogleAccountProvider(
            GoogleOAuthConfig.LoadDefault(log),
            p.GetRequiredService<DpapiDataStore>(),
            new GoogleAccountOptions { OpenBrowser = page => ShellOpener.OpenAddress(page.AbsoluteUri) },
            log));
        services.AddSingleton<ICalendarAccount>(p => p.GetRequiredService<GoogleAccountProvider>());
        services.AddSingleton<IAccountProvider>(p => p.GetRequiredService<GoogleAccountProvider>());
        services.AddSingleton(p => new IcsFeed(p.GetRequiredService<DpapiDataStore>()));
        services.AddSingleton(p => new GoogleCalendarProvider(p.GetRequiredService<GoogleAccountProvider>(), log));
        services.AddSingleton(p => new IcsCalendarProvider(
            p.GetRequiredService<IcsFeed>(),
            () => p.GetRequiredService<GoogleAccountProvider>().CurrentAccount.Email,
            log));
        services.AddSingleton<ICalendarProvider>(p => new SelectedCalendarProvider(
            p.GetRequiredService<ICalendarAccount>(),
            p.GetRequiredService<GoogleCalendarProvider>(),
            p.GetRequiredService<IcsFeed>(),
            p.GetRequiredService<IcsCalendarProvider>()));
        // Resolved on the UI thread, which it posts account events to.
        services.AddSingleton(p => new AccountViewModel(
            p.GetRequiredService<ICalendarAccount>(),
            p.GetRequiredService<IcsFeed>(),
            p.GetRequiredService<SettingsStore>(),
            log,
            SynchronizationContext.Current!));
    }

    /// <summary>The HUD and the banners (plan 022).</summary>
    internal static IServiceCollection AddCueHud(this IServiceCollection services, CueLogger log)
    {
        services.AddSingleton<IAudioOutputRouteMonitor>(_ => new WindowsAudioOutputRouteMonitor(log));
        services.AddSingleton<StealthStatus>();
        services.AddSingleton(p => new StealthContext(
            () => p.GetRequiredService<SettingsStore>().Settings.StealthModeEnabled,
            p.GetRequiredService<StealthStatus>(),
            log));
        services.AddSingleton<BannerController>();
        services.AddSingleton<INotifier>(p => p.GetRequiredService<BannerController>());
        services.AddSingleton<HudCoordinator>();
        return services;
    }
}
