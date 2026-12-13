// Ported from macos/Sources/CueApp/HUD/HUDView.swift @ upstream 3c93cab. Windows: the view observes the orchestrator and
// rebuilds changed sections; it holds no session logic. Adds the Stealth and Bluetooth strips of plan 022.

using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Cue.App.Theme;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Logging;
using Cue.Core.Models;
using Cue.Platform.Windows.Windowing;

namespace Cue.App.Hud;

/// <summary>What the HUD asks the shell to do. Session commands without a shell part go to the orchestrator.</summary>
internal sealed record HudActions
{
    public Action StartListening { get; init; } = static () => { };

    public Action StopListening { get; init; } = static () => { };

    public Action<DetectedCall> StartDetected { get; init; } = static _ => { };

    public Action DismissDetected { get; init; } = static () => { };

    public Action OpenSettings { get; init; } = static () => { };

    public Action OpenMicrophonePrivacy { get; init; } = static () => { };

    public Action Close { get; init; } = static () => { };

    public Action<CardLink> OpenLink { get; init; } = static _ => { };

    public Action<CardLink> CopyLink { get; init; } = static _ => { };

    public Action<string> OpenDocument { get; init; } = static _ => { };

    public Action OpenMemoryFolder { get; init; } = static () => { };
}

internal sealed class HudView : Border
{
    internal const string BluetoothHintText = "Headset in call mode: audio quality reduced";
    private const string RemoteSilentText =
        "No system audio is arriving from the call. Check the call app's output device.";
    private static readonly TimeSpan UpdatedPillDuration = TimeSpan.FromSeconds(4.5);

    private readonly CallOrchestrator _orchestrator;
    private readonly SettingsStore _settings;
    private readonly HudActions _actions;
    private readonly CueLogger? _log;
    private readonly Func<DateTimeOffset> _now;

    private readonly HudLevelMeter _meter = new();
    private readonly HudSlot _header = new();
    private readonly HudSlot _stealthStrip = new();
    private readonly HudSlot _bluetoothStrip = new();
    private readonly HudSlot _vision = new();
    private readonly HudSlot _autoEndStrip = new();
    private readonly HudSlot _problemStrip = new();
    private readonly HudSlot _workers = new();
    private readonly HudSlot _docs = new();
    private readonly HudSlot _postCall = new();
    private readonly HudSlot _preempted = new();
    private readonly HudSlot _idle = new();
    private readonly StackPanel _cards = new();
    private readonly Dictionary<Guid, (HudCardState State, FrameworkElement View, TextBlock TimeBlock)> _cardCache = [];
    private readonly HudTranscriptDrawerView _transcript = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _hintText = HudUi.Text("", 10.5);
    private readonly Border _hint;
    private readonly HashSet<Guid> _expanded = [];
    private readonly HashSet<Guid> _allRows = [];
    private readonly SyncRecapGate _syncGate = new();
    private readonly DispatcherTimer _clock;
    private readonly DispatcherTimer _pillTimer;
    private readonly DispatcherTimer _toastTimer;

    private DetectedCall? _detected;
    private HudSetupState _setup = HudSetupState.Ready;
    private StealthResult _stealth = StealthResult.Off;
    private string? _meetingTitle;
    private bool _bluetoothHandsFree;
    private bool _bluetoothDismissed;
    private bool _showTranscript;
    private bool _preemptedExpanded = true;
    private bool _renderQueued;
    private bool _attached;
    private bool _visible = true;

    public HudView(
        CallOrchestrator orchestrator,
        SettingsStore settings,
        HudActions actions,
        CueLogger? log = null,
        Func<DateTimeOffset>? now = null)
    {
        _orchestrator = orchestrator;
        _settings = settings;
        _actions = actions;
        _log = log;
        _now = now ?? (static () => DateTimeOffset.Now);

        // Transparent, not null: the whole header row is the drag handle.
        _header.Background = Brushes.Transparent;
        _header.Padding = new Thickness(HudTheme.HorizontalPadding, 9, HudTheme.HorizontalPadding, 9);

        AskBox = new TextBox
        {
            Style = HudTheme.TextBox,
            MaxLines = 1,
        };
        AutomationProperties.SetName(AskBox, "Ask Cue anything");
        AskBox.PreviewKeyDown += OnAskKeyDown;

        _hint = HudUi.Box(
            _hintText,
            HudTheme.Tint(HudTheme.Black, 0.88),
            HudTheme.SubtleBorder,
            padding: new Thickness(9, 5, 9, 5));
        _hint.Margin = new Thickness(8);
        _hint.HorizontalAlignment = HorizontalAlignment.Center;
        _hint.VerticalAlignment = VerticalAlignment.Bottom;
        _hint.IsHitTestVisible = false;
        _hint.Visibility = Visibility.Collapsed;

        Resources.MergedDictionaries.Add(HudTheme.Resources);
        Background = HudTheme.PanelFill;
        BorderBrush = HudTheme.PanelBorder;
        BorderThickness = new Thickness(0.75);
        CornerRadius = HudTheme.PanelCornerRadius;
        TextElementDefaults();
        Child = BuildLayout();

        MouseMove += (_, e) => ShowHintFor(e.OriginalSource as DependencyObject);
        MouseLeave += (_, _) => HideHint();

        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _clock.Tick += (_, _) => Render();
        _pillTimer = new DispatcherTimer();
        _pillTimer.Tick += (_, _) =>
        {
            _pillTimer.Stop();
            Render();
        };
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _hint.Visibility = Visibility.Collapsed;
        };
        Attach();
    }

    /// <summary>The window listens here to let this box take the keyboard.</summary>
    public TextBox AskBox { get; }

    internal void SetVision(string? text, Action stop) =>
        _vision.Set([text, stop], () => text is null ? null :
            HudUi.Button(HudUi.Text($"Video on · {text}   /   Stop video", 12, HudTheme.Primary),
                stop, "Stop visual capture", HudTheme.Tint(HudTheme.Green, .18)));

    /// <summary>Drag handle.</summary>
    public FrameworkElement Header => _header;

    internal StackPanel CardsPanel => _cards;

    /// <summary>Enter or Escape in the Ask box: the window gives the keyboard back.</summary>
    public event Action? AskFinished;

    public void SetStealth(StealthResult stealth)
    {
        _stealth = stealth;
        QueueRender();
    }

    public void SetDetectedCall(DetectedCall? detected)
    {
        _detected = detected;
        QueueRender();
    }

    public void SetSetup(HudSetupState setup)
    {
        _setup = setup;
        QueueRender();
    }

    /// <summary>Window title of the tracked call, for display only: never stored or logged.</summary>
    public void SetMeetingTitle(string? title)
    {
        _meetingTitle = title;
        QueueRender();
    }

    public void SetBluetoothHandsFree(bool handsFree)
    {
        if (handsFree != _bluetoothHandsFree)
        {
            _bluetoothDismissed = false;
        }
        _bluetoothHandsFree = handsFree;
        QueueRender();
    }

    /// <summary>A short confirmation inside the window ("Link copied").</summary>
    public void ShowToast(string text)
    {
        _hintText.Text = text;
        _hint.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    public void SetVisible(bool visible)
    {
        if (_visible == visible)
        {
            return;
        }
        _visible = visible;
        if (!visible)
        {
            _clock.Stop();
            _pillTimer.Stop();
            return;
        }
        if (_attached)
        {
            _clock.Start();
            Render();
        }
    }

    public void ResetViewState()
    {
        _expanded.Clear();
        _allRows.Clear();
        _showTranscript = false;
        QueueRender();
    }

    public void Attach()
    {
        if (_attached)
        {
            return;
        }
        _attached = true;
        _orchestrator.PropertyChanged += OnOrchestratorChanged;
        _settings.PropertyChanged += OnSettingsChanged;
        if (_visible)
        {
            _clock.Start();
            Render();
        }
    }

    public void Detach()
    {
        _attached = false;
        _orchestrator.PropertyChanged -= OnOrchestratorChanged;
        _settings.PropertyChanged -= OnSettingsChanged;
        _clock.Stop();
        _pillTimer.Stop();
        _toastTimer.Stop();
    }

    /// <summary>Brings every section up to date now. UI thread.</summary>
    public void Render()
    {
        _renderQueued = false;
        if (!_visible)
        {
            return;
        }
        var o = _orchestrator;
        var settings = _settings.Settings;
        var idle = o.State == CallSessionState.Idle;

        RenderHeader(o, settings);
        RenderStrips(o);

        var report = idle ? o.LastReport : null;
        var postCall = report is { } r
            ? new HudPostCallState(
                r, o.IsSyncingPostCall, o.CanResumeLastSession, settings.MemoryEnabled, o.IsUpdatingMemory,
                o.LastMemoryStatusMessage, _syncGate.IsPending(r.Id))
            : null;
        _postCall.Set([postCall], () => postCall is null ? null : HudPostCallView.Create(postCall, PostCallCommands(postCall))
            .Margins(bottom: HudTheme.SectionSpacing));

        var questions = o.PreemptedQuestions;
        _preempted.Set(
            [o.IsPreempting, _preemptedExpanded, .. questions.Cast<object?>()],
            () => HudPreemptedQuestionsView.Create(questions, o.IsPreempting, _preemptedExpanded, () =>
            {
                _preemptedExpanded = !_preemptedExpanded;
                Render();
            })?.Margins(bottom: HudTheme.SectionSpacing));

        var tips = o.VisibleTips;
        var empty = tips.Count == 0;
        var detected = _detected;
        var setup = _setup;
        _idle.Set(
            [empty, o.State, detected, setup],
            () => empty
                ? HudIdleView.Create(
                    o.State, detected, setup, _actions.StartDetected, _actions.DismissDetected, _actions.OpenSettings,
                    _actions.OpenMicrophonePrivacy)
                : null);
        RenderCards(tips);

        _transcript.Visibility = _showTranscript ? Visibility.Visible : Visibility.Collapsed;
        if (_showTranscript)
        {
            _transcript.Update(o.Transcript, o.VolatileLocalText, o.VolatileRemoteText, settings.UserDisplayName);
        }
        if (o.State == CallSessionState.Active)
        {
            _meter.Set(o.MicLevel, o.RemoteLevel);
        }
    }

    private void RenderHeader(CallOrchestrator o, AppSettings settings)
    {
        var state = new HudHeaderState(
            o.State,
            o.ActiveCallName,
            _meetingTitle,
            settings.StealthModeEnabled,
            _stealth.IsHidden,
            _showTranscript,
            o.State == CallSessionState.Idle && o.HasClearableUIContent,
            o.PendingAutoEnd is not null);
        _header.Set([state], () => HudHeaderView.Create(state, _meter, new HudHeaderCommands(
            ToggleStealth: ToggleStealth,
            ToggleTranscript: () =>
            {
                _showTranscript = !_showTranscript;
                Render();
            },
            Clear: () =>
            {
                ResetViewState();
                _orchestrator.ClearUI();
                Render();
            },
            OpenSettings: _actions.OpenSettings,
            StartListening: _actions.StartListening,
            StopListening: _actions.StopListening,
            Close: _actions.Close)));
    }

    private void RenderStrips(CallOrchestrator o)
    {
        // Not dismissible: it states that others can see this window.
        var warning = _stealth.Warning;
        _stealthStrip.Set([warning], () => warning is null ? null : HudStrips.Warning(warning, HudTheme.Amber, null));

        var bluetooth = _bluetoothHandsFree && !_bluetoothDismissed;
        _bluetoothStrip.Set([bluetooth], () => bluetooth
            ? HudStrips.Warning(
                BluetoothHintText,
                HudTheme.Cyan,
                () =>
                {
                    _bluetoothDismissed = true;
                    Render();
                },
                HudIcons.Headset)
            : null);

        var pending = o.PendingAutoEnd;
        _autoEndStrip.Set([pending], () => pending is { } value
            ? HudStrips.AutoEnd(value, o.KeepListening, () => Run(o.ConfirmAutoEndNowAsync))
            : null);

        var error = o.ErrorMessage;
        var silent = o.RemoteSilentWarning;
        _problemStrip.Set([error, silent], () =>
        {
            if (error is not null)
            {
                return HudStrips.Warning(error, HudTheme.Red, () => o.ErrorMessage = null);
            }
            return silent
                ? HudStrips.Warning(RemoteSilentText, HudTheme.Orange, () => o.RemoteSilentWarning = false)
                : null;
        });

        var workers = o.Workers;
        _workers.Set(
            [o.IsBriefingLoading, .. workers.Cast<object?>()],
            () => workers.Count == 0 && !o.IsBriefingLoading ? null : HudStrips.Workers(workers, o.IsBriefingLoading));

        var links = HudFormat.Validated(o.ReferencedLinks);
        _docs.Set(
            [.. links.Cast<object?>()],
            () => links.Count == 0 ? null : HudStrips.Docs(links, _actions.OpenLink, _actions.CopyLink));
    }

    private void RenderCards(IReadOnlyList<TipCard> tips)
    {
        var now = _now();
        var views = new List<FrameworkElement>(tips.Count);
        TimeSpan? nextExpiry = null;
        foreach (var card in tips)
        {
            var sinceUpdate = now - card.UpdatedAt;
            var justUpdated = card.Revision > 1 && sinceUpdate < UpdatedPillDuration;
            if (justUpdated && (nextExpiry is null || UpdatedPillDuration - sinceUpdate < nextExpiry))
            {
                nextExpiry = UpdatedPillDuration - sinceUpdate;
            }
            var timeLabel = HudFormat.RelativeTime(card.UpdatedAt, now);
            var state = new HudCardState(
                card,
                card.Kind == TipKind.Dossier ? _orchestrator.Dossier : null,
                _expanded.Contains(card.Id),
                _allRows.Contains(card.Id),
                justUpdated);
            if (!_cardCache.TryGetValue(card.Id, out var cached) || !cached.State.Equals(state))
            {
                var view = HudTipCardView.Create(state, timeLabel, CardCommands(card.Id), out var timeBlock);
                view.Margin = new Thickness(0, 0, 0, HudTheme.SectionSpacing);
                cached = (state, view, timeBlock);
                _cardCache[card.Id] = cached;
            }
            else if (!string.Equals(cached.TimeBlock.Text, timeLabel, StringComparison.Ordinal))
            {
                cached.TimeBlock.Text = timeLabel;
            }
            views.Add(cached.View);
        }

        var live = tips.Select(t => t.Id).ToHashSet();
        foreach (var gone in _cardCache.Keys.Where(id => !live.Contains(id)).ToList())
        {
            _cardCache.Remove(gone);
        }
        _expanded.IntersectWith(live);
        _allRows.IntersectWith(live);
        if (!_cards.Children.Cast<FrameworkElement>().SequenceEqual(views))
        {
            _cards.Children.Clear();
            foreach (var view in views)
            {
                _cards.Children.Add(view);
            }
        }

        _pillTimer.Stop();
        if (nextExpiry is { } due && _attached && _visible)
        {
            _pillTimer.Interval = due + TimeSpan.FromMilliseconds(100);
            _pillTimer.Start();
        }
    }

    private HudCardCommands CardCommands(Guid id) => new(
        ToggleExpand: () =>
        {
            if (!_expanded.Remove(id))
            {
                _expanded.Add(id);
            }
            Render();
        },
        TogglePin: () => _orchestrator.TogglePin(id),
        Dismiss: () => _orchestrator.DismissTip(id),
        ToggleRows: () =>
        {
            if (!_allRows.Remove(id))
            {
                _allRows.Add(id);
            }
            Render();
        },
        ToggleChecklistItem: item => _orchestrator.ToggleChecklistItem(id, item),
        OpenLink: _actions.OpenLink,
        CopyLink: _actions.CopyLink);

    private HudPostCallCommands PostCallCommands(HudPostCallState state) => new(
        OpenMarkdown: () => _actions.OpenDocument(state.Report.MarkdownPath),
        SyncRecap: () =>
        {
            if (_syncGate.Request(state.Report.Id))
            {
                Run(_orchestrator.RunPostCallAgentSyncAsync);
            }
            Render();
        },
        ConfirmSync: () =>
        {
            // The sync always takes the newest report, so a stale button must not start it.
            if (_orchestrator.LastReport?.Id == state.Report.Id && _syncGate.Confirm(state.Report.Id))
            {
                Run(_orchestrator.RunPostCallAgentSyncAsync);
            }
            Render();
        },
        CancelSync: () =>
        {
            _syncGate.Cancel();
            Render();
        },
        Resume: () => Run(() => _orchestrator.ResumeLastSessionAsync()),
        UpdateMemory: () => Run(_orchestrator.UpdateMemoryNowAsync),
        UndoMemory: () => Run(_orchestrator.UndoLastMemoryUpdateAsync),
        OpenMemoryFolder: _actions.OpenMemoryFolder);

    private void ToggleStealth()
    {
        var settings = _settings.Settings;
        settings.StealthModeEnabled = !settings.StealthModeEnabled;
        _settings.Settings = settings;
    }

    private async void Run(Func<Task> command)
    {
        try
        {
            await command();
        }
#pragma warning disable CA1031 // A failed command must not take down the tray app.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log?.Error("hud", $"Command failed: {error}");
            _orchestrator.ErrorMessage = error.Message;
        }
    }

    private DockPanel BuildLayout()
    {
        var root = new DockPanel { LastChildFill = true };
        void Top(UIElement element)
        {
            DockPanel.SetDock(element, Dock.Top);
            root.Children.Add(element);
        }

        Top(_header);
        Top(HudUi.Hairline());
        Top(_stealthStrip);
        Top(_bluetoothStrip);
        Top(_vision);
        Top(_autoEndStrip);
        Top(_problemStrip);
        Top(_workers);
        Top(_docs);

        var ask = BuildAskBar();
        DockPanel.SetDock(ask, Dock.Bottom);
        root.Children.Add(ask);
        DockPanel.SetDock(_transcript, Dock.Bottom);
        root.Children.Add(_transcript);

        var body = new StackPanel { Margin = new Thickness(HudTheme.HorizontalPadding, 10, HudTheme.HorizontalPadding, 2) };
        body.Children.Add(_postCall);
        body.Children.Add(_preempted);
        body.Children.Add(_idle);
        body.Children.Add(_cards);
        var overlay = new Grid();
        overlay.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body,
        });
        overlay.Children.Add(_hint);
        root.Children.Add(overlay);
        return root;
    }

    private Border BuildAskBar()
    {
        var placeholder = HudUi.Text("Ask Cue anything…", 12, HudTheme.Secondary, wrap: false);
        placeholder.IsHitTestVisible = false;
        placeholder.Margin = new Thickness(3, 0, 0, 0);
        AskBox.TextChanged += (_, _) =>
            placeholder.Visibility = AskBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var field = new Grid();
        field.Children.Add(AskBox);
        field.Children.Add(placeholder);

        var box = HudUi.Box(
            HudUi.Spread(
                HudUi.Icon(HudIcons.Search, 11.5).Margins(right: 7),
                field,
                HudUi.IconButton(HudIcons.Return, SubmitAsk, "Send question", 22, 10).Margins(left: 6)),
            HudTheme.SubtleSurface,
            HudTheme.SubtleBorder,
            new CornerRadius(10),
            new Thickness(9, 4, 6, 4));
        box.Cursor = Cursors.IBeam;
        return HudUi.Box(
            box,
            corner: default(CornerRadius),
            padding: new Thickness(HudTheme.HorizontalPadding, 8, HudTheme.HorizontalPadding, 10));
    }

    private void OnAskKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SubmitAsk();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            AskFinished?.Invoke();
        }
    }

    private void SubmitAsk()
    {
        var question = AskBox.Text.Trim();
        if (question.Length > 0)
        {
            AskBox.Clear();
            _orchestrator.AskManualQuestion(question);
        }
        AskFinished?.Invoke();
    }

    private void OnOrchestratorChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Audio meters change many times a second and only move the bars.
        if (e.PropertyName is nameof(CallOrchestrator.MicLevel) or nameof(CallOrchestrator.RemoteLevel))
        {
            if (_visible)
            {
                _meter.Set(_orchestrator.MicLevel, _orchestrator.RemoteLevel);
            }
            return;
        }
        QueueRender();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e) => QueueRender();

    private void QueueRender()
    {
        if (!_visible || _renderQueued)
        {
            return;
        }
        _renderQueued = true;
        Dispatcher.BeginInvoke(Render, DispatcherPriority.Render);
    }

    private void ShowHintFor(DependencyObject? source)
    {
        if (_toastTimer.IsEnabled)
        {
            return;
        }
        for (var element = source; element is not null && element != this; element = ParentOf(element))
        {
            if (HudUi.GetHint(element) is { } text)
            {
                _hintText.Text = text;
                _hint.Visibility = Visibility.Visible;
                return;
            }
        }
        HideHint();
    }

    private void HideHint()
    {
        if (!_toastTimer.IsEnabled)
        {
            _hint.Visibility = Visibility.Collapsed;
        }
    }

    private static DependencyObject? ParentOf(DependencyObject element) =>
        element is Visual or Visual3D ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);

    private void TextElementDefaults()
    {
        System.Windows.Documents.TextElement.SetForeground(this, HudTheme.Primary);
        System.Windows.Documents.TextElement.SetFontFamily(this, HudTheme.Font);
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
    }
}
