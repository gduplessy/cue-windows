// Ported from Tests/CueCoreTests/CallEndDetectionTests.swift @ upstream 3c93cab
// Plan 008 ports the FarewellDetector and SpeechTextChangeTracker tests; the AdaptiveRMS, CalendarPrior and
// CallEndStateMachine tests follow in plan 009.

using Cue.Core.Audio;
using Cue.Core.Models;

namespace Cue.Core.Tests;

public class CallEndDetectionTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_750_000_000);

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

    [Fact(
        DisplayName = "FarewellDetector invalidates instantly on substantive speech and protects against local-only 'bye honey'",
        Skip = "Part 3 needs CallEndStateMachine and CallEndSignalSnapshot (Sources/CueCore/Audio/CallEndStateMachine.swift, "
            + "CallEndModels.swift), ported by plan 009. Interim coverage of parts 1-2: FarewellInvalidationWithoutStateMachine.")]
    public void FarewellInvalidationAndLocalOnlyProtection()
    {
        AssertFarewellInvalidationParts1And2();

        // 3. Even if FarewellDetector didn't get a final segment yet, CallEndStateMachine ignores
        // `.unilateral(.localMic)` when remote speech continued afterwards.
        // Swift body (port when plan 009 lands, then remove Skip and the interim test):
        //   var sm = CallEndStateMachine(origin: .manual, startedAt: Self.at(0))
        //   let baseSnap = CallEndSignalSnapshot(
        //       lastRemoteSpeechAt: Self.at(65), lastLocalSpeechAt: Self.at(62), lastSubstantiveSpeechAt: Self.at(65),
        //       remoteSegmentCount: 3, totalSegmentCount: 5,
        //       farewellState: .unilateral(channel: .localMic, at: Self.at(62)))
        //   // 40s after farewell (would exceed Path 2B 35s if local unilateral were trusted),
        //   // but lastRemoteSpeechAt (65) > farewellAt (62) so Path 2B must NOT trigger!
        //   #expect(sm.evaluate(at: Self.at(106), snapshot: baseSnap) == .none)
    }

    // Windows-side interim test until plan 009 ports CallEndStateMachine: parts 1-2 of the Swift test above.
    [Fact(DisplayName = "FarewellDetector invalidates instantly on substantive speech and keeps bilateral state through backchannels (interim for plan 009)")]
    public void FarewellInvalidationWithoutStateMachine() => AssertFarewellInvalidationParts1And2();

    private static void AssertFarewellInvalidationParts1And2()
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
}
