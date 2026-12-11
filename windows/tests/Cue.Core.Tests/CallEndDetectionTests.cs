// Ported from macos/Tests/CueCoreTests/CallEndDetectionTests.swift @ upstream 3c93cab

using Cue.Core.Audio;
using Cue.Core.Models;

namespace Cue.Core.Tests;

public class CallEndDetectionTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_750_000_000);

    private static readonly CallEndTransition None = new CallEndTransition.None();
    private static readonly CallEndTransition Cancel = new CallEndTransition.CancelPendingAutoEnd();

    private static DateTimeOffset At(double seconds) => T0.AddSeconds(seconds);

    // MARK: - FarewellDetector & SpeechTextChangeTracker

    [Fact(DisplayName = "FarewellDetector promotes bilateral strong+strong and strong+soft within 20s and respects window expiry")]
    public void FarewellBilateralAndUnilateral()
    {
        var detector = new FarewellDetector();
        Assert.Equal(FarewellState.None, detector.State);

        // Single strong farewell -> unilateral
        var s1 = detector.Record(AudioChannel.RemoteSystem, "Alright, see you next week!", At(10));
        Assert.Equal(FarewellState.Unilateral(AudioChannel.RemoteSystem, At(10)), s1);

        // Opposite channel strong farewell within 20s -> bilateral
        var s2 = detector.Record(AudioChannel.LocalMic, "Sounds good, talk soon!", At(18));
        Assert.Equal(FarewellState.Bilateral(At(18)), s2);

        // Soft wrap-up followed by opposite-channel strong farewell within 20s -> bilateral
        var softThenStrong = new FarewellDetector();
        Assert.Equal(FarewellState.None, softThenStrong.Record(AudioChannel.LocalMic, "That's all from me, thanks everyone.", At(100)));
        Assert.Equal(
            FarewellState.Bilateral(At(119)),
            softThenStrong.Record(AudioChannel.RemoteSystem, "Have a great weekend!", At(119)));

        // Strong farewell followed by opposite-channel soft wrap-up within 20s -> bilateral
        var strongThenSoft = new FarewellDetector();
        Assert.Equal(
            FarewellState.Unilateral(AudioChannel.RemoteSystem, At(200)),
            strongThenSoft.Record(AudioChannel.RemoteSystem, "Gotta run, take care!", At(200)));
        Assert.Equal(
            FarewellState.Bilateral(At(215)),
            strongThenSoft.Record(AudioChannel.LocalMic, "Appreciate your time, I'll send the notes.", At(215)));

        // Soft + soft alone stays .none
        var softOnly = new FarewellDetector();
        Assert.Equal(FarewellState.None, softOnly.Record(AudioChannel.RemoteSystem, "Let's wrap up.", At(300)));
        Assert.Equal(FarewellState.None, softOnly.Record(AudioChannel.LocalMic, "Nothing else from me.", At(305)));

        // Opposite-channel strong farewell outside 20s window stays unilateral on the newer channel
        var expired = new FarewellDetector();
        Assert.Equal(
            FarewellState.Unilateral(AudioChannel.RemoteSystem, At(400)),
            expired.Record(AudioChannel.RemoteSystem, "Bye!", At(400)));
        Assert.Equal(
            FarewellState.Unilateral(AudioChannel.LocalMic, At(425)),
            expired.Record(AudioChannel.LocalMic, "Bye!", At(425)));
    }

    [Fact(DisplayName = "FarewellDetector rejects mid-sentence quotes while allowing long utterances ending with a farewell")]
    public void FarewellMidSentenceQuoteRejection()
    {
        // Exact mid-sentence quote example from plan/brief
        Assert.Equal(FarewellUtteranceKind.None, FarewellDetector.Classify("Before we say goodbye to v1"));
        Assert.Equal(
            FarewellUtteranceKind.None,
            FarewellDetector.Classify("So before we say goodbye to v1 let's check every billing endpoint and migration script"));
        Assert.Equal(FarewellUtteranceKind.None, FarewellDetector.Classify("He said goodbye and walked out of the meeting"));
        Assert.Equal(FarewellUtteranceKind.None, FarewellDetector.Classify("Don't say goodbye yet we have two slides left"));
        Assert.Equal(FarewellUtteranceKind.None, FarewellDetector.Classify("Before we wrap up let's check the Q3 forecast"));

        // Long (>10 tokens) utterance with strong farewell in the middle -> rejected
        Assert.Equal(
            FarewellUtteranceKind.None,
            FarewellDetector.Classify("Well bye is what our customer wrote yesterday when they asked us about the enterprise renewal timeline"));

        // Long (>10 tokens) utterance with strong farewell in final 4 tokens -> accepted
        Assert.Equal(
            FarewellUtteranceKind.StrongFarewell,
            FarewellDetector.Classify("Awesome I will send over the updated contract tonight and have a great weekend"));

        // Short natural farewells -> accepted
        Assert.Equal(FarewellUtteranceKind.StrongFarewell, FarewellDetector.Classify("Bye bye!"));
        Assert.Equal(FarewellUtteranceKind.StrongFarewell, FarewellDetector.Classify("Catch you later!"));
        Assert.Equal(FarewellUtteranceKind.StrongFarewell, FarewellDetector.Classify("Got to run, see ya."));
    }

    [Fact(DisplayName = "FarewellDetector invalidates instantly on substantive speech and protects against local-only 'bye honey'")]
    public void FarewellInvalidationAndLocalOnlyProtection()
    {
        // 1. Local says "bye honey" in the room while remote continues talking -> instant invalidation
        var roomDetector = new FarewellDetector();
        Assert.Equal(
            FarewellState.Unilateral(AudioChannel.LocalMic, At(50)),
            roomDetector.Record(AudioChannel.LocalMic, "Bye honey", At(50)));
        Assert.Equal(
            FarewellState.None,
            roomDetector.Record(AudioChannel.RemoteSystem, "So looking at the Q3 numbers revenue grew eighteen percent.", At(53)));

        // 2. Early attendee drop: bilateral farewell followed by remaining attendees continuing
        var earlyDrop = new FarewellDetector();
        _ = earlyDrop.Record(AudioChannel.RemoteSystem, "Gotta run, bye everyone!", At(100));
        Assert.Equal(
            FarewellState.Bilateral(At(102)),
            earlyDrop.Record(AudioChannel.LocalMic, "See you tomorrow!", At(102)));
        // Short backchannel does NOT invalidate
        Assert.Equal(FarewellState.Bilateral(At(102)), earlyDrop.Record(AudioChannel.RemoteSystem, "You too", At(104)));
        Assert.Equal(FarewellState.Bilateral(At(102)), earlyDrop.Record(AudioChannel.LocalMic, "Yeah thanks", At(105)));
        // Substantive non-farewell segment immediately clears back to .none
        Assert.Equal(
            FarewellState.None,
            earlyDrop.Record(AudioChannel.RemoteSystem, "Okay now that Sarah dropped let's review pricing.", At(108)));

        // 3. Even if FarewellDetector didn't get a final segment yet, CallEndStateMachine ignores
        // `.unilateral(.localMic)` when remote speech continued afterwards.
        var sm = new CallEndStateMachine(new SessionOrigin.Manual(), At(0));
        var baseSnap = new CallEndSignalSnapshot(
            lastRemoteSpeechAt: At(65),
            lastLocalSpeechAt: At(62),
            lastSubstantiveSpeechAt: At(65),
            remoteSegmentCount: 3,
            totalSegmentCount: 5,
            farewellState: FarewellState.Unilateral(AudioChannel.LocalMic, At(62)));
        // 40s after farewell (would exceed Path 2B 35s if local unilateral were trusted),
        // but lastRemoteSpeechAt (65) > farewellAt (62) so Path 2B must NOT trigger!
        Assert.Equal(None, sm.Evaluate(At(106), baseSnap));
    }

    [Fact(DisplayName = "SpeechTextChangeTracker filters empty/duplicate volatile text and detects changes per channel")]
    public void SpeechTextChangeTrackerBehavior()
    {
        var tracker = new SpeechTextChangeTracker();

        // Punctuation-only returns false
        Assert.False(tracker.Record(AudioChannel.RemoteSystem, "... !?"));
        // First real volatile emission returns true
        Assert.True(tracker.Record(AudioChannel.RemoteSystem, "Hello there"));
        // Duplicate volatile emission (case/punctuation change only) returns false
        Assert.False(tracker.Record(AudioChannel.RemoteSystem, "hello, there!"));
        // Channels are tracked independently
        Assert.True(tracker.Record(AudioChannel.LocalMic, "Hello there"));
        // New words on remote returns true
        Assert.True(tracker.Record(AudioChannel.RemoteSystem, "Hello there everyone"));
        // Finalization matching last volatile returns false and clears volatile buffer
        Assert.False(tracker.Record(AudioChannel.RemoteSystem, "Hello there everyone.", isFinal: true));
        // Subsequent fresh utterance with identical text returns true
        Assert.True(tracker.Record(AudioChannel.RemoteSystem, "Hello there everyone"));
    }

    // MARK: - CalendarEndPrior

    [Fact(DisplayName = "CalendarEndPrior computes mid-meeting, end-window, overtime, and ineligible multipliers accurately")]
    public void CalendarEndPriorMultipliers()
    {
        var meeting = new CalendarMeetingTiming(
            startDate: At(0),
            endDate: At(30 * 60),
            isAllDay: false,
            hasExternalAttendees: true,
            hasVideoConferenceLink: false);

        // Mid-meeting (dt = -10m < -5m) -> 1.25
        Assert.Equal(1.25, CalendarEndPrior.Multiplier(meeting, At(20 * 60)));
        Assert.False(CalendarEndPrior.IsNearScheduledEnd(meeting, At(20 * 60)));

        // End window boundaries: -5m, 0m, +10m -> 0.75
        Assert.Equal(0.75, CalendarEndPrior.Multiplier(meeting, At(25 * 60)));
        Assert.Equal(0.75, CalendarEndPrior.Multiplier(meeting, At(30 * 60)));
        Assert.Equal(0.75, CalendarEndPrior.Multiplier(meeting, At(40 * 60)));
        Assert.True(CalendarEndPrior.IsNearScheduledEnd(meeting, At(30 * 60)));

        // Overtime (dt = +12m > +10m) -> 0.85
        Assert.Equal(0.85, CalendarEndPrior.Multiplier(meeting, At(42 * 60)));
        Assert.False(CalendarEndPrior.IsNearScheduledEnd(meeting, At(42 * 60)));

        // Ineligible: all-day event -> 1.0
        var allDay = new CalendarMeetingTiming(
            startDate: At(0),
            endDate: At(24 * 3600),
            isAllDay: true,
            hasExternalAttendees: true,
            hasVideoConferenceLink: true);
        Assert.Equal(1.0, CalendarEndPrior.Multiplier(allDay, At(12 * 3600)));

        // Ineligible: solo focus block (no external attendees & no video conference link) -> 1.0
        var focusBlock = new CalendarMeetingTiming(
            startDate: At(0),
            endDate: At(60 * 60),
            isAllDay: false,
            hasExternalAttendees: false,
            hasVideoConferenceLink: false);
        Assert.Equal(1.0, CalendarEndPrior.Multiplier(focusBlock, At(59 * 60)));

        // Ineligible: outside 10..180m duration -> 1.0
        var tooShort = new CalendarMeetingTiming(
            startDate: At(0),
            endDate: At(5 * 60),
            isAllDay: false,
            hasExternalAttendees: false,
            hasVideoConferenceLink: true);
        var tooLong = new CalendarMeetingTiming(
            startDate: At(0),
            endDate: At(240 * 60),
            isAllDay: false,
            hasExternalAttendees: true,
            hasVideoConferenceLink: true);
        Assert.Equal(1.0, CalendarEndPrior.Multiplier(tooShort, At(5 * 60)));
        Assert.Equal(1.0, CalendarEndPrior.Multiplier(tooLong, At(240 * 60)));
        Assert.Equal(1.0, CalendarEndPrior.Multiplier(null, At(0)));
    }

    // MARK: - AdaptiveRMSActivityGate

    [Fact(DisplayName = "AdaptiveRMSActivityGate adapts to steady noise floors, rejects brief spikes, and detects >=300ms bursts")]
    public void AdaptiveRMSActivityGateBehavior()
    {
        var gate = new AdaptiveRMSActivityGate();

        // Steady quiet ambient noise (0.02) over 2s -> never active
        for (var step = 0; step < 20; step++)
        {
            var active = gate.Ingest(0.02f, At(step * 0.1));
            Assert.False(active);
        }

        // Transient 100ms click spike (0.60) -> too short (<300ms), never active
        Assert.False(gate.Ingest(0.60f, At(2.1)));
        Assert.False(gate.Ingest(0.60f, At(2.2)));
        Assert.False(gate.Ingest(0.02f, At(2.3)));

        // Sustained 400ms speech burst (0.25) -> triggers at >= 300ms
        Assert.False(gate.Ingest(0.25f, At(3.0)));
        Assert.False(gate.Ingest(0.25f, At(3.1)));
        Assert.False(gate.Ingest(0.25f, At(3.2)));
        Assert.True(gate.Ingest(0.25f, At(3.3)));
        Assert.True(gate.Ingest(0.25f, At(3.4)));

        // Drops back to quiet -> immediately inactive
        Assert.False(gate.Ingest(0.02f, At(3.5)));

        // Steady fan turns on (0.12) and persists > 5s -> floor adapts and gate settles back to false
        for (var step = 0; step < 65; step++)
        {
            _ = gate.Ingest(0.12f, At(4.0 + (step * 0.1)));
        }

        Assert.False(gate.IsActive);
        Assert.True(gate.NoiseFloor >= 0.11);
    }

    // MARK: - Dedicated Apps (Zoom / FaceTime)

    [Fact(DisplayName = "Zoom/FaceTime clean hangup respects 15s grace, debounces 10s, counts down 15s, and clamps endedAt")]
    public void ZoomCleanHangup()
    {
        var sm = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true),
            At(0));

        // Active during startup grace with speech at t=10
        var activeSnap = new CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            cameraHot: false,
            lastRemoteSpeechAt: At(10),
            lastLocalSpeechAt: At(12),
            lastSubstantiveSpeechAt: At(12),
            remoteSegmentCount: 1,
            totalSegmentCount: 2);
        Assert.Equal(None, sm.Evaluate(At(10), activeSnap));

        // Even if Zoom drops at t=12 (inside 15s startup grace), grace holds!
        var endedSnap = activeSnap;
        endedSnap.TrackedAnyInput = false;
        endedSnap.TrackedAnyOutput = false;
        Assert.Equal(None, sm.Evaluate(At(14), endedSnap));

        // At t=20 (past grace), Zoom is active with final speech at t=25
        var activeAt25 = activeSnap;
        activeAt25.LastRemoteSpeechAt = At(25);
        activeAt25.LastSubstantiveSpeechAt = At(25);
        Assert.Equal(None, sm.Evaluate(At(25), activeAt25));

        // Hangup at t=30 -> suspectEnding for 10s
        var hangupSnap = activeAt25;
        hangupSnap.TrackedAnyInput = false;
        hangupSnap.TrackedAnyOutput = false;
        Assert.Equal(None, sm.Evaluate(At(30), hangupSnap));
        Assert.Equal(None, sm.Evaluate(At(39), hangupSnap));

        // At t=40 (10s debounce complete) -> enters 15s countdown with effectiveEndedAt = t=25
        var entered = sm.Evaluate(At(40), hangupSnap);
        CallEndReason expectedReason = new CallEndReason.OsCallEnded("Zoom");
        Assert.Equal("AUTO-SAVED \u00B7 Zoom ended", expectedReason.BadgeLabel);
        Assert.Equal(
            new CallEndTransition.EnterPendingAutoEnd(
                new PendingAutoEnd(
                    reason: expectedReason,
                    secondsRemaining: 15,
                    totalSeconds: 15,
                    effectiveEndedAt: At(25),
                    sourceAppName: "Zoom",
                    nextCallAppName: null)),
            entered);

        // Countdown tick at t=41 -> 14s remaining
        Assert.Equal(
            new CallEndTransition.UpdatePendingAutoEnd(
                new PendingAutoEnd(
                    reason: expectedReason,
                    secondsRemaining: 14,
                    totalSeconds: 15,
                    effectiveEndedAt: At(25),
                    sourceAppName: "Zoom",
                    nextCallAppName: null)),
            sm.Evaluate(At(41), hangupSnap));

        // Countdown hits 0 at t=55 -> finalizes at t=25 (last committed speech, clamped <= suspectEnteredAt t=30)
        Assert.Equal(
            new CallEndTransition.FinalizeCall(expectedReason, At(25)),
            sm.Evaluate(At(55), hangupSnap));
    }

    [Fact(DisplayName = "Path 1A bilateral farewell + OS drop uses 4s debounce and 10s countdown; app termination fires immediately")]
    public void Path1AAndAppTermination()
    {
        var sm = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "com.apple.FaceTime", AppName: "FaceTime", IsDedicated: true),
            At(0));

        var farewellSnap = new CallEndSignalSnapshot(
            trackedFamilyKey: "com.apple.FaceTime",
            trackedFamilyName: "FaceTime",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            lastRemoteSpeechAt: At(40),
            lastLocalSpeechAt: At(42),
            lastSubstantiveSpeechAt: At(38),
            remoteSegmentCount: 2,
            totalSegmentCount: 4,
            farewellState: FarewellState.Bilateral(At(42)));

        Assert.Equal(None, sm.Evaluate(At(43), farewellSnap));
        Assert.Equal(None, sm.Evaluate(At(46), farewellSnap));

        var entered = sm.Evaluate(At(47), farewellSnap);
        Assert.Equal(
            new CallEndTransition.EnterPendingAutoEnd(
                new PendingAutoEnd(
                    reason: new CallEndReason.OsCallEnded("FaceTime"),
                    secondsRemaining: 10,
                    totalSeconds: 10,
                    effectiveEndedAt: At(42),
                    sourceAppName: "FaceTime",
                    nextCallAppName: null)),
            entered);
        Assert.Equal(
            new CallEndTransition.FinalizeCall(new CallEndReason.OsCallEnded("FaceTime"), At(42)),
            sm.Evaluate(At(57), farewellSnap));

        // App termination bypasses debounce and enters immediate 10s countdown
        var quitSM = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true),
            At(0));
        var activeZoom = new CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            cameraHot: true,
            lastRemoteSpeechAt: At(28),
            remoteSegmentCount: 1,
            totalSegmentCount: 2);
        Assert.Equal(None, quitSM.Evaluate(At(30), activeZoom));
        var quitTransition = quitSM.HandleEvent(new CallEndEvent.TrackedAppTerminated("Zoom"), At(32));
        Assert.Equal(
            new CallEndTransition.EnterPendingAutoEnd(
                new PendingAutoEnd(
                    reason: new CallEndReason.AppTerminated("Zoom"),
                    secondsRemaining: 10,
                    totalSeconds: 10,
                    effectiveEndedAt: At(28),
                    sourceAppName: "Zoom",
                    nextCallAppName: null)),
            quitTransition);
    }

    [Fact(DisplayName = "Zoom 'Disconnect Computer Audio' (!anyInput && anyOutput) stays alive while remote speaks")]
    public void ZoomDisconnectComputerAudio()
    {
        var sm = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true),
            At(0));

        // Remote keeps speaking every 6s while Zoom input is disconnected (!anyInput && anyOutput)
        for (var sec = 20.0; sec <= 120.0; sec += 6.0)
        {
            var snap = new CallEndSignalSnapshot(
                trackedFamilyKey: "us.zoom.xos",
                trackedFamilyName: "Zoom",
                trackedFamilyIsDedicated: true,
                trackedAnyInput: false,
                trackedAnyOutput: true,
                cameraHot: false,
                lastRemoteSpeechAt: At(sec - 2.0),
                remoteSegmentCount: 5,
                totalSegmentCount: 5);
            Assert.Equal(None, sm.Evaluate(At(sec), snap));
        }

        // Once remote stops speaking for >= 12s while !anyInput, OS-absence starts (12s silent + 10s debounce)
        var quietSnap = new CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: true,
            cameraHot: false,
            lastRemoteSpeechAt: At(118),
            remoteSegmentCount: 5,
            totalSegmentCount: 5);
        Assert.Equal(None, sm.Evaluate(At(129), quietSnap)); // 11s silent -> still active
        Assert.Equal(None, sm.Evaluate(At(130), quietSnap)); // 12s silent -> osAbsent starts
        Assert.Equal(None, sm.Evaluate(At(139), quietSnap)); // 9s debounce
        var entered = sm.Evaluate(At(140), quietSnap);       // 10s debounce -> confirms
        var pending = Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(entered).Pending;
        Assert.Equal(new CallEndReason.OsCallEnded("Zoom"), pending.Reason);
        Assert.Equal(15, pending.TotalSeconds);
    }

    [Fact(DisplayName = "5s Zoom breakout-room drop recovers silently without countdown; later recovery cancels countdown")]
    public void ZoomBreakoutRoomDropAndRecovery()
    {
        var sm = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true),
            At(0));

        var active = new CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            cameraHot: false,
            lastRemoteSpeechAt: At(28),
            remoteSegmentCount: 2,
            totalSegmentCount: 3);
        var dropped = active;
        dropped.TrackedAnyInput = false;
        dropped.TrackedAnyOutput = false;

        Assert.Equal(None, sm.Evaluate(At(28), active));
        // Drop for 5s (t=30..34)
        Assert.Equal(None, sm.Evaluate(At(30), dropped));
        Assert.Equal(None, sm.Evaluate(At(34), dropped));
        // Reconnect at t=35 -> clears suspect cleanly
        Assert.Equal(None, sm.Evaluate(At(35), active));
        Assert.Equal(new CallEndPhase.Monitoring(), sm.Phase);

        // Drop for 11s -> enters confirmingEnd, then reconnect cancels it cleanly
        Assert.Equal(None, sm.Evaluate(At(50), dropped));
        Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(sm.Evaluate(At(60), dropped));
        Assert.Equal(Cancel, sm.Evaluate(At(63), active));
        Assert.Equal(new CallEndPhase.Monitoring(), sm.Phase);
    }

    [Fact(DisplayName = "CoreAudio transient error holds state and does not advance OS-drop counters")]
    public void CoreAudioErrorHoldsState()
    {
        var sm = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true),
            At(0));

        var errorSnap = new CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            isCoreAudioError: true,
            lastRemoteSpeechAt: At(10),
            remoteSegmentCount: 1,
            totalSegmentCount: 2);
        Assert.Equal(None, sm.Evaluate(At(20), errorSnap));
        Assert.Equal(None, sm.Evaluate(At(40), errorSnap));
        Assert.Equal(None, sm.Evaluate(At(80), errorSnap));
        Assert.True(sm.Phase == new CallEndPhase.GraceHold(At(15)) || sm.Phase == new CallEndPhase.Monitoring());
    }

    // MARK: - Duplex Browsers & Messaging (Chrome/Meet, Discord)

    [Fact(DisplayName = "Chrome/Meet exit followed immediately by YouTube playback (!anyInput && anyOutput) still auto-ends")]
    public void ChromeExitFollowedByYouTube()
    {
        // Case A: YouTube with live speech -> extends Path 1B debounce 10s -> 18s, still enters countdown & does NOT cancel
        var sm = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "com.google.Chrome", AppName: "Chrome (Web Call)", IsDedicated: false),
            At(0));

        var inCall = new CallEndSignalSnapshot(
            trackedFamilyKey: "com.google.Chrome",
            trackedFamilyName: "Chrome (Web Call)",
            trackedFamilyIsDedicated: false,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            cameraHot: false,
            lastRemoteSpeechAt: At(48),
            lastLocalSpeechAt: At(49),
            lastSubstantiveSpeechAt: At(49),
            remoteSegmentCount: 3,
            totalSegmentCount: 5);
        Assert.Equal(None, sm.Evaluate(At(49), inCall));

        // 1. Muted browser/duplex call that releases mic (!anyInput && anyOutput) while remote keeps talking
        //    with NO output drop and NO farewell MUST stay alive indefinitely (zero false positives!).
        static CallEndSignalSnapshot MutedBrowserCallSnap(double sec) => new(
            trackedFamilyKey: "com.google.Chrome",
            trackedFamilyName: "Chrome (Web Call)",
            trackedFamilyIsDedicated: false,
            trackedAnyInput: false,
            trackedAnyOutput: true,
            cameraHot: false,
            lastRemoteSpeechAt: At(sec - 1.0),
            lastLocalSpeechAt: At(49),
            lastSubstantiveSpeechAt: At(sec - 1.0),
            remoteSegmentCount: 10,
            totalSegmentCount: 12);
        for (var sec = 50.0; sec <= 110.0; sec += 5.0)
        {
            Assert.Equal(None, sm.Evaluate(At(sec), MutedBrowserCallSnap(sec)));
        }

        // 2. Now user actually leaves Meet at t=120 (both input & output drop briefly), then starts YouTube at t=122!
        var meetEndedGap = new CallEndSignalSnapshot(
            trackedFamilyKey: "com.google.Chrome",
            trackedFamilyName: "Chrome (Web Call)",
            trackedFamilyIsDedicated: false,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            lastRemoteSpeechAt: At(119),
            lastLocalSpeechAt: At(49),
            lastSubstantiveSpeechAt: At(119),
            remoteSegmentCount: 10,
            totalSegmentCount: 12);
        Assert.Equal(None, sm.Evaluate(At(120), meetEndedGap));

        // YouTube starts playing at t=122 (!anyInput, anyOutput=true, continuous remote speech)
        static CallEndSignalSnapshot YoutubeSnap(double sec) => new(
            trackedFamilyKey: "com.google.Chrome",
            trackedFamilyName: "Chrome (Web Call)",
            trackedFamilyIsDedicated: false,
            trackedAnyInput: false,
            trackedAnyOutput: true,
            cameraHot: false,
            lastRemoteSpeechAt: At(sec - 1.0),
            lastLocalSpeechAt: At(49),
            lastSubstantiveSpeechAt: At(sec - 1.0),
            remoteSegmentCount: 10,
            totalSegmentCount: 12);

        // At t=122..137 (up to 17s from t=120), extended 18s debounce holds
        Assert.Equal(None, sm.Evaluate(At(122), YoutubeSnap(122)));
        Assert.Equal(None, sm.Evaluate(At(130), YoutubeSnap(130)));
        Assert.Equal(None, sm.Evaluate(At(137), YoutubeSnap(137)));

        // At t=138 (18s debounce reached) -> enters 15s countdown, effectiveEndedAt clamped <= suspectEnteredAt (t=120)!
        var entered = sm.Evaluate(At(138), YoutubeSnap(138));
        var pending = Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(entered).Pending;
        Assert.Equal(new CallEndReason.OsCallEnded("Chrome (Web Call)"), pending.Reason);
        Assert.Equal(15, pending.TotalSeconds);
        Assert.True(pending.EffectiveEndedAt <= At(120));

        // Continued YouTube narration during countdown does NOT cancel Path 1B!
        var tick = sm.Evaluate(At(143), YoutubeSnap(143));
        Assert.Equal(10, Assert.IsType<CallEndTransition.UpdatePendingAutoEnd>(tick).Pending.SecondsRemaining);

        // Finalizes at t=153
        var finalized = Assert.IsType<CallEndTransition.FinalizeCall>(sm.Evaluate(At(153), YoutubeSnap(153)));
        Assert.Equal(new CallEndReason.OsCallEnded("Chrome (Web Call)"), finalized.Reason);
        Assert.True(finalized.EffectiveEndedAt <= At(120));
    }

    [Fact(DisplayName = "Chrome lingering AudioService + bilateral farewell triggers Path 2A; Discord AFK triggers Path 3B at 5m")]
    public void LingeringChromeFarewellAndDiscordAFK()
    {
        // 1. Lingering Chrome AudioService (anyInput stays true) + bilateral farewell -> Path 2A (15s * m_cal + 15s)
        var chromeSM = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "com.google.Chrome", AppName: "Chrome (Web Call)", IsDedicated: false),
            At(0));
        var chromeLingering = new CallEndSignalSnapshot(
            trackedFamilyKey: "com.google.Chrome",
            trackedFamilyName: "Chrome (Web Call)",
            trackedFamilyIsDedicated: false,
            trackedAnyInput: true,
            trackedAnyOutput: false,
            cameraHot: false,
            lastRemoteSpeechAt: At(98),
            lastLocalSpeechAt: At(100),
            lastSubstantiveSpeechAt: At(95),
            remoteSegmentCount: 4,
            totalSegmentCount: 8,
            farewellState: FarewellState.Bilateral(At(100)));
        Assert.Equal(None, chromeSM.Evaluate(At(100), chromeLingering));
        Assert.Equal(None, chromeSM.Evaluate(At(114), chromeLingering));

        var chromeConfirm = chromeSM.Evaluate(At(115), chromeLingering);
        Assert.Equal(
            new CallEndTransition.EnterPendingAutoEnd(
                new PendingAutoEnd(
                    reason: new CallEndReason.FarewellSilence("Chrome (Web Call)"),
                    secondsRemaining: 15,
                    totalSeconds: 15,
                    effectiveEndedAt: At(100),
                    sourceAppName: "Chrome (Web Call)",
                    nextCallAppName: null)),
            chromeConfirm);

        // 2. Discord AFK voice channel (anyInput stays true, no farewell, engaged) -> Path 3B (300s + 20s)
        var discordSM = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "com.hnc.Discord", AppName: "Discord", IsDedicated: false),
            At(0));
        var discordAFK = new CallEndSignalSnapshot(
            trackedFamilyKey: "com.hnc.Discord",
            trackedFamilyName: "Discord",
            trackedFamilyIsDedicated: false,
            trackedAnyInput: true,
            trackedAnyOutput: false,
            cameraHot: false,
            lastRemoteSpeechAt: At(60),
            lastLocalSpeechAt: At(55),
            lastSubstantiveSpeechAt: At(60),
            remoteSegmentCount: 3,
            totalSegmentCount: 5,
            farewellState: FarewellState.None);
        Assert.Equal(None, discordSM.Evaluate(At(60), discordAFK));
        Assert.Equal(None, discordSM.Evaluate(At(359), discordAFK));
        var discordConfirm = discordSM.Evaluate(At(360), discordAFK);
        Assert.Equal(
            new CallEndTransition.EnterPendingAutoEnd(
                new PendingAutoEnd(
                    reason: new CallEndReason.DeepSilence("Discord"),
                    secondsRemaining: 20,
                    totalSeconds: 20,
                    effectiveEndedAt: At(60),
                    sourceAppName: "Discord",
                    nextCallAppName: null)),
            discordConfirm);
    }

    // MARK: - Muted Listener, Waiting Room, Manual Call & Late Binding

    [Fact(DisplayName = "Muted 45-minute listener never false-triggers while remote continues speaking")]
    public void Muted45MinListener()
    {
        var sm = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true),
            At(0));

        for (var minute = 1; minute <= 45; minute++)
        {
            double nowSec = minute * 60;
            var snap = new CallEndSignalSnapshot(
                trackedFamilyKey: "us.zoom.xos",
                trackedFamilyName: "Zoom",
                trackedFamilyIsDedicated: true,
                trackedAnyInput: true,
                trackedAnyOutput: true,
                cameraHot: false,
                lastRemoteSpeechAt: At(nowSec - 5),
                lastLocalSpeechAt: null,
                lastSubstantiveSpeechAt: At(nowSec - 5),
                remoteSegmentCount: minute * 4,
                totalSegmentCount: minute * 4);
            Assert.Equal(None, sm.Evaluate(At(nowSec), snap));
        }
    }

    [Fact(DisplayName = "8-minute unengaged waiting room does not trigger early; 10-minute idle cap triggers")]
    public void WaitingRoomUnengagedGuard()
    {
        var sm = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true),
            At(0));

        var waitingRoom = new CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            cameraHot: false,
            lastRemoteSpeechAt: null,
            lastLocalSpeechAt: null,
            remoteSegmentCount: 0,
            totalSegmentCount: 1); // < 2 total and 0 remote -> unengaged

        Assert.Equal(None, sm.Evaluate(At(180), waitingRoom));
        Assert.Equal(None, sm.Evaluate(At(300), waitingRoom));
        Assert.Equal(None, sm.Evaluate(At(480), waitingRoom)); // 8 minutes -> safe!
        Assert.Equal(None, sm.Evaluate(At(599), waitingRoom));

        // 10-minute idle cap fires
        var cap = sm.Evaluate(At(600), waitingRoom);
        var pending = Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(cap).Pending;
        Assert.Equal(new CallEndReason.DeepSilence("Zoom"), pending.Reason);
        Assert.Equal(20, pending.TotalSeconds);
    }

    [Fact(DisplayName = "Manual speakerphone call respects 60s startup grace, 3m deep silence, and calendar prior scaling")]
    public void ManualSpeakerphoneCall()
    {
        var sm = new CallEndStateMachine(new SessionOrigin.Manual(), At(0));

        // Engaged manual call with local-only segments (0 remote segments, >=2 total)
        var manualSnap = new CallEndSignalSnapshot(
            lastRemoteSpeechAt: null,
            lastLocalSpeechAt: At(20),
            lastSubstantiveSpeechAt: At(20),
            remoteSegmentCount: 0,
            totalSegmentCount: 4,
            farewellState: FarewellState.Bilateral(At(20)));

        // Inside 60s manual startup grace -> must not trigger even with bilateral farewell + 35s silence
        Assert.Equal(None, sm.Evaluate(At(55), manualSnap));

        // Fresh manual session testing Path 3A (3m = 180s silence + 20s countdown)
        var silenceSM = new CallEndStateMachine(new SessionOrigin.Manual(), At(0));
        var engagedManual = new CallEndSignalSnapshot(
            lastRemoteSpeechAt: null,
            lastLocalSpeechAt: At(100),
            lastSubstantiveSpeechAt: At(100),
            remoteSegmentCount: 0,
            totalSegmentCount: 3);
        Assert.Equal(None, silenceSM.Evaluate(At(100), engagedManual));
        Assert.Equal(None, silenceSM.Evaluate(At(279), engagedManual));

        var confirm = silenceSM.Evaluate(At(280), engagedManual);
        CallEndReason reason = new CallEndReason.DeepSilence(null);
        Assert.Equal("AUTO-SAVED \u00B7 Call went quiet", reason.BadgeLabel);
        Assert.Equal(
            new CallEndTransition.EnterPendingAutoEnd(
                new PendingAutoEnd(
                    reason: reason,
                    secondsRemaining: 20,
                    totalSeconds: 20,
                    effectiveEndedAt: At(100),
                    sourceAppName: null,
                    nextCallAppName: null)),
            confirm);

        // Verify Calendar prior shortens manual Path 3A in end-window (180 * 0.75 = 135s)
        var calSM = new CallEndStateMachine(new SessionOrigin.Manual(), At(0));
        var eligibleCalTiming = new CalendarMeetingTiming(
            startDate: At(240 - (30 * 60)),
            endDate: At(240),
            isAllDay: false,
            hasExternalAttendees: true,
            hasVideoConferenceLink: true);
        var calSnap = new CallEndSignalSnapshot(
            lastRemoteSpeechAt: At(100),
            lastSubstantiveSpeechAt: At(100),
            remoteSegmentCount: 2,
            totalSegmentCount: 4,
            calendarTiming: eligibleCalTiming);
        Assert.Equal(None, calSM.Evaluate(At(100), calSnap));
        Assert.Equal(None, calSM.Evaluate(At(234), calSnap)); // 134s < 135s
        var calPending = Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(calSM.Evaluate(At(235), calSnap)).Pending;
        Assert.Equal(20, calPending.TotalSeconds);
    }

    [Fact(DisplayName = "Opportunistic late-binding upgrades a manual session to fast OS teardown detection")]
    public void OpportunisticLateBinding()
    {
        var sm = new CallEndStateMachine(new SessionOrigin.Manual(), At(0));
        Assert.Null(sm.TrackedFamilyKey);

        // Late-bind Zoom at t=70
        Assert.Equal(
            None,
            sm.HandleEvent(new CallEndEvent.LateBindFamily(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true), At(70)));
        Assert.Equal("us.zoom.xos", sm.TrackedFamilyKey);

        var activeZoom = new CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            cameraHot: false,
            lastRemoteSpeechAt: At(80),
            remoteSegmentCount: 2,
            totalSegmentCount: 3);
        Assert.Equal(None, sm.Evaluate(At(80), activeZoom));

        // Zoom drops at t=90 -> triggers Path 1B after 10s (t=100) instead of waiting 3 minutes!
        var droppedZoom = activeZoom;
        droppedZoom.TrackedAnyInput = false;
        droppedZoom.TrackedAnyOutput = false;
        Assert.Equal(None, sm.Evaluate(At(90), droppedZoom));
        var confirm = sm.Evaluate(At(100), droppedZoom);
        var pending = Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(confirm).Pending;
        Assert.Equal(new CallEndReason.OsCallEnded("Zoom"), pending.Reason);
        Assert.Equal(15, pending.TotalSeconds);
    }

    // MARK: - Route Immunity, Sleep/Wake, Bounded Camera Veto, Cross-App Switch & Snooze

    [Fact(DisplayName = "AirPods <-> Speaker route-change grants 10s immunity and cancels in-flight countdown")]
    public void RouteChangeImmunity()
    {
        var sm = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true),
            At(0));

        var dropped = new CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            lastRemoteSpeechAt: At(25),
            remoteSegmentCount: 2,
            totalSegmentCount: 3);

        // Start suspect at t=30, route change at t=36 resets suspect & holds 10s until t=46
        Assert.Equal(None, sm.Evaluate(At(30), dropped));
        Assert.Equal(None, sm.HandleEvent(new CallEndEvent.RouteOrAudioConfigChanged(), At(36)));
        Assert.Equal(None, sm.Evaluate(At(45), dropped)); // still in 10s grace
        // Fresh 10s debounce starts at t=46, so t=55 still doesn't trigger, t=56 enters countdown
        Assert.Equal(None, sm.Evaluate(At(46), dropped));
        Assert.Equal(None, sm.Evaluate(At(55), dropped));
        Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(sm.Evaluate(At(56), dropped));

        // Route change during active countdown cancels it and grants fresh 10s immunity
        Assert.Equal(Cancel, sm.HandleEvent(new CallEndEvent.RouteOrAudioConfigChanged(), At(58)));
        Assert.Equal(None, sm.Evaluate(At(67), dropped));
    }

    [Fact(DisplayName = "System sleep >15s enters reversible 10s countdown with clamped timestamp, survives wake route churn, and auto-cancels if call reconnects")]
    public void SystemSleepWakeOrderingAndClamping()
    {
        // Case 1: didWake followed immediately by routeOrAudioConfigChanged -> stays in 10s countdown and finalizes cleanly
        var sm1 = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true),
            At(0));
        var active = new CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            lastRemoteSpeechAt: At(100),
            remoteSegmentCount: 2,
            totalSegmentCount: 3);
        var absent = new CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            lastRemoteSpeechAt: At(100),
            remoteSegmentCount: 2,
            totalSegmentCount: 3);
        Assert.Equal(None, sm1.Evaluate(At(100), active));
        Assert.Equal(None, sm1.HandleEvent(new CallEndEvent.SystemWillSleep(), At(120)));

        var wake1 = sm1.HandleEvent(new CallEndEvent.SystemDidWake(SleepDuration: 90, TrackedOSAbsentOnWake: true), At(210));
        // min(sleepStartedAt=120, lastActivityAt=100) = 100
        Assert.Equal(
            new CallEndTransition.EnterPendingAutoEnd(
                new PendingAutoEnd(
                    reason: new CallEndReason.SystemSleep(),
                    secondsRemaining: 10,
                    totalSeconds: 10,
                    effectiveEndedAt: At(100),
                    sourceAppName: "Zoom",
                    nextCallAppName: null)),
            wake1);
        // Wake-induced route change MUST NOT cancel the post-sleep countdown
        Assert.Equal(None, sm1.HandleEvent(new CallEndEvent.RouteOrAudioConfigChanged(), At(210.1)));
        // Countdown ticks cleanly and finalizes at t=220 with clamped endedAt=100
        Assert.Equal(5, Assert.IsType<CallEndTransition.UpdatePendingAutoEnd>(sm1.Evaluate(At(215), absent)).Pending.SecondsRemaining);
        Assert.Equal(
            new CallEndTransition.FinalizeCall(new CallEndReason.SystemSleep(), At(100)),
            sm1.Evaluate(At(220), absent));

        // Case 2: routeOrAudioConfigChanged arrives right BEFORE didWake on wake -> didWake STILL enters 10s countdown
        //         AND auto-cancels if Zoom reconnects audio IO at t=213!
        var sm2 = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true),
            At(0));
        var lateBuffered = active;
        lateBuffered.LastRemoteSpeechAt = At(125); // buffered after sleepStartedAt=120 -> must clamp to 120!
        Assert.Equal(None, sm2.Evaluate(At(119), lateBuffered));
        Assert.Equal(None, sm2.HandleEvent(new CallEndEvent.SystemWillSleep(), At(120)));
        Assert.Equal(None, sm2.HandleEvent(new CallEndEvent.RouteOrAudioConfigChanged(), At(210.0)));

        var wake2 = sm2.HandleEvent(new CallEndEvent.SystemDidWake(SleepDuration: 90, TrackedOSAbsentOnWake: true), At(210.05));
        var pending2 = Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(wake2).Pending;
        Assert.Equal(new CallEndReason.SystemSleep(), pending2.Reason);
        Assert.Equal(At(120), pending2.EffectiveEndedAt);
        // Zoom audio IO reconnects 3s after wake -> auto-cancels countdown with zero lost call!
        Assert.Equal(Cancel, sm2.Evaluate(At(213), active));

        // Case 3: Short sleep (<= 15s) does NOT enter countdown
        var sm3 = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true),
            At(0));
        Assert.Equal(None, sm3.HandleEvent(new CallEndEvent.SystemWillSleep(), At(50)));
        Assert.Equal(None, sm3.HandleEvent(new CallEndEvent.SystemDidWake(SleepDuration: 10, TrackedOSAbsentOnWake: true), At(60)));
    }

    [Fact(DisplayName = "Countdown started during grace hold or experiencing transient CoreAudio error still ticks smoothly without freezing")]
    public void CountdownNeverFreezesDuringGraceHoldOrCoreAudioError()
    {
        var sm = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true),
            At(0));
        var active = new CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            lastRemoteSpeechAt: At(30),
            remoteSegmentCount: 2,
            totalSegmentCount: 3);
        var absent = new CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            lastRemoteSpeechAt: At(30),
            remoteSegmentCount: 2,
            totalSegmentCount: 3);
        Assert.Equal(None, sm.Evaluate(At(30), active));

        // AirPods disconnect enters 10s route-change grace hold (t=40..50)
        Assert.Equal(None, sm.HandleEvent(new CallEndEvent.RouteOrAudioConfigChanged(), At(40)));

        // User quits Zoom 1s later at t=41 while inside the grace hold!
        var started = sm.HandleEvent(new CallEndEvent.TrackedAppTerminated("Zoom"), At(41));
        Assert.Equal(10, Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(started).Pending.SecondsRemaining);

        // Must tick down smoothly at t=42, 43 (NOT freeze until t=50!)
        Assert.Equal(9, Assert.IsType<CallEndTransition.UpdatePendingAutoEnd>(sm.Evaluate(At(42), absent)).Pending.SecondsRemaining);

        // Transient CoreAudio error at t=45 MUST ALSO keep ticking instead of freezing!
        var errorSnap = absent;
        errorSnap.IsCoreAudioError = true;
        Assert.Equal(6, Assert.IsType<CallEndTransition.UpdatePendingAutoEnd>(sm.Evaluate(At(45), errorSnap)).Pending.SecondsRemaining);

        // Finalizes cleanly at t=51
        Assert.Equal(
            new CallEndTransition.FinalizeCall(new CallEndReason.AppTerminated("Zoom"), At(30)),
            sm.Evaluate(At(51), absent));
    }

    [Fact(DisplayName = "Bounded camera veto caps always-on OBS virtual cam at 30s and preserves state on transient nil CMIO")]
    public void BoundedCameraVetoAlwaysOnOBS()
    {
        var sm = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true),
            At(0));

        var activeOBS = new CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: true,
            trackedAnyOutput: true,
            cameraHot: true,
            lastRemoteSpeechAt: At(20),
            remoteSegmentCount: 2,
            totalSegmentCount: 3);
        Assert.Equal(None, sm.Evaluate(At(20), activeOBS));

        // Zoom drops input & output at t=20, while OBS virtual cam stays hot (`true`)
        var droppedOBS = activeOBS;
        droppedOBS.TrackedAnyInput = false;
        droppedOBS.TrackedAnyOutput = false;

        Assert.Equal(None, sm.Evaluate(At(20), droppedOBS));
        // Transient CMIO nil at t=32 preserves cameraHot == true, so Path 1B does NOT fire at 10s!
        var transientNilCam = droppedOBS;
        transientNilCam.CameraHot = null;
        Assert.Equal(None, sm.Evaluate(At(32), transientNilCam));
        Assert.Equal(None, sm.Evaluate(At(49), droppedOBS));

        // At t=50 (30s absence + 30s mutual silence), bounded camera veto cap fires!
        var entered = sm.Evaluate(At(50), droppedOBS);
        var pending = Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(entered).Pending;
        Assert.Equal(new CallEndReason.OsCallEnded("Zoom"), pending.Reason);
        Assert.Equal(15, pending.TotalSeconds);

        // Always-on OBS cameraHot == true must NOT auto-cancel the countdown
        Assert.Equal(10, Assert.IsType<CallEndTransition.UpdatePendingAutoEnd>(sm.Evaluate(At(55), droppedOBS)).Pending.SecondsRemaining);
        Assert.Equal(
            new CallEndTransition.FinalizeCall(new CallEndReason.OsCallEnded("Zoom"), At(20)),
            sm.Evaluate(At(65), droppedOBS));
    }

    [Fact(DisplayName = "Cross-app switch (Zoom -> Chrome) triggers fast 5s countdown even while camera remains hot")]
    public void CrossAppSwitchZoomToChrome()
    {
        var sm = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true),
            At(0));

        var chrome = new OtherActiveCallFamily(
            familyKey: "com.google.Chrome",
            appName: "Chrome (Web Call)",
            isDedicated: false);
        var switchSnap = new CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: true, // camera stays hot because Chrome Meet is now using it
            otherActiveFamily: chrome,
            lastRemoteSpeechAt: At(45),
            remoteSegmentCount: 3,
            totalSegmentCount: 5);

        Assert.Equal(None, sm.Evaluate(At(50), switchSnap));
        Assert.Equal(None, sm.Evaluate(At(53), switchSnap));

        // Sustained >= 4s -> fast 5s countdown `.switchedToNewCall`
        var entered = sm.Evaluate(At(54), switchSnap);
        CallEndReason expectedReason = new CallEndReason.SwitchedToNewCall(PreviousApp: "Zoom", NextApp: "Chrome (Web Call)");
        Assert.Equal(
            new CallEndTransition.EnterPendingAutoEnd(
                new PendingAutoEnd(
                    reason: expectedReason,
                    secondsRemaining: 5,
                    totalSeconds: 5,
                    effectiveEndedAt: At(45),
                    sourceAppName: "Zoom",
                    nextCallAppName: "Chrome (Web Call)")),
            entered);
        Assert.Equal(
            new CallEndTransition.FinalizeCall(expectedReason, At(45)),
            sm.Evaluate(At(59), switchSnap));
    }

    [Fact(DisplayName = "[Keep Listening] snoozes silence paths for 5m and OS-drop paths until anyInput returns; [End Now] finalizes immediately")]
    public void KeepListeningSnoozeAndUserEndNow()
    {
        // 1. Silence path snooze (5 minutes)
        var silenceSM = new CallEndStateMachine(new SessionOrigin.Manual(), At(0));
        var silentManual = new CallEndSignalSnapshot(
            lastLocalSpeechAt: At(70),
            lastSubstantiveSpeechAt: At(70),
            remoteSegmentCount: 0,
            totalSegmentCount: 3);
        Assert.Equal(None, silenceSM.Evaluate(At(70), silentManual));
        // expected at 180s
        Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(silenceSM.Evaluate(At(250), silentManual));

        // User clicks [Keep Listening] at t=255 -> snoozed until t=555 (5m)
        Assert.Equal(Cancel, silenceSM.HandleEvent(new CallEndEvent.UserKeepListening(), At(255)));
        Assert.Equal(None, silenceSM.Evaluate(At(400), silentManual));
        Assert.Equal(None, silenceSM.Evaluate(At(554), silentManual));
        // re-triggers after 5m snooze expires
        Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(silenceSM.Evaluate(At(555), silentManual));

        // [End Now] immediately finalizes countdown
        Assert.Equal(
            new CallEndTransition.FinalizeCall(new CallEndReason.DeepSilence(null), At(70)),
            silenceSM.HandleEvent(new CallEndEvent.UserEndNow(), At(558)));

        // 2. OS-drop path snooze (Chrome call where output drops so OS path triggers, then user clicks Keep Listening)
        var osSM = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "com.google.Chrome", AppName: "Chrome (Web Call)", IsDedicated: false),
            At(0));
        var droppedChrome = new CallEndSignalSnapshot(
            trackedFamilyKey: "com.google.Chrome",
            trackedFamilyName: "Chrome (Web Call)",
            trackedFamilyIsDedicated: false,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            lastRemoteSpeechAt: At(30),
            remoteSegmentCount: 4,
            totalSegmentCount: 5);
        Assert.Equal(None, osSM.Evaluate(At(40), droppedChrome));
        // expected Path 1B
        Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(osSM.Evaluate(At(50), droppedChrome));

        // User clicks [Keep Listening] -> OS path snoozed while anyInput remains false (even 10 minutes later!)
        Assert.Equal(Cancel, osSM.HandleEvent(new CallEndEvent.UserKeepListening(), At(52)));
        for (var sec = 60.0; sec <= 600.0; sec += 30.0)
        {
            var ongoingWebinar = droppedChrome;
            ongoingWebinar.TrackedAnyOutput = true;
            ongoingWebinar.LastRemoteSpeechAt = At(sec - 2);
            Assert.Equal(None, osSM.Evaluate(At(sec), ongoingWebinar));
        }

        // Once trackedAnyInput genuinely returns (false -> true), OS path re-arms!
        var inputReturned = droppedChrome;
        inputReturned.TrackedAnyInput = true;
        inputReturned.TrackedAnyOutput = true;
        inputReturned.LastRemoteSpeechAt = At(610);
        Assert.Equal(None, osSM.Evaluate(At(610), inputReturned));

        // Subsequent drop triggers Path 1B cleanly again
        var droppedAgain = droppedChrome;
        droppedAgain.LastRemoteSpeechAt = At(610);
        Assert.Equal(None, osSM.Evaluate(At(620), droppedAgain));
        var pending = Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(osSM.Evaluate(At(630), droppedAgain)).Pending;
        Assert.Equal(new CallEndReason.OsCallEnded("Chrome (Web Call)"), pending.Reason);
    }

    [Fact(DisplayName = "Path 1B accelerates to 7s near calendar end or unilateral farewell; Path 2B & Path 3 auto-cancel on speech/RMS/camera")]
    public void Path1BAccelerationPath2BAndAutoCancels()
    {
        // 1. Path 1B accelerates to 7s near scheduled calendar end
        var accelSM = new CallEndStateMachine(
            new SessionOrigin.AutoDetected(FamilyKey: "us.zoom.xos", AppName: "Zoom", IsDedicated: true),
            At(0));
        var endingMeeting = new CalendarMeetingTiming(
            startDate: At(-25 * 60),
            endDate: At(5 * 60), // at t=30..40, dt is ~ -4.5m -> inside -5m...10m end window!
            isAllDay: false,
            hasExternalAttendees: true,
            hasVideoConferenceLink: true);
        var droppedNearEnd = new CallEndSignalSnapshot(
            trackedFamilyKey: "us.zoom.xos",
            trackedFamilyName: "Zoom",
            trackedFamilyIsDedicated: true,
            trackedAnyInput: false,
            trackedAnyOutput: false,
            cameraHot: false,
            lastRemoteSpeechAt: At(25),
            remoteSegmentCount: 2,
            totalSegmentCount: 4,
            calendarTiming: endingMeeting);
        Assert.Equal(None, accelSM.Evaluate(At(30), droppedNearEnd));
        Assert.Equal(None, accelSM.Evaluate(At(36), droppedNearEnd));
        var accelPending = Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(accelSM.Evaluate(At(37), droppedNearEnd)).Pending;
        Assert.Equal(new CallEndReason.OsCallEnded("Zoom"), accelPending.Reason);
        Assert.Equal(15, accelPending.TotalSeconds);

        // 2. Path 2B (unilateral remote farewell + 35s silence) and auto-cancel on substantive speech
        var p2bSM = new CallEndStateMachine(new SessionOrigin.Manual(), At(0));
        var uniSnap = new CallEndSignalSnapshot(
            lastRemoteSpeechAt: At(100),
            lastSubstantiveSpeechAt: At(95),
            remoteSegmentCount: 2,
            totalSegmentCount: 3,
            farewellState: FarewellState.Unilateral(AudioChannel.RemoteSystem, At(100)));
        Assert.Equal(None, p2bSM.Evaluate(At(100), uniSnap));
        Assert.Equal(None, p2bSM.Evaluate(At(134), uniSnap));
        var p2bPending = Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(p2bSM.Evaluate(At(135), uniSnap)).Pending;
        Assert.Equal(new CallEndReason.FarewellSilence(null), p2bPending.Reason);
        Assert.Equal(15, p2bPending.TotalSeconds);
        var resumedSnap = uniSnap;
        resumedSnap.LastSubstantiveSpeechAt = At(138);
        resumedSnap.FarewellState = FarewellState.None;
        Assert.Equal(Cancel, p2bSM.Evaluate(At(138), resumedSnap));

        // 3. Path 3A auto-cancels on sustained adaptive RMS (>1.5s) even without STT text
        var rmsCancelSM = new CallEndStateMachine(new SessionOrigin.Manual(), At(0));
        var quietManual = new CallEndSignalSnapshot(
            lastLocalSpeechAt: At(80),
            lastSubstantiveSpeechAt: At(80),
            remoteSegmentCount: 0,
            totalSegmentCount: 3);
        Assert.Equal(None, rmsCancelSM.Evaluate(At(80), quietManual));
        // entered Path 3A
        Assert.IsType<CallEndTransition.EnterPendingAutoEnd>(rmsCancelSM.Evaluate(At(260), quietManual));
        var rmsActiveSnap = quietManual;
        rmsActiveSnap.RemoteAdaptiveAudioActive = true;
        // Brief 1.0s pulse does not cancel yet; 2.0s (>1.5s) sustained RMS cancels!
        _ = rmsCancelSM.Evaluate(At(261), rmsActiveSnap);
        _ = rmsCancelSM.Evaluate(At(262), rmsActiveSnap);
        Assert.Equal(Cancel, rmsCancelSM.Evaluate(At(263), rmsActiveSnap));
    }

    [Fact(DisplayName = "CallEndReason.SystemSleep uses Windows PC wording")]
    public void SystemSleepUsesPcWording()
    {
        var reason = new CallEndReason.SystemSleep();
        Assert.Equal("AUTO-SAVED \u00B7 PC slept", reason.BadgeLabel);
        Assert.Equal("PC went to sleep", reason.CountdownTitle);
    }
}
