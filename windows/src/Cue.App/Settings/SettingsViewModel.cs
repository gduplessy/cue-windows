// Ported from macos/Sources/CueApp/SettingsView.swift @ upstream 3c93cab (bindings, memory actions, status text).
// Windows adds startup, hotkeys, transcription mode, models folder and System Readiness.

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Cue.App.Readiness;
using Cue.App.Services;
using Cue.App.Updates;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Logging;
using Cue.Core.Memory;
using Cue.Core.Models;
using Cue.Platform.Windows.Hotkeys;
using Cue.Platform.Windows.Security;
using Cue.Platform.Windows.Startup;
using Cue.Speech;
using Cue.Speech.Models;

namespace Cue.App.Settings;

/// <summary>One instance for the app's lifetime, so a download survives closing the window. UI thread only.</summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly SettingsStore _store;
    private readonly WindowsSettingsStore _windows;
    private readonly CallOrchestrator _orchestrator;
    private readonly StartupRegistration _startup;
    private readonly ReadinessService _readiness;
    private readonly ModelManager _models;
    private readonly SherpaTranscriptionEngine _engine;
    private readonly CueLogger _log;
    private readonly WindowsSettings _launchSettings;
    private readonly CancellationTokenSource _downloads = new();
    private int _readinessGeneration;
    private IReadOnlyList<HotkeyStatus> _hotkeyStatuses = [];

    public SettingsViewModel(
        SettingsStore store,
        WindowsSettingsStore windows,
        CallOrchestrator orchestrator,
        StartupRegistration startup,
        ReadinessService readiness,
        ModelManager models,
        SherpaTranscriptionEngine engine,
        UpdateViewModel updates,
        AccountViewModel account,
        CueLogger log)
    {
        Updates = updates;
        Account = account;
        account.Changed += OnAccountChanged;
        _store = store;
        _windows = windows;
        _orchestrator = orchestrator;
        _startup = startup;
        _readiness = readiness;
        _models = models;
        _engine = engine;
        _log = log;
        _launchSettings = windows.Current;
        _store.PropertyChanged += OnStoreChanged;
        _windows.Changed += RefreshAll;
        _orchestrator.PropertyChanged += OnOrchestratorChanged;
    }

    private AppSettings S => _store.Settings;

    private WindowsSettings W => _windows.Current;

    // MARK: - Assistant

    public int BackendIndex
    {
        get => (int)S.BackendChoice;
        set
        {
            Update(s => s with { BackendChoice = (AgentBackendChoice)value });
            _ = RefreshReadinessAsync();
        }
    }

    // MARK: - Agent tool access (Windows, plan 026)

    public string AgentFolders { get => W.AgentFolders; set => _windows.Update(w => w with { AgentFolders = value }); }

    public string AgentMcpServers
    {
        get => W.AgentMcpServers;
        set
        {
            _windows.Update(w => w with { AgentMcpServers = value });
            _ = RefreshReadinessAsync();
        }
    }

    public bool AgentAllowShell
    {
        get => W.AgentAllowShell;
        set
        {
            _windows.Update(w => w with { AgentAllowShell = value });
            _ = RefreshReadinessAsync();
        }
    }

    public void AddAgentFolder(string folder)
    {
        var folders = W.ToolAccess().Folders;
        if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase))
        {
            AgentFolders = string.Join(Environment.NewLine, folders.Append(folder));
            _ = RefreshReadinessAsync();
        }
    }

    // MARK: - During calls

    public bool AutoDetectCalls { get => S.AutoDetectCalls; set => Update(s => s with { AutoDetectCalls = value }); }

    public bool AutoEndCalls { get => S.AutoEndCalls; set => Update(s => s with { AutoEndCalls = value }); }

    public bool StealthModeEnabled { get => S.StealthModeEnabled; set => Update(s => s with { StealthModeEnabled = value }); }

    public bool AllowWebSearch { get => S.AllowWebSearch; set => Update(s => s with { AllowWebSearch = value }); }

    // MARK: - Account and calendar

    public AccountViewModel Account { get; }

    public bool UseCalendar
    {
        get => S.UseAppleCalendar;
        set
        {
            Update(s => s with { UseAppleCalendar = value });
            if (value)
            {
                Account.OnCalendarContextEnabled();
            }
            _ = RefreshReadinessAsync();
        }
    }

    // MARK: - Notes and identity

    public string UserDisplayName { get => S.UserDisplayName; set => Update(s => s with { UserDisplayName = value }); }

    public string UserContext { get => S.UserContext; set => Update(s => s with { UserContext = value }); }

    public string ExportDirectory { get => S.ExportDirectory; set => Update(s => s with { ExportDirectory = value }); }

    // MARK: - Memory

    public bool MemoryEnabled
    {
        get => S.MemoryEnabled;
        set
        {
            Update(s => s with { MemoryEnabled = value });
            if (value)
            {
                _ = RefreshMemoryStatsAsync();
            }
        }
    }

    public bool AutoUpdateMemory { get => S.AutoUpdateMemory; set => Update(s => s with { AutoUpdateMemory = value }); }

    public string MemoryDirectory
    {
        get => S.MemoryDirectory;
        set
        {
            Update(s => s with { MemoryDirectory = value });
            MemoryMessage = "";
            _ = RefreshMemoryStatsAsync();
        }
    }

    [ObservableProperty]
    public partial string MemorySummary { get; private set; } = MemoryStatsSummary(null);

    [ObservableProperty]
    public partial string MemoryMessage { get; private set; } = "";

    // MARK: - Vocabulary

    public string CustomVocabulary { get => S.CustomVocabulary; set => Update(s => s with { CustomVocabulary = value }); }

    public string VocabularyCount
    {
        get
        {
            var count = S.ParsedVocabularyTerms().Count;
            return count == 0 ? "" : string.Create(CultureInfo.CurrentCulture, $"{count}/{VocabularyHelper.DefaultLimit}");
        }
    }

    // MARK: - Advanced

    public string WorkingDirectory { get => S.WorkingDirectory; set => Update(s => s with { WorkingDirectory = value }); }

    public bool LogLLMPrompts { get => S.LogLLMPrompts; set => Update(s => s with { LogLLMPrompts = value }); }

    public string ClaudeFastModel { get => S.ClaudeFastModel; set => Update(s => s with { ClaudeFastModel = value }); }

    public string ClaudeDeepModel { get => S.ClaudeDeepModel; set => Update(s => s with { ClaudeDeepModel = value }); }

    public string CodexModel { get => S.CodexModel; set => Update(s => s with { CodexModel = value }); }

    public double CoachIntervalSeconds { get => S.CoachIntervalSeconds; set => Update(s => s with { CoachIntervalSeconds = value }); }

    public double PreemptIntervalSeconds { get => S.PreemptIntervalSeconds; set => Update(s => s with { PreemptIntervalSeconds = value }); }

    public int MaxConcurrentWorkers { get => S.MaxConcurrentWorkers; set => Update(s => s with { MaxConcurrentWorkers = value }); }

    public int MemoryCompactionIntervalCalls
    {
        get => S.MemoryCompactionIntervalCalls;
        set => Update(s => s with { MemoryCompactionIntervalCalls = value });
    }

    public string ClaudeCLIPath { get => S.ClaudeCLIPath; set => Update(s => s with { ClaudeCLIPath = value }); }

    public string CodexCLIPath { get => S.CodexCLIPath; set => Update(s => s with { CodexCLIPath = value }); }

    // MARK: - Prompts

    public string ResearchInstructions { get => S.ResearchInstructions; set => Update(s => s with { ResearchInstructions = value }); }

    public string PostCallSyncPrompt { get => S.PostCallSyncPrompt; set => Update(s => s with { PostCallSyncPrompt = value }); }

    // MARK: - Updates

    public static string VersionText => "Cue v" + UpdateIdentity.Version;

    public UpdateViewModel Updates { get; }

    public bool AutoCheckForUpdates { get => S.AutoCheckForUpdates; set => Update(s => s with { AutoCheckForUpdates = value }); }

    // MARK: - Windows

    public bool StartWithWindows
    {
        get
        {
            try
            {
                return _startup.IsEnabled;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
            {
                return false;
            }
        }
        set => SetStartWithWindows(value);
    }

    public bool ShowFirstRunPrompt => !W.FirstRunCompleted;

    public string ShowHudHotkey { get => W.ShowHudHotkey; set => _windows.Update(w => w with { ShowHudHotkey = value.Trim() }); }

    public string StartSessionHotkey { get => W.StartSessionHotkey; set => _windows.Update(w => w with { StartSessionHotkey = value.Trim() }); }

    public string ClearHudHotkey { get => W.ClearHudHotkey; set => _windows.Update(w => w with { ClearHudHotkey = value.Trim() }); }

    public string EndAndExportHotkey { get => W.EndAndExportHotkey; set => _windows.Update(w => w with { EndAndExportHotkey = value.Trim() }); }

    public string ShowHudHotkeyStatus => HotkeyText(HotkeyAction.ShowHud);

    public string StartSessionHotkeyStatus => HotkeyText(HotkeyAction.StartSession);

    public string ClearHudHotkeyStatus => HotkeyText(HotkeyAction.ClearHud);

    public string EndAndExportHotkeyStatus => HotkeyText(HotkeyAction.EndAndExport);

    public bool HighAccuracy
    {
        get => W.TranscriptionMode == TranscriptionMode.HighAccuracy;
        set
        {
            _windows.Update(w => w with { TranscriptionMode = value ? TranscriptionMode.HighAccuracy : TranscriptionMode.Default });
            _ = RefreshReadinessAsync();
        }
    }

    public string ModelsRoot { get => W.ModelsRoot; set => _windows.Update(w => w with { ModelsRoot = value.Trim() }); }

    public string ModelsRootInUse => _models.ModelsRoot;

    /// <summary>The speech engine is built once, so mode and folder changes apply at the next start.</summary>
    public bool RestartNeeded =>
        W.TranscriptionMode != _launchSettings.TranscriptionMode || W.ModelsRoot != _launchSettings.ModelsRoot;

    public void SetHotkeyStatuses(IReadOnlyList<HotkeyStatus> statuses)
    {
        _hotkeyStatuses = statuses;
        RefreshAll();
    }

    public static string DescribeHotkey(HotkeyStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return status.State switch
        {
            HotkeyState.Registered => "Active",
            HotkeyState.Disabled => "Off",
            HotkeyState.Invalid => "Not a valid shortcut (example: Ctrl+Shift+H)",
            HotkeyState.Conflict => "Already in use by another app or Cue action",
            _ => string.Create(CultureInfo.InvariantCulture, $"Windows refused it (error {status.Win32Error})"),
        };
    }

    // MARK: - System Readiness

    public ObservableCollection<ReadinessRow> Readiness { get; } = [];

    [ObservableProperty]
    public partial bool IsCheckingReadiness { get; private set; }

    [ObservableProperty]
    public partial bool IsDownloading { get; private set; }

    [ObservableProperty]
    public partial double DownloadPercent { get; private set; }

    [ObservableProperty]
    public partial string DownloadMessage { get; private set; } = "";

    [RelayCommand]
    public async Task RefreshReadinessAsync()
    {
        var generation = ++_readinessGeneration;
        IsCheckingReadiness = true;
        try
        {
            var rows = await _readiness.EvaluateAsync(S, W.TranscriptionMode, _downloads.Token);
            if (generation != _readinessGeneration)
            {
                return;
            }
            Readiness.Clear();
            foreach (var row in rows)
            {
                Readiness.Add(row);
            }
        }
        catch (OperationCanceledException)
        {
        }
#pragma warning disable CA1031 // A readiness probe must never crash Settings.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Warn("readiness", $"Readiness check failed: {error.Message}");
        }
        finally
        {
            if (generation == _readinessGeneration)
            {
                IsCheckingReadiness = false;
            }
        }
    }

    [RelayCommand]
    public async Task FixAsync(ReadinessRow? row)
    {
        switch (row?.Fix)
        {
            case ReadinessFix.InstallClaude:
                ShellOpener.OpenAddress("https://code.claude.com/docs/en/setup");
                break;
            case ReadinessFix.InstallCodex:
                ShellOpener.OpenAddress("https://developers.openai.com/codex/cli");
                break;
            case ReadinessFix.InstallGit:
                ShellOpener.OpenAddress("https://git-scm.com/download/win");
                break;
            case ReadinessFix.MicrophonePrivacy:
                ShellOpener.OpenAddress(MicrophonePrivacy.SettingsUri);
                break;
            case ReadinessFix.DownloadDefaultModel:
                await DownloadAsync([ModelManifest.ZipformerId]);
                break;
            case ReadinessFix.DownloadHighAccuracyModel:
                await DownloadAsync([ModelManifest.ParakeetId, ModelManifest.SileroVadId]);
                break;
            case ReadinessFix.SignInGoogle or ReadinessFix.ReconnectGoogle:
                await Account.SignInCommand.ExecuteAsync(null);
                break;
            case ReadinessFix.ConnectCalendar:
                await Account.ConnectCalendarCommand.ExecuteAsync(null);
                break;
            default:
                break;
        }
    }

    // MARK: - Commands

    [RelayCommand]
    private void ResetAdvanced() => _store.ResetAdvancedToDefaults();

    [RelayCommand]
    private void ResetPrompts() => _store.ResetPromptsToDefaults();

    [RelayCommand]
    private void AnswerFirstRun(string? startWithWindows)
    {
        if (startWithWindows == "yes")
        {
            SetStartWithWindows(true);
        }
        _windows.Update(w => w with { FirstRunCompleted = true });
    }

    [RelayCommand]
    private async Task OpenMemoryFileAsync()
    {
        var settings = S;
        try
        {
            var stats = await Task.Run(() =>
            {
                var store = MarkdownMemoryStore.Shared(settings.MemoryDirectory);
                store.EnsureVaultInitialized(settings.UserDisplayName, settings.UserContext);
                return store.VaultStats();
            });
            MemorySummary = MemoryStatsSummary(stats);
            ShellOpener.OpenDocument(stats.MemoryFilePath);
        }
#pragma warning disable CA1031 // Surfaced in the Memory section, as upstream does.
        catch (Exception error)
#pragma warning restore CA1031
        {
            MemoryMessage = $"Could not open MEMORY.md: {error.Message}";
        }
    }

    private bool CanCompact() =>
        _orchestrator.State == CallSessionState.Idle && !_orchestrator.IsUpdatingMemory && !_orchestrator.IsCompactingMemory;

    [RelayCommand(CanExecute = nameof(CanCompact))]
    private async Task CompactMemoryAsync()
    {
        MemoryMessage = "";
        var result = await _orchestrator.CompactMemoryNowAsync();
        await RefreshMemoryStatsAsync();
        MemoryMessage = result is null
            ? _orchestrator.LastMemoryStatusMessage ?? ""
            : CompactionMessage(result.FilesCompacted, result.StaleCommitmentsPruned, result.DuplicateFactsRemoved);
    }

    public async Task RefreshMemoryStatsAsync()
    {
        var directory = S.MemoryDirectory;
        try
        {
            var stats = await Task.Run(() => MarkdownMemoryStore.Shared(directory).VaultStats());
            if (S.MemoryDirectory == directory)
            {
                MemorySummary = MemoryStatsSummary(stats);
            }
        }
#pragma warning disable CA1031 // Statistics are decorative.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Warn("memory", $"Could not read vault statistics: {error.Message}");
        }
    }

    public static string MemoryStatsSummary(MemoryVaultStats? stats)
    {
        if (stats is null || stats is { PeopleCount: 0, OrgsCount: 0, TopicsCount: 0, VocabularyCount: 0, TotalCallsRecorded: 0 })
        {
            return "Vault ready — will populate after your first call";
        }
        return string.Join(
            " · ",
            Plural(stats.PeopleCount, "person", "people"),
            Plural(stats.OrgsCount, "org", "orgs"),
            Plural(stats.TopicsCount, "topic", "topics"),
            Plural(stats.VocabularyCount, "learned term", "learned terms"),
            Plural(stats.TotalCallsRecorded, "call", "calls"));
    }

    public static string CompactionMessage(int filesCompacted, int commitmentsPruned, int duplicatesRemoved)
    {
        var parts = new List<string>();
        if (filesCompacted > 0)
        {
            parts.Add("Compacted " + Plural(filesCompacted, "file", "files"));
        }
        if (commitmentsPruned > 0)
        {
            parts.Add("pruned " + Plural(commitmentsPruned, "stale commitment", "stale commitments"));
        }
        if (duplicatesRemoved > 0)
        {
            parts.Add("removed " + Plural(duplicatesRemoved, "duplicate", "duplicates"));
        }
        return parts.Count == 0 ? "Memory is already clean" : string.Join(", ", parts);
    }

    private void OnAccountChanged() => _ = RefreshReadinessAsync();

    public void Dispose()
    {
        Account.Changed -= OnAccountChanged;
        _store.PropertyChanged -= OnStoreChanged;
        _windows.Changed -= RefreshAll;
        _orchestrator.PropertyChanged -= OnOrchestratorChanged;
        _downloads.Cancel();
        _downloads.Dispose();
    }

    private static string Plural(int count, string one, string many) =>
        string.Create(CultureInfo.CurrentCulture, $"{count} {(count == 1 ? one : many)}");

    private async Task DownloadAsync(string[] modelIds)
    {
        if (IsDownloading)
        {
            return;
        }
        IsDownloading = true;
        try
        {
            foreach (var id in modelIds)
            {
                DownloadMessage = $"Downloading {id}…";
                DownloadPercent = 0;
                var progress = new Progress<ModelDownloadProgress>(p => DownloadPercent = p.Percent);
                var download = _models.DownloadAsync(id, progress, _downloads.Token);
                _ = RefreshReadinessAsync();
                await download;
            }
            DownloadMessage = "Loading the speech model…";
            await _engine.LoadAsync(_downloads.Token);
            DownloadMessage = "Speech model ready.";
        }
        catch (OperationCanceledException)
        {
            DownloadMessage = "Download cancelled.";
        }
        catch (ModelIntegrityException error)
        {
            DownloadMessage = $"The download failed verification and was removed. Try again. {error.Message}";
        }
#pragma warning disable CA1031 // Network, disk and load failures are shown beside the Download button.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Warn("speech", $"Model download failed: {error.Message}");
            DownloadMessage = $"Download failed; it resumes on the next try. {error.Message}";
        }
        finally
        {
            IsDownloading = false;
            await RefreshReadinessAsync();
        }
    }

    private void SetStartWithWindows(bool enabled)
    {
        try
        {
            _startup.SetEnabled(enabled);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            _log.Warn("app", $"Could not change Start with Windows: {error.Message}");
        }
        OnPropertyChanged(nameof(StartWithWindows));
    }

    private string HotkeyText(HotkeyAction action) =>
        _hotkeyStatuses.FirstOrDefault(s => s.Action == action) is { } status ? DescribeHotkey(status) : "";

    private void Update(Func<AppSettings, AppSettings> change) => _store.Settings = change(S);

    private void RefreshAll() => OnPropertyChanged(string.Empty);

    private void OnStoreChanged(object? sender, PropertyChangedEventArgs change) => RefreshAll();

    private void OnOrchestratorChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName is nameof(CallOrchestrator.State)
            or nameof(CallOrchestrator.IsUpdatingMemory)
            or nameof(CallOrchestrator.IsCompactingMemory))
        {
            CompactMemoryCommand.NotifyCanExecuteChanged();
        }
    }
}
