// Ported from macos/Sources/CueApp/SettingsView.swift @ upstream 3c93cab (bindings, memory actions, status text).
// Windows adds startup, hotkeys, transcription mode, models folder and System Readiness.

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Security;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Cue.App.Readiness;
using Cue.App.Services;
using Cue.App.Updates;
using Cue.Core.Accounts;
using Cue.Core.Agents;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Logging;
using Cue.Core.Memory;
using Cue.Core.Models;
using Cue.Core.Platform;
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
    private readonly Dictionary<string, Func<AppSettings, AppSettings>> _pendingEdits = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _saveTimer;
    private AppSettings? _pendingSettings;
    private CancellationTokenSource? _readinessCts;
    private int _readinessGeneration;
    private bool _hasProbedCli;
    private string _probedClaudePath = "";
    private string _probedCodexPath = "";
    private bool _startWithWindows;
    private bool _suppressStoreRefresh;
    private bool _disposed;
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
        _startWithWindows = ReadStartWithWindows();
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _saveTimer.Tick += (_, _) => FlushPendingEdits();
        _store.PropertyChanged += OnStoreChanged;
        _windows.Changed += RefreshAll;
        _orchestrator.PropertyChanged += OnOrchestratorChanged;
    }

    private AppSettings S => _pendingSettings ?? _store.Settings;

    private WindowsSettings W => _windows.Current;

    // MARK: - Assistant

    public int BackendIndex
    {
        get => (int)S.BackendChoice;
        set
        {
            Update(s => s with { BackendChoice = (AgentBackendChoice)value }, nameof(BackendIndex));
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
            RefreshLocalReadiness();
        }
    }

    public bool AgentAllowShell
    {
        get => W.AgentAllowShell;
        set
        {
            _windows.Update(w => w with { AgentAllowShell = value });
            RefreshLocalReadiness();
        }
    }

    public void AddAgentFolder(string folder)
    {
        var folders = W.ToolAccess().Folders;
        if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase))
        {
            AgentFolders = string.Join(Environment.NewLine, folders.Append(folder));
            RefreshLocalReadiness();
        }
    }

    // MARK: - During calls

    public bool AutoDetectCalls { get => S.AutoDetectCalls; set => Update(s => s with { AutoDetectCalls = value }, nameof(AutoDetectCalls)); }

    public bool AutoEndCalls { get => S.AutoEndCalls; set => Update(s => s with { AutoEndCalls = value }, nameof(AutoEndCalls)); }

    public bool StealthModeEnabled { get => S.StealthModeEnabled; set => Update(s => s with { StealthModeEnabled = value }, nameof(StealthModeEnabled)); }

    public bool AllowWebSearch { get => S.AllowWebSearch; set => Update(s => s with { AllowWebSearch = value }, nameof(AllowWebSearch)); }

    // MARK: - Account and calendar

    public AccountViewModel Account { get; }

    public bool UseCalendar
    {
        get => S.UseAppleCalendar;
        set
        {
            Update(s => s with { UseAppleCalendar = value }, nameof(UseCalendar));
            if (value)
            {
                Account.OnCalendarContextEnabled();
            }
            RefreshLocalReadiness();
        }
    }

    // MARK: - Notes and identity

    public string UserDisplayName
    {
        get => S.UserDisplayName;
        set => UpdateDebounced(nameof(UserDisplayName), s => s with { UserDisplayName = value }, nameof(UserDisplayName));
    }

    public string UserContext
    {
        get => S.UserContext;
        set => UpdateDebounced(nameof(UserContext), s => s with { UserContext = value }, nameof(UserContext));
    }

    public string ExportDirectory
    {
        get => S.ExportDirectory;
        set
        {
            Update(s => s with { ExportDirectory = value }, nameof(ExportDirectory));
            RefreshLocalReadiness();
        }
    }

    // MARK: - Memory

    public bool MemoryEnabled
    {
        get => S.MemoryEnabled;
        set
        {
            Update(s => s with { MemoryEnabled = value }, nameof(MemoryEnabled));
            if (value)
            {
                _ = RefreshMemoryStatsAsync();
            }
            RefreshLocalReadiness();
        }
    }

    public bool AutoUpdateMemory { get => S.AutoUpdateMemory; set => Update(s => s with { AutoUpdateMemory = value }, nameof(AutoUpdateMemory)); }

    public string MemoryDirectory
    {
        get => S.MemoryDirectory;
        set
        {
            Update(s => s with { MemoryDirectory = value }, nameof(MemoryDirectory));
            MemoryMessage = "";
            _ = RefreshMemoryStatsAsync();
            RefreshLocalReadiness();
        }
    }

    [ObservableProperty]
    public partial string MemorySummary { get; private set; } = MemoryStatsSummary(null);

    [ObservableProperty]
    public partial string MemoryMessage { get; private set; } = "";

    // MARK: - Vocabulary

    public string CustomVocabulary
    {
        get => S.CustomVocabulary;
        set => UpdateDebounced(
            nameof(CustomVocabulary),
            s => s with { CustomVocabulary = value },
            nameof(CustomVocabulary),
            nameof(VocabularyCount));
    }

    public string VocabularyCount
    {
        get
        {
            var count = S.ParsedVocabularyTerms().Count;
            return count == 0 ? "" : string.Create(CultureInfo.CurrentCulture, $"{count}/{VocabularyHelper.DefaultLimit}");
        }
    }

    // MARK: - Advanced

    public string WorkingDirectory { get => S.WorkingDirectory; set => Update(s => s with { WorkingDirectory = value }, nameof(WorkingDirectory)); }

    public bool LogLLMPrompts { get => S.LogLLMPrompts; set => Update(s => s with { LogLLMPrompts = value }, nameof(LogLLMPrompts)); }

    public string ClaudeFastModel
    {
        get => S.ClaudeFastModel;
        set => UpdateDebounced(nameof(ClaudeFastModel), s => s with { ClaudeFastModel = value }, nameof(ClaudeFastModel));
    }

    public string ClaudeDeepModel
    {
        get => S.ClaudeDeepModel;
        set => UpdateDebounced(nameof(ClaudeDeepModel), s => s with { ClaudeDeepModel = value }, nameof(ClaudeDeepModel));
    }

    public string CodexModel
    {
        get => S.CodexModel;
        set => UpdateDebounced(nameof(CodexModel), s => s with { CodexModel = value }, nameof(CodexModel));
    }

    public double CoachIntervalSeconds
    {
        get => S.CoachIntervalSeconds;
        set => UpdateDebounced(nameof(CoachIntervalSeconds), s => s with { CoachIntervalSeconds = value }, nameof(CoachIntervalSeconds));
    }

    public double PreemptIntervalSeconds
    {
        get => S.PreemptIntervalSeconds;
        set => UpdateDebounced(nameof(PreemptIntervalSeconds), s => s with { PreemptIntervalSeconds = value }, nameof(PreemptIntervalSeconds));
    }

    public int MaxConcurrentWorkers
    {
        get => S.MaxConcurrentWorkers;
        set => UpdateDebounced(nameof(MaxConcurrentWorkers), s => s with { MaxConcurrentWorkers = value }, nameof(MaxConcurrentWorkers));
    }

    public int MemoryCompactionIntervalCalls
    {
        get => S.MemoryCompactionIntervalCalls;
        set => UpdateDebounced(
            nameof(MemoryCompactionIntervalCalls),
            s => s with { MemoryCompactionIntervalCalls = value },
            nameof(MemoryCompactionIntervalCalls));
    }

    public string ClaudeCLIPath
    {
        get => S.ClaudeCLIPath;
        set
        {
            if (S.ClaudeCLIPath == value)
            {
                return;
            }
            Update(s => s with { ClaudeCLIPath = value }, nameof(ClaudeCLIPath));
            _hasProbedCli = false;
            _ = RefreshReadinessAsync();
        }
    }

    public string CodexCLIPath
    {
        get => S.CodexCLIPath;
        set
        {
            if (S.CodexCLIPath == value)
            {
                return;
            }
            Update(s => s with { CodexCLIPath = value }, nameof(CodexCLIPath));
            _hasProbedCli = false;
            _ = RefreshReadinessAsync();
        }
    }

    // MARK: - Prompts

    public string ResearchInstructions
    {
        get => S.ResearchInstructions;
        set => UpdateDebounced(nameof(ResearchInstructions), s => s with { ResearchInstructions = value }, nameof(ResearchInstructions));
    }

    public string PostCallSyncPrompt
    {
        get => S.PostCallSyncPrompt;
        set => UpdateDebounced(nameof(PostCallSyncPrompt), s => s with { PostCallSyncPrompt = value }, nameof(PostCallSyncPrompt));
    }

    // MARK: - Updates

    public static string VersionText => "Cue v" + UpdateIdentity.Version;

    public UpdateViewModel Updates { get; }

    public bool AutoCheckForUpdates { get => S.AutoCheckForUpdates; set => Update(s => s with { AutoCheckForUpdates = value }, nameof(AutoCheckForUpdates)); }

    // MARK: - Windows

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set => SetStartWithWindows(value);
    }

    public void RefreshStartWithWindows()
    {
        var enabled = ReadStartWithWindows();
        if (enabled != _startWithWindows)
        {
            _startWithWindows = enabled;
            OnPropertyChanged(nameof(StartWithWindows));
        }
    }

    /// <summary>Writes any debounced text or slider edits to disk immediately (e.g. when Settings closes).</summary>
    public void FlushPendingEdits()
    {
        _saveTimer.Stop();
        if (_pendingEdits.Count == 0)
        {
            _pendingSettings = null;
            return;
        }
        var merged = ApplyPendingEdits(_store.Settings);
        _pendingEdits.Clear();
        _pendingSettings = null;
        _suppressStoreRefresh = true;
        try
        {
            _store.Settings = merged;
        }
        finally
        {
            _suppressStoreRefresh = false;
        }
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
            var nextMode = value ? TranscriptionMode.HighAccuracy : TranscriptionMode.Default;
            if (W.TranscriptionMode == nextMode)
            {
                return;
            }
            _windows.Update(w => w with { TranscriptionMode = nextMode });
            RefreshLocalReadiness();
            if (value && CanPreloadHighAccuracy())
            {
                _ = PreloadEngineAsync();
            }
        }
    }

    public string ModelsRoot { get => W.ModelsRoot; set => _windows.Update(w => w with { ModelsRoot = value.Trim() }); }

    public string ModelsRootInUse => _models.ModelsRoot;

    /// <summary>The model manager's folder is fixed at startup, so a folder change applies at the next start.</summary>
    public bool RestartNeeded
    {
        get
        {
            var configured = W.ResolvedModelsRoot();
            var launched = _launchSettings.ResolvedModelsRoot();
            if (string.Equals(configured, launched, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return !string.Equals(
                ModelsRootInUse,
                configured ?? ModelManager.DefaultModelsRoot(),
                StringComparison.OrdinalIgnoreCase);
        }
    }

    internal Func<CancellationToken, Task>? LoadEngineAsyncOverride { get; set; }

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
        if (_disposed)
        {
            return;
        }
        var generation = ++_readinessGeneration;
        var previous = _readinessCts;
        var current = CancellationTokenSource.CreateLinkedTokenSource(_downloads.Token);
        _readinessCts = current;
        var token = current.Token;
        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }
        IsCheckingReadiness = true;
        try
        {
            var settings = S;
            var mode = W.TranscriptionMode;
            var rows = await _readiness.EvaluateAsync(settings, mode, token);
            if (_disposed || generation != _readinessGeneration || token.IsCancellationRequested)
            {
                return;
            }
            _hasProbedCli = true;
            _probedClaudePath = settings.ClaudeCLIPath;
            _probedCodexPath = settings.CodexCLIPath;
            Readiness.Clear();
            foreach (var row in rows)
            {
                Readiness.Add(row);
            }
            ApplyLocalReadinessRows();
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
            if (!_disposed && generation == _readinessGeneration)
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
            case ReadinessFix.UseDefaultFolders:
                await UseDefaultFoldersAsync();
                break;
            default:
                break;
        }
    }

    private async Task UseDefaultFoldersAsync()
    {
        FlushPendingEdits();
        var current = _store.Settings;
        var resetExport = string.IsNullOrWhiteSpace(current.ExportDirectory)
            || !_readiness.FolderProbe(current.ExportDirectory).IsWritable;
        var resetMemory = current.MemoryEnabled
            && (string.IsNullOrWhiteSpace(current.MemoryDirectory)
                || !_readiness.FolderProbe(current.MemoryDirectory).IsWritable);

        if (resetExport || resetMemory)
        {
            Update(s => s with
            {
                ExportDirectory = resetExport ? AppSettings.DefaultExportDirectory : s.ExportDirectory,
                MemoryDirectory = resetMemory ? AppSettings.DefaultMemoryDirectory : s.MemoryDirectory,
            });
        }

        RefreshLocalReadiness();
        if (resetMemory)
        {
            MemoryMessage = "";
            await RefreshMemoryStatsAsync();
        }
    }

    // MARK: - Commands

    [RelayCommand]
    private void ResetAdvanced()
    {
        FlushPendingEdits();
        _store.ResetAdvancedToDefaults();
    }

    [RelayCommand]
    private void ResetPrompts()
    {
        FlushPendingEdits();
        _store.ResetPromptsToDefaults();
    }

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
            MemoryMessage = $"Could not open MEMORY.md: {StorageErrorFormatter.DescribeWriteFailure(settings.MemoryDirectory, error)}";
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

    private void OnAccountChanged() => RefreshLocalReadiness();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        FlushPendingEdits();
        _disposed = true;
        Account.Changed -= OnAccountChanged;
        _store.PropertyChanged -= OnStoreChanged;
        _windows.Changed -= RefreshAll;
        _orchestrator.PropertyChanged -= OnOrchestratorChanged;
        if (_readinessCts is { } readinessCts)
        {
            _readinessCts = null;
            readinessCts.Cancel();
            readinessCts.Dispose();
        }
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
            try
            {
                foreach (var id in modelIds)
                {
                    DownloadMessage = $"Downloading {id}…";
                    DownloadPercent = 0;
                    var progress = new Progress<ModelDownloadProgress>(p => DownloadPercent = p.Percent);
                    var download = _models.DownloadAsync(id, progress, _downloads.Token);
                    RefreshLocalReadiness();
                    await download;
                }
            }
            catch (OperationCanceledException)
            {
                DownloadMessage = "Download cancelled.";
                return;
            }
            catch (ModelIntegrityException error)
            {
                DownloadMessage = $"The download failed verification and was removed. Try again. {error.Message}";
                return;
            }
#pragma warning disable CA1031 // Network and disk failures are shown beside the Download button.
            catch (Exception error)
#pragma warning restore CA1031
            {
                _log.Warn("speech", $"Model download failed: {error.Message}");
                DownloadMessage = $"Download failed; it resumes on the next try. {error.Message}";
                return;
            }

            if (RestartNeeded)
            {
                DownloadMessage = "Downloaded. Restart Cue to use the new transcription settings.";
                return;
            }

            if (_models.GetStatus(ModelManifest.ZipformerId).State != ModelState.Ready)
            {
                DownloadMessage = "Downloaded. Download the default speech model to enable live transcription.";
                return;
            }

            try
            {
                DownloadMessage = "Loading the speech model…";
                await LoadEngineAsync(_downloads.Token);
                DownloadMessage = "Speech model ready.";
            }
            catch (OperationCanceledException)
            {
                DownloadMessage = "Download cancelled.";
            }
#pragma warning disable CA1031 // Load failures are shown beside the Download button without blaming the download.
            catch (Exception error)
#pragma warning restore CA1031
            {
                _log.Warn("speech", $"Speech model failed to load: {error.Message}");
                DownloadMessage = $"Downloaded, but the speech model could not be loaded. {error.Message}";
            }
        }
        finally
        {
            IsDownloading = false;
            RefreshLocalReadiness();
        }
    }

    private bool CanPreloadHighAccuracy() =>
        !_disposed
        && !RestartNeeded
        && !IsDownloading
        && _models.GetStatus(ModelManifest.ZipformerId).State == ModelState.Ready
        && _models.GetStatus(ModelManifest.ParakeetId).State == ModelState.Ready
        && _models.GetStatus(ModelManifest.SileroVadId).State == ModelState.Ready;

    private Task LoadEngineAsync(CancellationToken ct) =>
        LoadEngineAsyncOverride is { } loader ? loader(ct) : _engine.LoadAsync(ct);

    private async Task PreloadEngineAsync()
    {
        if (_disposed)
        {
            return;
        }
        try
        {
            await LoadEngineAsync(_downloads.Token);
        }
        catch (OperationCanceledException)
        {
        }
#pragma warning disable CA1031 // Background preload must never raise an unobserved task exception.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Warn("speech", $"Background speech model preload failed: {error.Message}");
        }
    }

    private void RefreshLocalReadiness()
    {
        if (_disposed)
        {
            return;
        }
        if (_hasProbedCli && _probedClaudePath == S.ClaudeCLIPath && _probedCodexPath == S.CodexCLIPath)
        {
            ApplyLocalReadinessRows();
            return;
        }
        if (Readiness.Count > 0)
        {
            _ = RefreshReadinessAsync();
        }
    }

    private void ApplyLocalReadinessRows()
    {
        if (Readiness.Count == 0)
        {
            return;
        }
        var highAccuracy = W.TranscriptionMode == TranscriptionMode.HighAccuracy;
        ReplaceRow(BuildSpeechRow(ReadinessService.SpeechRow, "Speech model", [ModelManifest.ZipformerId], required: true, ReadinessFix.DownloadDefaultModel));
        ReplaceRow(BuildSpeechRow(
            ReadinessService.HighAccuracyRow,
            "High-accuracy speech model",
            [ModelManifest.ParakeetId, ModelManifest.SileroVadId],
            highAccuracy,
            ReadinessFix.DownloadHighAccuracyModel));
        ReplaceRow(BuildCalendarRow());
        ReplaceRow(BuildToolAccessRow());
        ReplaceRow(ReadinessService.BuildFoldersRow(S, _readiness.FolderProbe));
    }

    private void ReplaceRow(ReadinessRow updated)
    {
        for (var i = 0; i < Readiness.Count; i++)
        {
            if (Readiness[i].Id == updated.Id)
            {
                if (!Readiness[i].Equals(updated))
                {
                    Readiness[i] = updated;
                }
                return;
            }
        }
    }

    private ReadinessRow BuildSpeechRow(string id, string title, string[] modelIds, bool required, ReadinessFix download)
    {
        var statuses = modelIds.Select(_models.GetStatus).ToArray();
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

    private ReadinessRow BuildCalendarRow()
    {
        var enabled = S.UseAppleCalendar;
        var setup = Account.Setup;
        static ReadinessRow Row(ReadinessStatus status, string summary, string hint, ReadinessFix fix = ReadinessFix.None) =>
            new(ReadinessService.CalendarRow, "Calendar and account", status, summary, hint, fix);

        if (!enabled)
        {
            return Row(ReadinessStatus.Optional, "Turned off", "Turn on Calendar context under General to name calls and brief you on attendees.");
        }
        if (setup.HasCalendarAccess)
        {
            return Row(ReadinessStatus.Ready, "Google Calendar connected", "Meetings and attendees are read for pre-call briefs.");
        }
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

    private ReadinessRow BuildToolAccessRow()
    {
        const string Title = "Agent tool access";
        var policy = W.ToolAccess();
        var servers = WindowsToolPolicy.ValidMcpServers(policy.McpServers);
        var folders = WindowsToolPolicy.ValidFolders(policy.Folders).Count;
        var folderText = folders == 1 ? "1 readable folder" : $"{folders} readable folders";
        if (policy.AllowShell)
        {
            return new ReadinessRow(
                ReadinessService.ToolAccessRow, Title, ReadinessStatus.Optional, "Shell commands allowed",
                "Briefing and research can run commands without asking. Turn this off under General > Assistant unless you need it.");
        }
        return servers.Count > 0
            ? new ReadinessRow(
                ReadinessService.ToolAccessRow, Title, ReadinessStatus.Optional, $"MCP: {string.Join(", ", servers)}",
                $"Every tool of these servers runs without asking. No shell; {folderText} (Claude).")
            : new ReadinessRow(
                ReadinessService.ToolAccessRow, Title, ReadinessStatus.Ready, "Restricted",
                $"No shell or MCP servers; {folderText} (Claude). Change under General > Assistant.");
    }

    private bool ReadStartWithWindows()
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
        _startWithWindows = ReadStartWithWindows();
        OnPropertyChanged(nameof(StartWithWindows));
    }

    private string HotkeyText(HotkeyAction action) =>
        _hotkeyStatuses.FirstOrDefault(s => s.Action == action) is { } status ? DescribeHotkey(status) : "";

    private void Update(Func<AppSettings, AppSettings> change, string? propertyName = null)
    {
        FlushPendingEdits();
        var current = _store.Settings;
        var updated = change(current);
        if (updated == current)
        {
            return;
        }
        if (propertyName is not null)
        {
            _suppressStoreRefresh = true;
            try
            {
                _store.Settings = updated;
            }
            finally
            {
                _suppressStoreRefresh = false;
            }
            OnPropertyChanged(propertyName);
        }
        else
        {
            _store.Settings = updated;
        }
    }

    private void UpdateDebounced(string key, Func<AppSettings, AppSettings> change, params string[] changedProperties)
    {
        var current = S;
        var updated = change(current);
        if (updated == current)
        {
            return;
        }
        _pendingEdits[key] = change;
        _pendingSettings = updated;
        _saveTimer.Stop();
        _saveTimer.Start();
        foreach (var property in changedProperties)
        {
            OnPropertyChanged(property);
        }
    }

    private AppSettings ApplyPendingEdits(AppSettings baseline)
    {
        var result = baseline;
        foreach (var edit in _pendingEdits.Values)
        {
            result = edit(result);
        }
        return result;
    }

    private void RefreshAll() => OnPropertyChanged(string.Empty);

    private void OnStoreChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (_suppressStoreRefresh)
        {
            return;
        }
        if (_pendingEdits.Count > 0)
        {
            _pendingSettings = ApplyPendingEdits(_store.Settings);
        }
        RefreshAll();
    }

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
