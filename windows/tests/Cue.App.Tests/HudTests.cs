using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Cue.App.Banners;
using Cue.App.Hud;
using Cue.App.Readiness;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Audio;
using Cue.Core.Models;
using Cue.Platform.Windows.Windowing;

namespace Cue.App.Tests;

public sealed class HudTests : IDisposable
{
    private readonly HudSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    /// <summary>One card per visual type, plus links, detail and sources.</summary>
    internal static void AddEveryCardType(CallOrchestrator orchestrator)
    {
        void Add(string title, TipKind kind, CardVisual? visual = null, EquatableArray<CardLink> links = default) =>
            orchestrator.UpsertTipCard(
                null,
                title,
                new TipCard(kind, title, [$"{title} bullet"], detail: $"{title} detail", links: links, visual: visual, topicKey: title));

        Add("Metrics card", TipKind.Answer, new CardVisual.Metrics([new MetricItem("ARR", "$1.2M", "up 8%")]));
        Add("Table card", TipKind.Research, new CardVisual.Table(new TableVisual(
            ["Plan", "Price"],
            Enumerable.Range(1, 7).Select(i => new[] { $"Tier {i}", $"${i * 10}" }),
            "Price list")));
        Add("Bar card", TipKind.Nudge, new CardVisual.Chart(new ChartVisual(
            [new ChartPoint("Q1", 12), new ChartPoint("Q2", 19), new ChartPoint("Q3", 27)], ChartStyle.Bar, "k")));
        Add("Row card", TipKind.Research, new CardVisual.Chart(new ChartVisual(
            [new ChartPoint("Alpha", 4), new ChartPoint("Beta", 9)], ChartStyle.HorizontalBar, "%")));
        Add("Line card", TipKind.Preempt, new CardVisual.Chart(new ChartVisual(
            [new ChartPoint("Jan", 3), new ChartPoint("Feb", 5), new ChartPoint("Mar", 4)], ChartStyle.Line)));
        Add("Quote card", TipKind.Contradiction, new CardVisual.Quote(new QuoteVisual("Sam", "We ship in May.", "12:04")));
        Add("Person card", TipKind.Nudge, new CardVisual.Person(new PersonVisual(
            "Alex Kim", "VP Sales", "Contoso", "Last week", ["Prefers email"])));
        Add("Checklist card", TipKind.Answer, new CardVisual.Checklist(
            [new ChecklistItem("Send recap", isChecked: true), new ChecklistItem("Book follow-up")]));
        Add(
            "Links card",
            TipKind.Answer,
            links: [new CardLink("Design doc", "https://docs.google.com/document/d/abc"), new CardLink("Bad", "javascript:alert(1)")]);
    }

    [Fact]
    public void EveryCardTypeRenders() => Sta.Run(() =>
    {
        var orchestrator = _sandbox.Orchestrator();
        var view = new HudView(orchestrator, _sandbox.Settings, new HudActions());

        AddEveryCardType(orchestrator);
        Sta.Pump();
        var text = Visuals.Text(view);

        foreach (var expected in (ReadOnlySpan<string>)
        [
            "Metrics card", "$1.2M", "Tier 5", "Price list", "Bar card", "Row card", "Line card", "We ship in May.",
            "Alex Kim", "Send recap", "Design doc", "Links card bullet",
        ])
        {
            Assert.Contains(expected, text, StringComparison.Ordinal);
        }
        // Compact tables show five rows; a refused link gets no chip; detail needs expanding.
        Assert.DoesNotContain("Tier 6", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Bad", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Quote card detail", text, StringComparison.Ordinal);
        view.Detach();
    });

    /// <summary>Popups are separate windows that Stealth does not cover.</summary>
    [Fact]
    public void TheHudDeclaresNoToolTipsOrContextMenus() => Sta.Run(() =>
    {
        var orchestrator = _sandbox.Orchestrator();
        var view = new HudView(orchestrator, _sandbox.Settings, new HudActions());
        AddEveryCardType(orchestrator);
        Sta.Pump();

        Assert.All(
            Visuals.Descendants(view).OfType<FrameworkElement>(),
            element =>
            {
                Assert.Null(element.ToolTip);
                Assert.Null(element.ContextMenu);
            });
        view.Detach();
    });

    [Fact]
    public void StripsFollowStealthRouteAndSetup() => Sta.Run(() =>
    {
        var view = new HudView(_sandbox.Orchestrator(), _sandbox.Settings, new HudActions());

        view.SetStealth(new StealthResult(DisplayAffinity.ExcludeFromCapture, DisplayAffinity.None, DisplayAffinity.None, 5));
        view.SetBluetoothHandsFree(true);
        view.SetSetup(new HudSetupState(["Microphone: blocked"], MicrophoneDenied: true));
        view.SetDetectedCall(new DetectedCall("Teams", "ms-teams.exe", 1, cameraActive: false, micActive: true));
        Sta.Pump();
        var text = Visuals.Text(view);

        Assert.Contains(StealthResult.UnavailableWarning, text, StringComparison.Ordinal);
        Assert.Contains(HudView.BluetoothHintText, text, StringComparison.Ordinal);
        Assert.Contains("Microphone: blocked", text, StringComparison.Ordinal);
        Assert.Contains("Teams call detected", text, StringComparison.Ordinal);

        view.SetStealth(new StealthResult(DisplayAffinity.ExcludeFromCapture, DisplayAffinity.ExcludeFromCapture, DisplayAffinity.ExcludeFromCapture, 0));
        view.SetBluetoothHandsFree(false);
        Sta.Pump();
        text = Visuals.Text(view);

        Assert.DoesNotContain(StealthResult.UnavailableWarning, text, StringComparison.Ordinal);
        Assert.DoesNotContain(HudView.BluetoothHintText, text, StringComparison.Ordinal);
        view.Detach();
    });

    [Fact]
    public void TheStealthButtonFlipsTheSetting() => Sta.Run(() =>
    {
        var view = new HudView(_sandbox.Orchestrator(), _sandbox.Settings, new HudActions());
        var before = _sandbox.Settings.Settings.StealthModeEnabled;
        var name = before
            ? "Stealth is not working: HUD can be seen in screen shares"
            : "Stealth OFF (visible in screen shares)";

        Visuals.Click(Visuals.Button(view, name));

        Assert.Equal(!before, _sandbox.Settings.Settings.StealthModeEnabled);
        view.Detach();
    });

    [Fact]
    public void CardAndPostCallSectionsRender() => Sta.Run(() =>
    {
        var dossier = new CallDossier(
            "Renewal", ["Alex Kim"], "Summary", [], [], ["Pricing"], [], DateTimeOffset.Now);
        var card = new TipCard(TipKind.Dossier, "Renewal call", ["Ends in May"]);
        var brief = HudTipCardView.Create(
            new HudCardState(card, dossier, IsExpanded: true, ShowAllRows: false, "now", JustUpdated: false),
            new HudCardCommands(() => { }, () => { }, () => { }, () => { }, _ => { }, _ => { }, _ => { }));
        var report = new PostCallReport(
            "Weekly sync", DateTimeOffset.Now, DateTimeOffset.Now, "We agreed.", @"C:\notes\sync.md",
            actionItems: ["Send recap"], memoryUpdated: true, memoryChanges: ["Added Alex"], canUndoMemory: true);
        var opened = 0;
        var postCall = HudPostCallView.Create(
            new HudPostCallState(report, IsSyncing: false, CanResume: true, MemoryEnabled: true, IsUpdatingMemory: false, null),
            new HudPostCallCommands(() => opened++, () => { }, () => { }, () => { }, () => { }, () => { }, () => { }, () => { }));
        var likely = HudPreemptedQuestionsView.Create(
            [new PreemptedQuestion("What about price?", "It holds.", ["Signed in 2025"])],
            isPreempting: false,
            isExpanded: true,
            () => { })!;

        Assert.Contains("Alex Kim", Visuals.Text(brief), StringComparison.Ordinal);
        Assert.Contains("Pricing", Visuals.Text(brief), StringComparison.Ordinal);
        var text = Visuals.Text(postCall);
        foreach (var expected in (ReadOnlySpan<string>)["Weekly sync", "Send recap", "Memory updated", "Sync Recap", "Resume", "Undo"])
        {
            Assert.Contains(expected, text, StringComparison.Ordinal);
        }
        Visuals.Click(Visuals.Button(postCall, "Open Markdown"));
        Assert.Equal(1, opened);
        Assert.Contains("It holds.", Visuals.Text(likely), StringComparison.Ordinal);
    });

    [Fact]
    public void SyncRecapAsksOncePerReportBeforeItRuns()
    {
        var gate = new SyncRecapGate();
        var report = Guid.NewGuid();
        var other = Guid.NewGuid();

        Assert.False(gate.Confirm(report));
        Assert.False(gate.Request(report));
        Assert.True(gate.IsPending(report));
        Assert.False(gate.Confirm(other));
        gate.Cancel();
        Assert.False(gate.IsPending(report));
        Assert.False(gate.Confirm(report));

        Assert.False(gate.Request(report));
        Assert.True(gate.Confirm(report));
        Assert.False(gate.IsPending(report));
        Assert.True(gate.Request(report));
        Assert.False(gate.Request(other));
    }

    [Fact]
    public void TheSyncRecapConfirmationStaysInsideTheHud() => Sta.Run(() =>
    {
        var report = new PostCallReport(
            "Weekly sync", DateTimeOffset.Now, DateTimeOffset.Now, "We agreed.", @"C:
otes\sync.md");
        var state = new HudPostCallState(
            report, IsSyncing: false, CanResume: false, MemoryEnabled: false, IsUpdatingMemory: false, null,
            ConfirmingSync: true);
        var (started, confirmed, cancelled) = (0, 0, 0);
        var commands = new HudPostCallCommands(
            () => { }, () => started++, () => confirmed++, () => cancelled++, () => { }, () => { }, () => { }, () => { });

        var asking = HudPostCallView.Create(state, commands);

        Assert.Contains("can write through your connectors", Visuals.Text(asking), StringComparison.Ordinal);
        Assert.DoesNotContain("Sync Recap", Visuals.Descendants(asking).OfType<System.Windows.Controls.Button>()
            .Select(System.Windows.Automation.AutomationProperties.GetName));
        Visuals.Click(Visuals.Button(asking, "Cancel"));
        Visuals.Click(Visuals.Button(asking, "Run Sync Recap"));
        Assert.Equal((0, 1, 1), (started, confirmed, cancelled));

        var idle = HudPostCallView.Create(state with { ConfirmingSync = false }, commands);

        Assert.DoesNotContain(HudPostCallView.SyncConfirmationText, Visuals.Text(idle), StringComparison.Ordinal);
        Visuals.Click(Visuals.Button(idle, "Sync Recap"));
        Assert.Equal(1, started);
    });

    [Fact]
    public void SetupListsOnlyWhatNeedsAttention()
    {
        var setup = HudCoordinator.SetupFrom(
        [
            new ReadinessRow("claude", "Claude CLI", ReadinessStatus.Ready, "OK", ""),
            new ReadinessRow("git", "Git", ReadinessStatus.Optional, "Missing", ""),
            new ReadinessRow("microphone", "Microphone", ReadinessStatus.NeedsAttention, "Blocked", "", ReadinessFix.MicrophonePrivacy),
        ]);

        Assert.Equal(["Microphone: Blocked"], setup.Problems);
        Assert.True(setup.MicrophoneDenied);
    }

    [Fact]
    public void AMeetingTitleIsShownOnlyWhenUnambiguous()
    {
        Assert.Equal("Standup", HudCoordinator.SingleTitle(["Standup", " Standup ", ""]));
        Assert.Null(HudCoordinator.SingleTitle(["Standup", "Inbox"]));
        Assert.Null(HudCoordinator.SingleTitle([]));
    }

    [Fact]
    public void AFailureOnAnySurfaceWinsOverAHiddenHud()
    {
        var hidden = new StealthResult(0x11, 0x11, 0x11, 0);
        var failed = new StealthResult(0x11, 0x00, 0x00, 5);
        var status = new StealthStatus();

        status.Report(StealthStatus.HudSurface, hidden);
        Assert.Equal(hidden, status.Current);
        status.Report("banner", failed);
        Assert.Equal(failed, status.Current);
        status.Report("banner", hidden);
        Assert.Equal(hidden, status.Current);
    }

    [Fact]
    public void PositionsAreRememberedPerMonitorArrangement()
    {
        var path = Path.Combine(_sandbox.Root, "placement", HudPlacementStore.FileName);
        var store = new HudPlacementStore(path);

        store.Save("one", new HudPosition(10, 20));
        store.Save("two", new HudPosition(-1900, 40));

        Assert.Equal(new HudPosition(10, 20), new HudPlacementStore(path).Load("one"));
        Assert.Equal(new HudPosition(-1900, 40), new HudPlacementStore(path).Load("two"));
        Assert.Null(store.Load("three"));
        File.WriteAllText(path, "{ not json");
        Assert.Null(store.Load("one"));
    }

    [Theory]
    [InlineData(10, "now")]
    [InlineData(90, "1m")]
    [InlineData(7300, "2h")]
    public void AgesAreShort(int secondsAgo, string expected)
    {
        var now = DateTimeOffset.Now;
        Assert.Equal(expected, HudFormat.RelativeTime(now.AddSeconds(-secondsAgo), now));
    }

    [Theory]
    [InlineData(12, null, "12")]
    [InlineData(2.54, "%", "2.5%")]
    [InlineData(40, "$", "$40")]
    [InlineData(1_500_000.5, null, "1.5M")]
    [InlineData(double.NaN, "%", "—")]
    public void ChartValuesAreCompact(double value, string? unit, string expected) =>
        Assert.Equal(expected, HudFormat.ChartValue(value, unit));

    /// <summary>
    /// Shows real windows (Stealth off, nothing activated). Set CUE_HUD_SNAPSHOTS to a folder to keep pictures of
    /// the HUD and banners.
    /// </summary>
    [Fact]
    [Trait("Category", "Device")]
    public void HudAndBannerWindowsUseTheStealthRecipe() => Sta.Run(() =>
    {
        var orchestrator = _sandbox.Orchestrator();
        var settings = _sandbox.Settings.Settings;
        settings.StealthModeEnabled = false;
        _sandbox.Settings.Settings = settings;
        var context = new StealthContext(() => _sandbox.Settings.Settings.StealthModeEnabled, new StealthStatus());
        var view = new HudView(orchestrator, _sandbox.Settings, new HudActions());
        var window = new HudWindow(view, context);
        var banners = new BannerController(context, _sandbox.Settings);
        var foreground = StealthWindow.ForegroundWindow();
        try
        {
            AddEveryCardType(orchestrator);
            window.ShowWithoutActivating();
            banners.ShowCallDetected(
                new DetectedCall("Teams", "ms-teams.exe", 1, cameraActive: true, micActive: true), () => { }, () => { });
            banners.Show("Call notes saved", "Click to open the folder.");
            Sta.Pump();
            Assert.True(
                StealthWindow.Bounds(banners.Notice!.Handle).Bottom <= StealthWindow.Bounds(banners.Prompt!.Handle).Y,
                "Banners overlap.");

            AssertRecipe(window);
            AssertRecipe(banners.Prompt!);
            AssertRecipe(banners.Notice!);
            Assert.NotEqual(window.Handle, StealthWindow.ForegroundWindow());
            Assert.Equal(0u, window.Stealth.Readback);
            Snapshot(window, "hud");
            var scroll = Visuals.Descendants(view).OfType<System.Windows.Controls.ScrollViewer>()
                .Last(s => s.Content is System.Windows.Controls.StackPanel);
            scroll.ScrollToVerticalOffset(520);
            Snapshot(window, "hud-2");
            scroll.ScrollToVerticalOffset(1100);
            Snapshot(window, "hud-3");
            Snapshot(banners.Prompt!, "banner-detected");
            banners.ShowAutoEnd(
                new PendingAutoEnd(new CallEndReason.OsCallEnded("Teams"), 8, 10, DateTimeOffset.Now),
                () => { }, () => { });
            Sta.Pump();
            Snapshot(banners.Prompt!, "banner-autoend");
            Snapshot(banners.Notice!, "banner-notice");

            settings.StealthModeEnabled = true;
            _sandbox.Settings.Settings = settings;
            window.ApplyStealth();
            Sta.Pump();
            Assert.Equal(DisplayAffinity.ExcludeFromCapture, window.Stealth.Readback);
            Assert.Equal(DisplayAffinity.ExcludeFromCapture, banners.Prompt!.Stealth.Readback);

            window.Hide();
            window.ShowWithoutActivating();
            Assert.Equal(DisplayAffinity.ExcludeFromCapture, window.Stealth.Readback);
            Assert.Equal(foreground == window.Handle, StealthWindow.ForegroundWindow() == window.Handle);

            // Closing hides: the same window comes back.
            window.Close();
            Assert.False(window.IsVisible);
            window.ShowWithoutActivating();
            Assert.True(window.IsVisible);
        }
        finally
        {
            view.Detach();
            window.AllowClose = true;
            window.Close();
            banners.Dispose();
        }
    });

    private static void AssertRecipe(StealthHostWindow window)
    {
        const long toolWindow = 0x80, topmost = 0x08, noActivate = 0x08000000, appWindow = 0x00040000;
        var style = StealthWindow.ExtendedStyle(window.Handle);
        Assert.Equal(toolWindow | topmost | noActivate, style & (toolWindow | topmost | noActivate | appWindow));
    }

    private static void Snapshot(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("CUE_HUD_SNAPSHOTS") is not { Length: > 0 } folder)
        {
            return;
        }
        // Charts draw on a later frame.
        var until = DateTime.UtcNow.AddMilliseconds(700);
        while (DateTime.UtcNow < until)
        {
            Sta.Pump();
            Thread.Sleep(20);
        }
        var root = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap(
            (int)(root.ActualWidth * 1.5), (int)(root.ActualHeight * 1.5), 144, 144, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(folder);
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(file);
    }
}
