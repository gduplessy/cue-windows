// Ported from macos/Tests/CueCoreTests/CallEndIntegrationTests.swift @ upstream 3c93cab
// Plan 017 ports the CallEndMonitor and CallDetector tests; the CallOrchestrator tests are plan 019.
// Windows: CallDetector fixtures use the Windows exe name of each app family; family keys are unchanged.

using Cue.Core.Agents.Orchestrator;
using Cue.Core.Audio;
using Cue.Core.Calendar;
using Cue.Core.Models;
using Cue.Core.Transcription;

#pragma warning disable CA1861 // Expected-value arrays read inline, matching the Swift assertions.

namespace Cue.Core.Tests;

public class CallEndIntegrationTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_760_000_000);

    private static DateTimeOffset At(double seconds) => T0.AddSeconds(seconds);

    private static ActiveCallMonitoringSnapshot ZoomSnapshot(bool running, bool cameraHot) => new(
        TrackedFamilyKey: "us.zoom.xos",
        TrackedFamilyName: "Zoom",
        TrackedFamilyIsDedicated: true,
        TrackedAnyInput: running,
        TrackedAnyOutput: running,
        CameraHot: cameraHot,
        OtherActiveCall: null,
        IsCoreAudioError: false);

    private static SessionOrigin.AutoDetected ZoomOrigin() => new SessionOrigin.AutoDetected("us.zoom.xos", "Zoom", true);

    [Fact(DisplayName = "CallEndMonitor opportunistically late-binds manual sessions after >=4s and ignores stale pre-bind snapshots")]
    public void MonitorOpportunisticLateBindingAndStaleSnapshotSafety()
    {
        var clock = new MutableClock(At(0));
        using var monitor = new CallEndMonitor(tickIntervalSeconds: 60.0, nowProvider: () => clock.Now);

        List<string> lateBoundFamilies = [];
        List<PendingAutoEnd?> pendingEvents = [];
        monitor.OnLateBoundFamily = lateBoundFamilies.Add;
        monitor.OnPendingAutoEndChanged = pendingEvents.Add;

        monitor.Start(new SessionOrigin.Manual(), enabled: true, startedAt: At(0));
        Assert.Null(monitor.TrackedFamilyKey);

        var zoomDetected = new DetectedCall("Zoom", "us.zoom.xos", 4242, cameraActive: false, micActive: true);
        var preBindSnap = new ActiveCallMonitoringSnapshot(null, null, false, false, false, false, zoomDetected, false);

        // Poll 1 (t=65) & Poll 2 (t=67, 2s elapsed < 4s): not yet late-bound
        clock.Now = At(65);
        monitor.RecordMonitoringSnapshot(preBindSnap);
        Assert.Empty(lateBoundFamilies);
        Assert.Null(monitor.TrackedFamilyKey);

        clock.Now = At(67);
        monitor.RecordMonitoringSnapshot(preBindSnap);
        Assert.Empty(lateBoundFamilies);

        // Poll 3 (t=69, 4s elapsed >= 4s): opportunistically late-binds to Zoom!
        clock.Now = At(69);
        monitor.RecordMonitoringSnapshot(preBindSnap);
        Assert.Equal(["us.zoom.xos"], lateBoundFamilies);
        Assert.Equal("us.zoom.xos", monitor.TrackedFamilyKey);

        // Stale in-flight pre-bind snapshot arriving right after late-bind must NOT trigger OS drop
        clock.Now = At(70);
        monitor.RecordMonitoringSnapshot(preBindSnap);
        clock.Now = At(85);
        monitor.Tick();
        Assert.Null(monitor.PendingAutoEnd);

        // Record speech at t=88, then Zoom drops cleanly at t=90 -> fast 10s Path 1B fires at t=100!
        monitor.RecordAcceptedFinalSegment(
            new TranscriptSegment(AudioChannel.RemoteSystem, "Great talking with you today.", timestamp: At(88)));
        var droppedSnap = ZoomSnapshot(running: false, cameraHot: false);
        clock.Now = At(90);
        monitor.RecordMonitoringSnapshot(droppedSnap);
        clock.Now = At(99);
        monitor.Tick();
        Assert.Null(monitor.PendingAutoEnd);

        clock.Now = At(100);
        monitor.Tick();
        Assert.Equal(new CallEndReason.OsCallEnded("Zoom"), monitor.PendingAutoEnd?.Reason);
        Assert.Equal(At(88), monitor.PendingAutoEnd?.EffectiveEndedAt);
        Assert.Equal(15, pendingEvents[^1]?.SecondsRemaining);

        monitor.Stop();
    }

    [Fact(DisplayName = "CallEndMonitor evaluates wake-before-route ordering with reversible 10s countdown and cancels countdown when disabled mid-call")]
    public void MonitorWakeBeforeRouteAndDynamicDisable()
    {
        // 1. didWake arrives BEFORE wake-induced route change -> 10s countdown, ignores route churn, finalizes at +10s
        var clock1 = new MutableClock(At(0));
        using var monitor1 = new CallEndMonitor(
            tickIntervalSeconds: 60.0,
            nowProvider: () => clock1.Now,
            wakeOSAbsentChecker: (familyKey, isDedicated) =>
            {
                Assert.Equal("us.zoom.xos", familyKey);
                Assert.True(isDedicated);
                return true;
            });
        List<(CallEndReason Reason, DateTimeOffset EndedAt)> finalized1 = [];
        monitor1.OnAutoFinalize = (reason, endedAt) => finalized1.Add((reason, endedAt));

        monitor1.Start(ZoomOrigin(), enabled: true, startedAt: At(0));
        monitor1.RecordAcceptedFinalSegment(
            new TranscriptSegment(AudioChannel.RemoteSystem, "Let's finalize the roadmap.", timestamp: At(95)));
        clock1.Now = At(100);
        monitor1.RecordSystemWillSleep(At(100));

        clock1.Now = At(190);
        monitor1.RecordSystemDidWake(sleepDuration: 90, date: At(190));
        Assert.Equal(new CallEndReason.SystemSleep(), monitor1.PendingAutoEnd?.Reason);
        Assert.Equal(At(95), monitor1.PendingAutoEnd?.EffectiveEndedAt);
        // Follow-up route change from audio hardware re-enumeration does NOT cancel post-sleep countdown
        monitor1.RecordRouteOrConfigChange(At(190.1));
        Assert.Equal(new CallEndReason.SystemSleep(), monitor1.PendingAutoEnd?.Reason);

        clock1.Now = At(200);
        monitor1.Tick();
        Assert.Single(finalized1);
        Assert.Equal(new CallEndReason.SystemSleep(), finalized1[0].Reason);
        Assert.Equal(At(95), finalized1[0].EndedAt);

        // 2. Route change arrives right BEFORE didWake -> didWake STILL enters 10s countdown and finalizes at +10s!
        var clock2 = new MutableClock(At(0));
        using var monitor2 = new CallEndMonitor(
            tickIntervalSeconds: 60.0,
            nowProvider: () => clock2.Now,
            wakeOSAbsentChecker: (_, _) => true);
        List<(CallEndReason Reason, DateTimeOffset EndedAt)> finalized2 = [];
        monitor2.OnAutoFinalize = (reason, endedAt) => finalized2.Add((reason, endedAt));

        monitor2.Start(ZoomOrigin(), enabled: true, startedAt: At(0));
        monitor2.RecordAcceptedFinalSegment(
            new TranscriptSegment(AudioChannel.LocalMic, "Sounds good.", timestamp: At(110)));
        monitor2.RecordSystemWillSleep(At(120));
        monitor2.RecordRouteOrConfigChange(At(200.0));
        monitor2.RecordSystemDidWake(sleepDuration: 80, date: At(200.05));
        Assert.Equal(new CallEndReason.SystemSleep(), monitor2.PendingAutoEnd?.Reason);
        Assert.Equal(At(110), monitor2.PendingAutoEnd?.EffectiveEndedAt);

        clock2.Now = At(210.1);
        monitor2.Tick();
        Assert.Single(finalized2);
        Assert.Equal(new CallEndReason.SystemSleep(), finalized2[0].Reason);
        Assert.Equal(At(110), finalized2[0].EndedAt);

        // 3. Disabling auto-end mid-countdown cancels pendingAutoEnd and suppresses finalize
        var clock3 = new MutableClock(At(0));
        using var monitor3 = new CallEndMonitor(tickIntervalSeconds: 60.0, nowProvider: () => clock3.Now);
        List<PendingAutoEnd?> pending3 = [];
        var finalized3 = 0;
        monitor3.OnPendingAutoEndChanged = pending3.Add;
        monitor3.OnAutoFinalize = (_, _) => finalized3++;

        monitor3.Start(ZoomOrigin(), enabled: true, startedAt: At(0));
        var droppedZoom = ZoomSnapshot(running: false, cameraHot: false);
        clock3.Now = At(20);
        monitor3.RecordMonitoringSnapshot(droppedZoom);
        clock3.Now = At(30);
        monitor3.Tick();
        Assert.NotNull(monitor3.PendingAutoEnd);

        monitor3.SetEnabled(false);
        Assert.Null(monitor3.PendingAutoEnd);
        Assert.Null(pending3[^1]);

        // Advancing well past countdown expiry while disabled never finalizes
        clock3.Now = At(100);
        monitor3.Tick();
        Assert.Equal(0, finalized3);
        monitor3.Stop();
    }

    [Fact(DisplayName = "CallEndMonitor.recordTrackedAppTerminated clears stale OS presence so ticks and audio callbacks do not auto-cancel countdown")]
    public void MonitorTrackedAppTerminatedSurvivesTicksAndAudioLevels()
    {
        var clock = new MutableClock(At(0));
        using var monitor = new CallEndMonitor(tickIntervalSeconds: 60, nowProvider: () => clock.Now);
        List<PendingAutoEnd?> pendingUpdates = [];
        (CallEndReason Reason, DateTimeOffset EndedAt)? finalized = null;
        monitor.OnPendingAutoEndChanged = pendingUpdates.Add;
        monitor.OnAutoFinalize = (reason, endedAt) => finalized = (reason, endedAt);

        monitor.Start(ZoomOrigin(), enabled: true, startedAt: At(0));

        // Active Zoom snapshot sets cached trackedAnyInput = true
        clock.Now = At(20);
        monitor.RecordMonitoringSnapshot(ZoomSnapshot(running: true, cameraHot: true));

        // User quits Zoom before any dropped poll arrives
        clock.Now = At(25);
        monitor.RecordTrackedAppTerminated("us.zoom.xos", At(25));
        Assert.Equal(new CallEndReason.AppTerminated("Zoom"), monitor.PendingAutoEnd?.Reason);
        Assert.Equal(10, monitor.PendingAutoEnd?.SecondsRemaining);

        // Immediate ticks + audio level bursts before the next poll MUST NOT auto-cancel!
        for (var second = 26; second <= 34; second++)
        {
            clock.Now = At(second);
            monitor.RecordAudioLevel(AudioChannel.LocalMic, 0.4f, At(second));
            monitor.Tick();
            Assert.Equal(new CallEndReason.AppTerminated("Zoom"), monitor.PendingAutoEnd?.Reason);
        }

        // At t=35 (10s countdown elapsed), finalizes cleanly with .appTerminated
        clock.Now = At(35);
        monitor.Tick();
        Assert.Equal(new CallEndReason.AppTerminated("Zoom"), finalized?.Reason);
        Assert.DoesNotContain(pendingUpdates, p => p is null);
    }

    // MARK: - CallOrchestrator soft-pause / resume integration (plan 019)

    private static CallOrchestrator MakeOrchestrator(
        OrchestratorSandbox sandbox,
        SingleThreadContext ui,
        MutableClock clock,
        out CallEndMonitor monitor,
        FakeTranscriptionEngine? speech = null,
        FakeAudioCapture? audio = null)
    {
        sandbox.Configure(s =>
        {
            s.BackendChoice = AgentBackendChoice.CodexOnly;
            s.UseOnDeviceExtractor = false;
            s.UseAppleCalendar = false;
            s.AutoEndCalls = true;
            return s;
        });
        monitor = new CallEndMonitor(
            tickIntervalSeconds: 60.0,
            nowProvider: () => clock.Now,
            wakeOSAbsentChecker: (_, _) => true,
            log: sandbox.Logger);
        return sandbox.Make(ui, speech, audio: audio, monitor: monitor, now: () => clock.Now);
    }

    private static ActiveCallMonitoringSnapshot TrackedSnapshot(string key, string name, bool dedicated, bool output = false) => new(
        TrackedFamilyKey: key,
        TrackedFamilyName: name,
        TrackedFamilyIsDedicated: dedicated,
        TrackedAnyInput: false,
        TrackedAnyOutput: output,
        CameraHot: false,
        OtherActiveCall: null,
        IsCoreAudioError: false);

    private static TranscriptionUpdate Heard(AudioChannel channel, string text, double seconds, bool isFinal = true) =>
        new(channel, text, isFinal, At(seconds));

    [Fact(DisplayName = "CallOrchestrator.handleTranscriptionUpdate ignores late callbacks whenever state != .active")]
    public Task OrchestratorIgnoresLateTranscriptionCallbacksWhenNotActive() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = new OrchestratorSandbox();
        var clock = new MutableClock(At(0));
        var orchestrator = MakeOrchestrator(sandbox, ui, clock, out _);

        foreach (var nonActiveState in new[] { CallSessionState.Idle, CallSessionState.Starting, CallSessionState.Finishing })
        {
            orchestrator.State = nonActiveState;
            orchestrator.HandleTranscriptionUpdate(Heard(AudioChannel.RemoteSystem, "Late final segment", 5));
            orchestrator.HandleTranscriptionUpdate(Heard(AudioChannel.LocalMic, "Late volatile", 6, isFinal: false));
            Assert.Empty(orchestrator.Transcript);
            Assert.Empty(orchestrator.VolatileLocalText);
            Assert.Empty(orchestrator.VolatileRemoteText);
            Assert.Empty(await orchestrator.ContextStore.AllSegments());
        }
    });

    [Fact(DisplayName = "CallOrchestrator soft-pause stages segments & echo removals, gates LLM dispatch, and flushes with 0 lost words on Keep Listening")]
    public Task OrchestratorSoftPauseStagingAndKeepListeningFlush() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = new OrchestratorSandbox();
        var clock = new MutableClock(At(0));
        var orchestrator = MakeOrchestrator(sandbox, ui, clock, out var monitor);

        var observedPendingEvents = new List<PendingAutoEnd?>();
        orchestrator.OnPendingAutoEndChanged = observedPendingEvents.Add;

        await orchestrator.StartSessionAsync("Zoom", ZoomOrigin(), enableAudioCapture: false);
        Assert.Equal("us.zoom.xos", orchestrator.TrackedFamilyKey);

        // Commit an initial remote segment and a local mic echo of a remote sentence
        clock.Now = At(20);
        orchestrator.HandleTranscriptionUpdate(Heard(AudioChannel.RemoteSystem, "Let's review Q4 launch dates.", 20));
        clock.Now = At(25);
        orchestrator.HandleTranscriptionUpdate(Heard(AudioChannel.LocalMic, "Can we push the Q4 launch date to November?", 25));
        // Yield briefly so the contextStore Tasks commit the initial two segments
        await Task.Delay(50);
        Assert.Equal(2, orchestrator.Transcript.Count);
        var committedEchoID = orchestrator.Transcript[1].Id;

        // Trigger Path 1B soft-pause countdown (drop at t=26, enter countdown at t=36)
        var droppedZoom = TrackedSnapshot("us.zoom.xos", "Zoom", dedicated: true);
        clock.Now = At(26);
        orchestrator.HandleCallMonitoringSnapshot(droppedZoom);
        clock.Now = At(36);
        monitor.Tick();

        Assert.Equal(CallSessionState.Active, orchestrator.State);
        Assert.Equal(new CallEndReason.OsCallEnded("Zoom"), orchestrator.PendingAutoEnd?.Reason);
        Assert.Null(orchestrator.DebounceTask);

        // Verify research dispatch & debounce are paused during soft-pause
        orchestrator.DispatchResearchWorker("Q4 launch date", "Should be gated");
        Assert.Empty(orchestrator.ActiveResearchTasks);

        // Incoming clean remote echo-replacement + fresh speech during countdown are staged without mutating
        // the committed transcript yet
        clock.Now = At(28);
        orchestrator.HandleTranscriptionUpdate(Heard(AudioChannel.RemoteSystem, "Can we push the Q4 launch date to November?", 28));
        clock.Now = At(37);
        orchestrator.HandleTranscriptionUpdate(Heard(AudioChannel.LocalMic, "Wait, I still have one more question about pricing.", 37));

        Assert.Equal(2, orchestrator.Transcript.Count); // committed transcript untouched while pending
        Assert.Contains(committedEchoID, orchestrator.PendingGraceEchoRemovals);
        Assert.Equal(2, orchestrator.PendingGraceSegments.Count);

        // User clicks [Keep Listening] -> flushes grace buffer & applies echo removal with 0 lost words
        orchestrator.KeepListening();
        await Task.Delay(50);

        Assert.Null(orchestrator.PendingAutoEnd);
        Assert.Empty(orchestrator.PendingGraceSegments);
        Assert.Empty(orchestrator.PendingGraceEchoRemovals);
        Assert.NotEmpty(observedPendingEvents);
        Assert.Null(observedPendingEvents[^1]);

        // Echo segment removed, 2 staged segments flushed -> total 3 clean segments in both transcript & contextStore
        Assert.Equal(3, orchestrator.Transcript.Count);
        Assert.DoesNotContain(orchestrator.Transcript, s => s.Id == committedEchoID);
        Assert.Equal(AudioChannel.RemoteSystem, orchestrator.Transcript[1].Channel);
        Assert.Equal("Wait, I still have one more question about pricing.", orchestrator.Transcript[2].Text);

        var storedSegments = await orchestrator.ContextStore.AllSegments();
        Assert.Equal(3, storedSegments.Count);
        Assert.DoesNotContain(storedSegments, s => s.Id == committedEchoID);
        Assert.Equal("Wait, I still have one more question about pricing.", storedSegments[^1].Text);

        await orchestrator.StopSessionAndExportAsync();
        Assert.Equal(CallSessionState.Idle, orchestrator.State);
    });

    [Fact(DisplayName = "CallOrchestrator auto-finalize discards grace noise, clamps endedAt, and populates autoEndReasonLabel")]
    public Task OrchestratorAutoFinalizeDiscardsNoiseAndClampsTimestamp() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = new OrchestratorSandbox();
        var clock = new MutableClock(At(0));
        var orchestrator = MakeOrchestrator(sandbox, ui, clock, out var monitor);

        await orchestrator.StartSessionAsync("Zoom", ZoomOrigin(), enableAudioCapture: false);

        // Last real call speech at t=25
        clock.Now = At(25);
        orchestrator.HandleTranscriptionUpdate(Heard(AudioChannel.RemoteSystem, "Thanks everyone, see you Monday!", 25));
        await Task.Delay(50);

        // Zoom drops at t=30 -> enters countdown at t=40 with effectiveEndedAt = t=25
        clock.Now = At(30);
        orchestrator.HandleCallMonitoringSnapshot(TrackedSnapshot("us.zoom.xos", "Zoom", dedicated: true));
        clock.Now = At(40);
        monitor.Tick();
        Assert.Equal(At(25), orchestrator.PendingAutoEnd?.EffectiveEndedAt);

        // Post-hangup YouTube/room noise arrives during countdown at t=43 -> staged only
        clock.Now = At(43);
        orchestrator.HandleTranscriptionUpdate(Heard(AudioChannel.RemoteSystem, "Hey guys welcome back to my YouTube channel!", 43));
        Assert.Single(orchestrator.PendingGraceSegments);
        Assert.Single(orchestrator.Transcript);

        // Confirm auto-end now -> discards post-hangup noise and clamps endedAt to t=25
        clock.Now = At(44);
        await orchestrator.ConfirmAutoEndNowAsync();

        Assert.Equal(CallSessionState.Idle, orchestrator.State);
        Assert.Null(orchestrator.PendingAutoEnd);
        Assert.Empty(orchestrator.PendingGraceSegments);
        Assert.Single(orchestrator.Transcript);
        Assert.DoesNotContain(orchestrator.Transcript, s => s.Text.Contains("YouTube", StringComparison.Ordinal));

        var report = Assert.NotNull(orchestrator.LastReport);
        Assert.Equal(At(25), report.EndedAt);
        Assert.Equal("AUTO-SAVED · Zoom ended", report.AutoEndReasonLabel);

        var exportedMarkdown = await File.ReadAllTextAsync(report.MarkdownPath);
        Assert.Contains("Thanks everyone, see you Monday!", exportedMarkdown, StringComparison.Ordinal);
        Assert.DoesNotContain("YouTube", exportedMarkdown, StringComparison.Ordinal);
    });

    [Fact(DisplayName = "CallOrchestrator.resumeLastSession preserves state, forces persistent coach re-seed after prewarm, respects 15m TTL, and overwrites existingPath")]
    public Task OrchestratorResumePreservesStateReseedsCoachAndOverwritesMarkdown() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = new OrchestratorSandbox();
        var clock = new MutableClock(At(0));
        var orchestrator = MakeOrchestrator(sandbox, ui, clock, out _);

        await orchestrator.StartSessionAsync("Northwind Review", ZoomOrigin(), enableAudioCapture: false);

        var calendarMeeting = new CalendarMeetingContext(
            title: "Northwind Quarterly Review",
            calendarName: "Work",
            startDate: At(0),
            endDate: At(30 * 60),
            attendees: new[] { new CalendarAttendee("Jordan Rivera", "jordan@northwind.io", isCurrentUser: false) },
            hasVideoConferenceLink: true);
        orchestrator.ActiveCalendarMeeting = calendarMeeting;

        var dossier = new CallDossier(
            "Northwind Quarterly Review",
            attendees: new[] { "Jordan Rivera" },
            summary: "Reviewing Q4 enterprise rollout",
            keyFacts: new[] { "Target launch is October 15" });
        orchestrator.Dossier = dossier;
        await orchestrator.ContextStore.SetDossier(dossier);

        var docLink = new CardLink("Rollout Spec", "https://docs.google.com/document/d/spec/edit", LinkKind.GoogleDoc);
        orchestrator.ReferencedLinks = [docLink];
        _ = await orchestrator.ContextStore.RegisterLinks([docLink]);

        var savedTip = new TipCard(TipKind.Research, "Northwind Contract", ["Annual renewal in Q4"], priority: TipPriority.High);
        orchestrator.InsertTip(savedTip);

        clock.Now = At(30);
        orchestrator.HandleTranscriptionUpdate(Heard(AudioChannel.RemoteSystem, "Before pause: let's confirm the October 15 launch.", 30));
        await Task.Delay(50);

        // Simulate persistent coach already having received dossier & links before premature stop
        var initialPeek = await orchestrator.ContextStore.PeekDeltaContextForPersistentCoach();
        Assert.Contains("Northwind Quarterly Review", initialPeek.Text, StringComparison.Ordinal);
        await orchestrator.ContextStore.CommitPersistentCoachCursor(initialPeek.Snapshot);
        Assert.Empty((await orchestrator.ContextStore.PeekDeltaContextForPersistentCoach()).Text);

        // Premature stop at t=60
        clock.Now = At(60);
        await orchestrator.StopSessionAndExportAsync(At(30), new CallEndReason.OsCallEnded("Zoom"));
        Assert.Equal(CallSessionState.Idle, orchestrator.State);

        var firstReport = Assert.NotNull(orchestrator.LastReport);
        var firstPath = firstReport.MarkdownPath;
        Assert.True(orchestrator.CanResumeLastSession);

        // 15-minute TTL check
        clock.Now = At(60 + (16 * 60));
        Assert.False(orchestrator.CanResumeLastSession);
        clock.Now = At(60 + (2 * 60));
        Assert.True(orchestrator.CanResumeLastSession);

        // Resume session
        await orchestrator.ResumeLastSessionAsync();
        Assert.Equal(CallSessionState.Active, orchestrator.State);
        Assert.Null(orchestrator.LastReport);
        Assert.Equal(At(0), orchestrator.StartedAt);
        Assert.Equal("Northwind Review", orchestrator.ActiveCallName);
        Assert.Equal(dossier, orchestrator.Dossier);
        Assert.Contains(orchestrator.Tips, t => t.Id == savedTip.Id);
        Assert.Equal([docLink], orchestrator.ReferencedLinks);
        Assert.Equal(calendarMeeting, orchestrator.ActiveCalendarMeeting);
        Assert.Single(orchestrator.Transcript);
        Assert.Equal(ZoomOrigin(), orchestrator.SessionOrigin);

        // Even if prewarm already started the subprocess, the forced re-seed restores full context and the tail
        Assert.True(orchestrator.ForceCoachContextReseed);
        var existingTail = await orchestrator.ContextStore.AllSegments();
        var prepared = await orchestrator.PreparePersistentCoachContextUpdateAsync(
            needsFreshFromProcess: false,
            genBefore: 1,
            tail: existingTail);
        Assert.True(prepared.NeedsFresh);
        Assert.Contains("Northwind Quarterly Review", prepared.NewContextUpdates, StringComparison.Ordinal);
        Assert.Contains("Rollout Spec", prepared.NewContextUpdates, StringComparison.Ordinal);
        Assert.Contains("## Recent Transcript", prepared.NewContextUpdates, StringComparison.Ordinal);
        Assert.Contains("Before pause: let's confirm the October 15 launch.", prepared.NewContextUpdates, StringComparison.Ordinal);

        // Speak after resume and stop cleanly -> MUST overwrite firstPath instead of creating (2).md
        clock.Now = At(210);
        orchestrator.HandleTranscriptionUpdate(Heard(AudioChannel.LocalMic, "After resume: yes, October 15 is locked in.", 210));
        await Task.Delay(50);

        clock.Now = At(220);
        await orchestrator.StopSessionAndExportAsync();
        Assert.Equal(CallSessionState.Idle, orchestrator.State);

        var secondReport = Assert.NotNull(orchestrator.LastReport);
        Assert.Equal(firstPath, secondReport.MarkdownPath);
        Assert.Equal(At(0), secondReport.StartedAt);

        Assert.Single(Directory.GetFiles(sandbox.ExportDirectory, "*.md"));

        var finalMarkdown = await File.ReadAllTextAsync(firstPath);
        Assert.Contains("Before pause: let's confirm the October 15 launch.", finalMarkdown, StringComparison.Ordinal);
        Assert.Contains("After resume: yes, October 15 is locked in.", finalMarkdown, StringComparison.Ordinal);

        // Synced report or clearSession disables resume
        orchestrator.LastReport = orchestrator.LastReport!.Value with { SyncedWithAgent = true };
        Assert.False(orchestrator.CanResumeLastSession);
        orchestrator.LastReport = orchestrator.LastReport!.Value with { SyncedWithAgent = false };
        Assert.True(orchestrator.CanResumeLastSession);
        orchestrator.ClearSession();
        Assert.False(orchestrator.CanResumeLastSession);
        Assert.Null(orchestrator.ActiveCalendarMeeting);
    });

    [Fact(DisplayName = "CallOrchestrator preserves clamped endedAt and autoEndReason if manual stop races with queued auto-finalize")]
    public Task OrchestratorPreservesClampedFinalizeOnManualStopRace() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = new OrchestratorSandbox();
        var clock = new MutableClock(At(0));
        var orchestrator = MakeOrchestrator(sandbox, ui, clock, out var monitor);

        await orchestrator.StartSessionAsync("Zoom", ZoomOrigin(), enableAudioCapture: false);

        clock.Now = At(20);
        orchestrator.HandleTranscriptionUpdate(Heard(AudioChannel.RemoteSystem, "Great call, bye everyone!", 20));
        await Task.Delay(50);

        // Trigger instant app-quit countdown and let countdown expire -> queues the auto-finalize task
        clock.Now = At(25);
        orchestrator.HandleTrackedAppTerminated("us.zoom.xos");
        clock.Now = At(35);
        monitor.Tick();
        Assert.True(orchestrator.IsPendingAutoFinalize);

        // Simulate user clicking manual End BEFORE the queued auto-finalize task runs
        clock.Now = At(40);
        await orchestrator.StopSessionAndExportAsync();
        Assert.Equal(CallSessionState.Idle, orchestrator.State);

        var report = Assert.NotNull(orchestrator.LastReport);
        Assert.Equal(At(20), report.EndedAt);
        Assert.Equal("AUTO-SAVED · Zoom closed", report.AutoEndReasonLabel);
    });

    [Fact(DisplayName = "CallOrchestrator auto-finalize prunes post-hangup segments committed during pre-countdown debounce from transcript and contextStore")]
    public Task OrchestratorPrunesPostHangupDebounceSegmentsBeforeExport() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = new OrchestratorSandbox();
        var clock = new MutableClock(At(0));
        var orchestrator = MakeOrchestrator(sandbox, ui, clock, out var monitor);

        await orchestrator.StartSessionAsync(
            "Chrome (Web Call)",
            new SessionOrigin.AutoDetected("com.google.Chrome", "Chrome (Web Call)", false),
            enableAudioCapture: false);

        // Real call speech at t=25
        clock.Now = At(25);
        orchestrator.HandleTranscriptionUpdate(Heard(AudioChannel.RemoteSystem, "Sounds great, talk next week!", 25));
        await Task.Delay(50);

        // Meet ends at t=30 (both input & output drop), starting debounce with effectiveEndedAt = t=25
        clock.Now = At(30);
        orchestrator.HandleCallMonitoringSnapshot(TrackedSnapshot("com.google.Chrome", "Chrome (Web Call)", dedicated: false));

        // YouTube starts playing at t=33 during the pre-countdown debounce window; nothing is pending yet,
        // so this segment is committed
        clock.Now = At(33);
        orchestrator.HandleCallMonitoringSnapshot(TrackedSnapshot("com.google.Chrome", "Chrome (Web Call)", dedicated: false, output: true));
        orchestrator.HandleTranscriptionUpdate(Heard(AudioChannel.RemoteSystem, "Sponsor segment from a YouTube video during debounce!", 33));
        await Task.Delay(50);
        Assert.Equal(2, orchestrator.Transcript.Count);

        // Debounce finishes at t=48 -> enters countdown clamped to t=25
        clock.Now = At(48);
        monitor.Tick();
        Assert.Equal(At(25), orchestrator.PendingAutoEnd?.EffectiveEndedAt);

        // Finalize -> MUST prune the t=33 segment from transcript, contextStore, and Markdown
        clock.Now = At(49);
        await orchestrator.ConfirmAutoEndNowAsync();
        Assert.Equal(CallSessionState.Idle, orchestrator.State);
        Assert.Single(orchestrator.Transcript);
        Assert.DoesNotContain(orchestrator.Transcript, s => s.Text.Contains("YouTube", StringComparison.Ordinal));

        var stored = await orchestrator.ContextStore.AllSegments();
        Assert.Single(stored);
        Assert.DoesNotContain(stored, s => s.Text.Contains("YouTube", StringComparison.Ordinal));

        var report = Assert.NotNull(orchestrator.LastReport);
        Assert.Equal(At(25), report.EndedAt);
        var markdown = await File.ReadAllTextAsync(report.MarkdownPath);
        Assert.Contains("Sounds great, talk next week!", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("YouTube", markdown, StringComparison.Ordinal);
    });

    private sealed class GatedInspector : IAudioProcessInspecting
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task CaptureStarted => _started.Task;

        public void ReleaseCapture() => _release.TrySetResult();

        public async Task<AudioInspectionSnapshot> CaptureSnapshotAsync()
        {
            _started.TrySetResult();
            await _release.Task;
            return new AudioInspectionSnapshot([new(99, "zoom.exe", true, true)], CameraHot: true);
        }
    }

    [Fact(DisplayName = "CallDetector discards in-flight pre-quit poll snapshot when tracked app terminates mid-poll")]
    public async Task DetectorDiscardsStaleInFlightPollOnAppTermination()
    {
        var inspector = new GatedInspector();
        using var detector = new CallDetector(inspector, pollIntervalSeconds: 60);
        detector.SetMode(new CallDetectorMode.ActiveMonitoring("us.zoom.xos"));

        List<ActiveCallMonitoringSnapshot> receivedSnapshots = [];
        List<string> terminatedFamilies = [];
        detector.OnMonitoringSnapshot = receivedSnapshots.Add;
        detector.OnTrackedAppTerminated = terminatedFamilies.Add;

        var pollTask = detector.PollOnceAsync();
        await inspector.CaptureStarted;

        // App quits while PollOnceAsync() is awaiting capture
        detector.HandleApplicationTerminated("zoom.exe");
        inspector.ReleaseCapture();
        await pollTask;

        Assert.Equal(["us.zoom.xos"], terminatedFamilies);
        Assert.Empty(receivedSnapshots);
    }
}
