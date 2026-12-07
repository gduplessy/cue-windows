// Ported from Tests/CueCoreTests/AudioAndDetectorTests.swift @ upstream 3c93cab
// Plan 008 ports the TranscriptCleaner tests; the ring buffer, AEC and CallDetector tests follow in plans 015-017.

using Cue.Core.Models;
using Cue.Core.Transcription;

namespace Cue.Core.Tests;

public class AudioAndDetectorTests
{
    private static readonly TranscriptCleaningDecision Accept = new TranscriptCleaningDecision.Accept();

    private static TranscriptCleaningDecision.Drop Drop(string reason) => new TranscriptCleaningDecision.Drop(reason);

    [Fact(DisplayName = "TranscriptCleaner suppresses punctuation noise, tail repeats, and cross-channel speaker echo")]
    public void TranscriptCleanerBehavior()
    {
        var now = DateTimeOffset.UtcNow;

        var dot = new TranscriptSegment(AudioChannel.LocalMic, ".", timestamp: now);
        Assert.Equal(Drop("empty_or_punctuation"), TranscriptCleaner.Evaluate(dot, []));

        var orig = new TranscriptSegment(AudioChannel.LocalMic, "Yeah, but it was good.", timestamp: now);
        var tail = new TranscriptSegment(AudioChannel.LocalMic, "It was good.", timestamp: now.AddSeconds(0.4));
        Assert.Equal(Drop("same_channel_tail_repeat"), TranscriptCleaner.Evaluate(tail, [orig]));

        var remote1 = new TranscriptSegment(AudioChannel.RemoteSystem, "Oh my god, that's so cool.", timestamp: now);
        var micEcho = new TranscriptSegment(AudioChannel.LocalMic, "Oh my god, that's so cool.", timestamp: now.AddSeconds(0.3));
        Assert.Equal(Drop("mic_echo_of_remote"), TranscriptCleaner.Evaluate(micEcho, [remote1]));

        var earlyMic = new TranscriptSegment(AudioChannel.LocalMic, "Okay, so well, well.", timestamp: now);
        var cleanRemote = new TranscriptSegment(AudioChannel.RemoteSystem, "Okay, so it went well.", timestamp: now.AddSeconds(0.2));
        Assert.Equal(
            new TranscriptCleaningDecision.AcceptAndRemoveEcho(earlyMic.Id),
            TranscriptCleaner.Evaluate(cleanRemote, [earlyMic]));
    }

    [Fact(DisplayName = "TranscriptCleaner normalizes Unicode combining marks, handles non-Latin text, and respects echo windows")]
    public void TranscriptCleanerUnicodeAndEchoEdgeCases()
    {
        var now = DateTimeOffset.UtcNow;

        // Decomposed NFD ("e" + combining acute) normalizes identically to precomposed NFC ("\u00e9")
        const string decomposed = "Let's review the re\u0301sume\u0301 at the cafe\u0301!";
        const string precomposed = "Let's review the r\u00e9sum\u00e9 at the caf\u00e9.";
        Assert.Equal(TranscriptCleaner.NormalizedTokens(precomposed), TranscriptCleaner.NormalizedTokens(decomposed));
        Assert.Contains("caf\u00e9", TranscriptCleaner.NormalizedTokens(decomposed));

        // Cross-channel echo detection matches across NFC/NFD Unicode representations
        var remoteNFC = new TranscriptSegment(AudioChannel.RemoteSystem, precomposed, timestamp: now);
        var localNFD = new TranscriptSegment(AudioChannel.LocalMic, decomposed, timestamp: now.AddSeconds(0.5));
        Assert.Equal(Drop("mic_echo_of_remote"), TranscriptCleaner.Evaluate(localNFD, [remoteNFC]));

        // Same text outside echoWindowSeconds is accepted as intentional repetition
        var laterLocal = new TranscriptSegment(AudioChannel.LocalMic, decomposed, timestamp: now.AddSeconds(10.0));
        Assert.Equal(Accept, TranscriptCleaner.Evaluate(laterLocal, [remoteNFC]));

        // Punctuation/symbol-only Unicode strings are dropped as noise
        var punctuationOnly = new TranscriptSegment(AudioChannel.LocalMic, "\u2014 \u2026 !? \"\"", timestamp: now);
        Assert.Equal(Drop("empty_or_punctuation"), TranscriptCleaner.Evaluate(punctuationOnly, []));

        // Non-Latin / CJK utterances tokenize cleanly and are accepted
        var cjk = new TranscriptSegment(AudioChannel.RemoteSystem, "\u6765\u9031\u306e\u4f1a\u8b70\u3092\u78ba\u8a8d\u3057\u307e\u3057\u3087\u3046\u3002", timestamp: now);
        Assert.False(TranscriptCleaner.NormalizedTokens(cjk.Text).IsEmpty);
        Assert.Equal(Accept, TranscriptCleaner.Evaluate(cjk, []));

        // Short 1-word non-matching utterances must not trigger false echo suppression
        Assert.False(TranscriptCleaner.IsLikelyEcho(["yes"], ["no"]));
        Assert.True(TranscriptCleaner.IsLikelyEcho(["exactly"], ["exactly"]));
    }

    [Fact(DisplayName = "TranscriptCleaner catches asymmetric partial-sentence echoes, cleans multiple fragments retroactively, and avoids false positives")]
    public void TranscriptCleanerAsymmetricAndMultiFragmentEchoes()
    {
        var now = DateTimeOffset.UtcNow;

        // 34-word remoteSystem utterance (~30 unique tokens)
        const string longRemoteText =
            "When we rolled out CloudDB across the European enterprise cluster last quarter, our engineering team saw ninety nine percent uptime during peak traffic while keeping median query latency under twelve milliseconds for every regional customer.";

        // 1. Asymmetric partial-sentence echo: 7-word localMic fragment inside a 30+ word remoteSystem sentence arriving 3.8s later
        var earlyFragment = new TranscriptSegment(
            AudioChannel.LocalMic,
            "engineering team saw ninety nine percent uptime",
            timestamp: now);
        var remoteLater = new TranscriptSegment(
            AudioChannel.RemoteSystem,
            longRemoteText,
            timestamp: now.AddSeconds(3.8));
        Assert.Equal(
            new TranscriptCleaningDecision.AcceptAndRemoveEcho(earlyFragment.Id),
            TranscriptCleaner.Evaluate(remoteLater, [earlyFragment]));

        // Reverse arrival order (localMic fragment arriving 3.8s after remoteSystem) is dropped as mic_echo_of_remote
        var lateFragment = new TranscriptSegment(
            AudioChannel.LocalMic,
            "keeping median query latency under twelve milliseconds",
            timestamp: now.AddSeconds(7.6));
        Assert.Equal(Drop("mic_echo_of_remote"), TranscriptCleaner.Evaluate(lateFragment, [remoteLater]));

        // 2. Multi-fragment retroactive echo cleanup: 2 prior localMic fragments within 4.5s covered by one incoming remoteSystem sentence
        var frag1 = new TranscriptSegment(
            AudioChannel.LocalMic,
            "rolled out CloudDB across the European enterprise cluster",
            timestamp: now);
        var unrelatedLocal = new TranscriptSegment(
            AudioChannel.LocalMic,
            "Let's also check Acme Corp contract renewal dates.",
            timestamp: now.AddSeconds(1.0));
        var frag2 = new TranscriptSegment(
            AudioChannel.LocalMic,
            "keeping median query latency under twelve milliseconds",
            timestamp: now.AddSeconds(2.1));
        var coveringRemote = new TranscriptSegment(
            AudioChannel.RemoteSystem,
            longRemoteText,
            timestamp: now.AddSeconds(4.2));
        Assert.Equal(
            new TranscriptCleaningDecision.AcceptAndRemoveEchoes([frag1.Id, frag2.Id]),
            TranscriptCleaner.Evaluate(coveringRemote, [frag1, unrelatedLocal, frag2]));

        // 3. No false positives for short 1-2 word replies (even when words appear inside the remote sentence)
        var remoteWithShortWords = new TranscriptSegment(
            AudioChannel.RemoteSystem,
            "Yeah, it really makes sense that our enterprise team got it shipped right before the Acme Corp pricing review started last Tuesday afternoon in Berlin.",
            timestamp: now);
        string[] shortReplies = ["Yeah.", "Got it.", "Makes sense", "Right."];
        foreach (var reply in shortReplies)
        {
            var localReply = new TranscriptSegment(AudioChannel.LocalMic, reply, timestamp: now.AddSeconds(0.6));
            // Short reply should not be treated as acoustic echo
            Assert.Equal(Accept, TranscriptCleaner.Evaluate(localReply, [remoteWithShortWords]));
            var remoteAfterShort = new TranscriptSegment(
                AudioChannel.RemoteSystem,
                remoteWithShortWords.Text,
                timestamp: now.AddSeconds(1.2));
            // Short local reply must not be retroactively removed as echo
            Assert.Equal(Accept, TranscriptCleaner.Evaluate(remoteAfterShort, [localReply]));
        }

        // 4. No false positives for unrelated substantive sentences
        var unrelatedSubstantive = new TranscriptSegment(
            AudioChannel.LocalMic,
            "We should review the quarterly pricing forecast and onboarding milestones tomorrow.",
            timestamp: now.AddSeconds(1.5));
        Assert.Equal(Accept, TranscriptCleaner.Evaluate(unrelatedSubstantive, [remoteLater]));
        Assert.Equal(Accept, TranscriptCleaner.Evaluate(remoteLater, [unrelatedSubstantive]));
    }
}
