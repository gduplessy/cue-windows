// Ported from Tests/CueCoreTests/AudioAndDetectorTests.swift @ upstream 3c93cab
// Plan 008 ports the TranscriptCleaner tests; the ring buffer, AEC and CallDetector tests follow in plans 015-017.

using Cue.Core.Audio;
using Cue.Core.Models;
using Cue.Core.Transcription;

namespace Cue.Core.Tests;

public partial class AudioAndDetectorTests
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

    [Fact(DisplayName = "LockFreeAudioRingBuffer handles wrap-around without corruption")]
    public void RingBufferWrapAround()
    {
        var rb = new LockFreeAudioRingBuffer(minimumCapacity: 1024);
        var first = Enumerable.Range(0, 700).Select(i => (float)i).ToArray();
        var written1 = rb.Write(first);
        Assert.Equal(700, written1);
        Assert.Equal(700, rb.AvailableToRead);

        var out1 = Enumerable.Repeat(-1f, 500).ToArray();
        var read1 = rb.Read(out1);
        Assert.Equal(500, read1);
        Assert.Equal(0f, out1[0]);
        Assert.Equal(499f, out1[499]);

        var second = Enumerable.Range(1000, 600).Select(i => (float)i).ToArray();
        var written2 = rb.Write(second);
        Assert.Equal(600, written2);
        Assert.Equal(800, rb.AvailableToRead);

        var out2 = Enumerable.Repeat(-1f, 800).ToArray();
        var read2 = rb.Read(out2);
        Assert.Equal(800, read2);
        Assert.Equal(500f, out2[0]);
        Assert.Equal(699f, out2[199]);
        Assert.Equal(1000f, out2[200]);
        Assert.Equal(1599f, out2[799]);
    }

    [Fact(DisplayName = "LockFreeAudioRingBuffer clamps capacity, drops overflow cleanly, and supports reset()")]
    public void RingBufferCapacityOverflowAndReset()
    {
        var tiny = new LockFreeAudioRingBuffer(minimumCapacity: 0);
        Assert.Equal(LockFreeAudioRingBuffer.MinCapacity, tiny.Capacity);
        Assert.Equal(0, tiny.AvailableToRead);
        Assert.Equal(LockFreeAudioRingBuffer.MinCapacity, tiny.AvailableToWrite);

        var negative = new LockFreeAudioRingBuffer(minimumCapacity: -256);
        Assert.Equal(LockFreeAudioRingBuffer.MinCapacity, negative.Capacity);

        var rounded = new LockFreeAudioRingBuffer(minimumCapacity: 1025);
        Assert.Equal(2048, rounded.Capacity);

        // Overflow writes drop samples past capacity without corrupting buffered data
        var oversized = Enumerable.Range(0, tiny.Capacity + 250).Select(i => (float)i).ToArray();
        var written = tiny.Write(oversized);
        Assert.Equal(tiny.Capacity, written);
        Assert.Equal(tiny.Capacity, tiny.AvailableToRead);
        Assert.Equal(0, tiny.AvailableToWrite);

        float[] extra = [99, 100];
        var extraWritten = tiny.Write(extra);
        Assert.Equal(0, extraWritten);

        // Read a partial slice, verify order, then reset()
        var slice = Enumerable.Repeat(-1f, 200).ToArray();
        var readSlice = tiny.Read(slice);
        Assert.Equal(200, readSlice);
        Assert.Equal(0f, slice[0]);
        Assert.Equal(199f, slice[^1]);
        Assert.Equal(tiny.Capacity - 200, tiny.AvailableToRead);
        Assert.Equal(200, tiny.AvailableToWrite);

        tiny.Reset();
        Assert.Equal(0, tiny.AvailableToRead);
        Assert.Equal(tiny.Capacity, tiny.AvailableToWrite);

        var emptyOut = Enumerable.Repeat(-1f, 16).ToArray();
        var readAfterReset = tiny.Read(emptyOut);
        Assert.Equal(0, readAfterReset);

        // Buffer remains fully usable after reset()
        var fresh = Enumerable.Range(1, 32).Select(i => i * 2f).ToArray();
        var writtenFresh = tiny.Write(fresh);
        Assert.Equal(32, writtenFresh);
        var freshOut = new float[32];
        var readFresh = tiny.Read(freshOut);
        Assert.Equal(32, readFresh);
        Assert.Equal(fresh, freshOut);
    }

    [Fact(DisplayName = "AudioOutputRouteMonitor.isLikelyHeadphones classifies headphones, headsets, and loudspeakers accurately")]
    public void AudioOutputRouteHeadphoneClassification()
    {
        // 1. Wired headphone jack ('hdpn') -> headphones (bypass AEC)
        Assert.True(AudioOutputRouteMonitor.IsLikelyHeadphones(AudioDeviceTransportType.BuiltIn, AudioOutputRouteMonitor.HeadphoneDataSource, "External Headphones"));
        Assert.True(AudioOutputRouteMonitor.IsLikelyHeadphones(AudioDeviceTransportType.BuiltIn, AudioOutputRouteMonitor.HeadphoneDataSource, "MacBook Pro Speakers"));

        // 2. Bluetooth AirPods and headsets -> headphones (bypass AEC)
        Assert.True(AudioOutputRouteMonitor.IsLikelyHeadphones(AudioDeviceTransportType.Bluetooth, null, "Alice's AirPods Pro"));
        Assert.True(AudioOutputRouteMonitor.IsLikelyHeadphones(AudioDeviceTransportType.BluetoothLE, null, "Office Bluetooth Headset"));

        // 3. USB headphones / headsets -> headphones (bypass AEC)
        Assert.True(AudioOutputRouteMonitor.IsLikelyHeadphones(AudioDeviceTransportType.Usb, null, "USB-C Headphones"));
        Assert.True(AudioOutputRouteMonitor.IsLikelyHeadphones(AudioDeviceTransportType.Usb, null, "Jabra Evolve2 Headset"));
        Assert.True(AudioOutputRouteMonitor.IsLikelyHeadphones(AudioDeviceTransportType.Usb, null, "Studio In-Ear Monitor"));

        // 4. Built-in internal speakers ('ispk') -> loudspeakers (enable AEC)
        Assert.False(AudioOutputRouteMonitor.IsLikelyHeadphones(AudioDeviceTransportType.BuiltIn, AudioOutputRouteMonitor.InternalSpeakerDataSource, "MacBook Pro Speakers"));

        // 5. Studio Display, HDMI, HomePod, and Bluetooth speakers -> loudspeakers (enable AEC)
        Assert.False(AudioOutputRouteMonitor.IsLikelyHeadphones(AudioDeviceTransportType.DisplayPort, null, "Studio Display Speakers"));
        Assert.False(AudioOutputRouteMonitor.IsLikelyHeadphones(AudioDeviceTransportType.Hdmi, null, "LG UltraFine HDMI"));
        Assert.False(AudioOutputRouteMonitor.IsLikelyHeadphones(AudioDeviceTransportType.AirPlay, null, "Conference Room HomePod"));
        Assert.False(AudioOutputRouteMonitor.IsLikelyHeadphones(AudioDeviceTransportType.Bluetooth, null, "Bose Portable Speaker"));

        // 6. AudioOutputRouteInfo.shouldEnableAEC is the exact inverse of isHeadphones
        var headphonesRoute = new AudioOutputRouteInfo(
            DeviceId: "42",
            DeviceName: "AirPods Pro",
            TransportType: AudioDeviceTransportType.Bluetooth,
            DataSource: null,
            IsHeadphones: true);
        var speakerRoute = new AudioOutputRouteInfo(
            DeviceId: "43",
            DeviceName: "MacBook Pro Speakers",
            TransportType: AudioDeviceTransportType.BuiltIn,
            DataSource: AudioOutputRouteMonitor.InternalSpeakerDataSource,
            IsHeadphones: false);
        Assert.False(headphonesRoute.ShouldEnableAEC);
        Assert.True(speakerRoute.ShouldEnableAEC);
    }
}
