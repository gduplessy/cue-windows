// Windows: headless driver for a full CallOrchestrator session (plan 019). No upstream counterpart.
using System.Diagnostics;
using System.Globalization;
using Cue.Core.Agents;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Logging;
using Cue.Core.Models;
using Cue.Harness;
using Cue.Platform.Windows.Processes;

HarnessOptions options;
IReadOnlyList<ScriptLine> script;
try
{
    options = HarnessOptions.Parse(args);
    script = HarnessOptions.ReadScript(options.TranscriptPath);
}
catch (Exception error) when (error is ArgumentException or FormatException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(error.Message);
    Console.Error.WriteLine(HarnessOptions.Usage);
    return 2;
}

Console.CancelKeyPress += (_, _) => ManagedProcessRegistry.Shared.TerminateAll();
using var loop = new ConsoleLoop();
try
{
    return loop.Run(() => RunAsync(options, script, loop));
}
finally
{
    ManagedProcessRegistry.Shared.TerminateAll();
}

static async Task<int> RunAsync(HarnessOptions options, IReadOnlyList<ScriptLine> script, SynchronizationContext loop)
{
    // Everything the run writes stays under --out; the user's settings, vault and logs are never touched.
    var vault = Directory.CreateDirectory(Path.Combine(options.OutDirectory, "vault")).FullName;
    var work = Directory.CreateDirectory(Path.Combine(options.OutDirectory, "work")).FullName;
    var logger = new CueLogger(Path.Combine(options.OutDirectory, "logs"));

    var settingsStore = new SettingsStore(new InMemorySettingsStorage());
    var settings = settingsStore.Settings;
    settings.BackendChoice = options.Backend;
    settings.ClaudeFastModel = options.Model;
    settings.ClaudeDeepModel = options.Model;
    settings.ExportDirectory = options.OutDirectory;
    settings.MemoryDirectory = vault;
    settings.WorkingDirectory = work;
    settings.UseAppleCalendar = false;
    settings.UseOnDeviceExtractor = false;
    settings.AllowWebSearch = false;
    settings.AutoEndCalls = false;
    settings.UserDisplayName = "Alex";
    settings.UserContext = "Founder of Fabrikam Health, a fictional clinical analytics company.";
    settings.LogLLMPrompts = options.Trace;
    logger.SetLLMTraceEnabled(options.Trace);
    settingsStore.Settings = settings;

    IAgentRuntime? runtime = null;
    Func<AgentRole, AppSettings, IAgentBackend>? backendFactory = null;
    if (options.RealCli)
    {
        var toolPolicy = new ToolAccessPolicy
        {
            Folders = options.AllowedFolders,
            McpServers = options.AllowedMcpServers,
            AllowShell = options.AllowShell,
        };
        runtime = new CliAgentRuntime(new CliHost(new JobObjectProcessLauncher(), new WindowsCliLocator())
        {
            Logger = logger,
            ToolAccess = () => toolPolicy,
        });
        if (!options.AllowTools)
        {
            runtime = new NoToolsRuntime(runtime);
        }
    }
    else
    {
        var stub = new StubBackend();
        backendFactory = (_, _) => stub;
    }

    using var orchestrator = new CallOrchestrator(
        settingsStore,
        new ReplayTranscriptionEngine(),
        new SilentAudioCapture(),
        loop,
        backendFactory: backendFactory,
        agentRuntime: runtime,
        logger: logger);

    var clock = Stopwatch.StartNew();
    var seenCards = new Dictionary<Guid, int>();
    var seenWorkers = new Dictionary<Guid, WorkerState>();
    var dossierShown = false;

    void Print(string kind, string text) =>
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{clock.Elapsed.TotalSeconds,7:0.0}s  {kind,-7} {text}"));

    orchestrator.PropertyChanged += (_, change) =>
    {
        switch (change.PropertyName)
        {
            case nameof(CallOrchestrator.Tips):
                foreach (var tip in orchestrator.Tips.Where(t => !t.IsUpdating))
                {
                    if (!seenCards.TryGetValue(tip.Id, out var revision) || revision != tip.Revision)
                    {
                        seenCards[tip.Id] = tip.Revision;
                        Print("tip", $"[{tip.Kind.RawValue}] {tip.Title} (r{tip.Revision}): {string.Join(" | ", tip.Bullets)}");
                    }
                }
                break;
            case nameof(CallOrchestrator.Workers):
                // A lookup that finds nothing is removed from the list rather than marked finished.
                foreach (var gone in seenWorkers.Where(w => w.Value == WorkerState.Running && orchestrator.Workers.All(x => x.Id != w.Key)).ToArray())
                {
                    seenWorkers[gone.Key] = WorkerState.Completed;
                    Print("worker", "finished with no result");
                }
                foreach (var worker in orchestrator.Workers)
                {
                    if (!seenWorkers.TryGetValue(worker.Id, out var state) || state != worker.State)
                    {
                        seenWorkers[worker.Id] = worker.State;
                        Print("worker", $"{worker.State}: {worker.Query} {worker.Summary}");
                    }
                }
                break;
            case nameof(CallOrchestrator.Dossier):
                if (orchestrator.Dossier is { } dossier && !dossierShown)
                {
                    dossierShown = true;
                    Print("brief", $"{dossier.MeetingTitle}: {dossier.Summary}");
                }
                break;
            case nameof(CallOrchestrator.ErrorMessage):
                if (orchestrator.ErrorMessage is { } message)
                {
                    Print("error", message);
                }
                break;
        }
    };

    Print("run", $"{(options.RealCli ? options.Backend.ToString() : "stub")} backends, {script.Count} lines at {options.Speed}x");
    await orchestrator.StartSessionAsync("Harness Call", enableAudioCapture: false);
    if (orchestrator.State != CallSessionState.Active)
    {
        Console.Error.WriteLine($"Session did not start: {orchestrator.ErrorMessage}");
        return 1;
    }

    var previous = script[0].At;
    foreach (var line in script)
    {
        var gap = line.At - previous;
        previous = line.At;
        if (gap > TimeSpan.Zero)
        {
            await Task.Delay(gap / options.Speed);
        }
        Print(line.Channel == AudioChannel.LocalMic ? "you" : "remote", line.Text);
        orchestrator.InjectSimulatedUtterance(line.Channel, line.Text);
    }

    // Let the debounced coach turn and any research finish: wait for a quiet stretch, with a ceiling.
    await WaitForQuietAsync(
        () => orchestrator.RunningWorkerCount > 0 || orchestrator.IsCoachingTurnActive
            || orchestrator.IsPreempting || orchestrator.IsBriefingLoading,
        quiet: TimeSpan.FromSeconds(8),
        ceiling: TimeSpan.FromSeconds(options.RealCli ? 150 : 30));

    await orchestrator.StopSessionAndExportAsync();
    await WaitForQuietAsync(
        () => orchestrator.IsUpdatingMemory,
        quiet: TimeSpan.FromSeconds(1),
        ceiling: TimeSpan.FromSeconds(90));
    logger.Flush();

    if (orchestrator.LastReport is not { } report || !File.Exists(report.MarkdownPath))
    {
        Console.Error.WriteLine($"No export was written: {orchestrator.ErrorMessage}");
        return 1;
    }

    Print("done", $"{seenCards.Count} cards, {seenWorkers.Count} research workers, {orchestrator.Transcript.Count} segments");
    Print("memory", orchestrator.LastMemoryStatusMessage ?? "(no memory status)");
    Print("export", report.MarkdownPath);
    Print("logs", Path.Combine(options.OutDirectory, "logs"));
    return 0;
}

static async Task WaitForQuietAsync(Func<bool> busy, TimeSpan quiet, TimeSpan ceiling)
{
    var total = Stopwatch.StartNew();
    var idle = Stopwatch.StartNew();
    while (total.Elapsed < ceiling && idle.Elapsed < quiet)
    {
        await Task.Delay(100);
        if (busy())
        {
            idle.Restart();
        }
    }
}
