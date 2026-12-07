// Ported from Tests/CueCoreTests/OrchestratorAndPromptsTests.swift @ upstream 3c93cab
// Plan 008 ports the HeuristicSpeechTrigger tests; the rest of the suite follows in plans 011, 012 and 019.

using Cue.Core.Agents;
using Cue.Core.Models;

namespace Cue.Core.Tests;

public class OrchestratorAndPromptsTests
{
    [Fact(DisplayName = "HeuristicSpeechTrigger filters filler, detects questions, and detects non-question research topics")]
    public void HeuristicSpeechTriggerBehavior()
    {
        TranscriptSegment[] filler =
        [
            new(AudioChannel.RemoteSystem, "Yeah, okay, uh-huh."),
            new(AudioChannel.LocalMic, "Sounds good, thanks."),
        ];
        Assert.False(HeuristicSpeechTrigger.IsSubstantive(filler));
        Assert.False(HeuristicSpeechTrigger.ContainsLikelyQuestion(filler));
        Assert.False(HeuristicSpeechTrigger.ContainsResearchSignal(filler));

        TranscriptSegment[] nonQuestion = [new(AudioChannel.RemoteSystem, "That slide show was somewhat interesting.")];
        Assert.True(HeuristicSpeechTrigger.IsSubstantive(nonQuestion));
        Assert.False(HeuristicSpeechTrigger.ContainsLikelyQuestion(nonQuestion));

        // Direct compound question
        TranscriptSegment[] question = [new(AudioChannel.RemoteSystem, "How does enterprise pricing compare across US and EU?")];
        Assert.True(HeuristicSpeechTrigger.ContainsLikelyQuestion(question));

        // Non-question research topic (named partner + contract mention, no question mark!)
        TranscriptSegment[] topicMention = [new(AudioChannel.RemoteSystem, "We have been reviewing the Northwind partnership and the Q4 contract terms.")];
        Assert.False(HeuristicSpeechTrigger.ContainsLikelyQuestion(topicMention));
        Assert.True(HeuristicSpeechTrigger.ContainsResearchSignal(topicMention));
    }

    [Fact(DisplayName = "HeuristicSpeechTrigger rejects banter/backchannels while triggering on real questions and named entities")]
    public void HeuristicSpeechTriggerBanterRejectionAndRealSignals()
    {
        string[] banterLines =
        [
            "Yeah?",
            "Good point",
            "Yeah, okay. That's funny.",
            "I know what you mean",
        ];

        foreach (var line in banterLines)
        {
            TranscriptSegment[] segments = [new(AudioChannel.RemoteSystem, line)];
            Assert.False(HeuristicSpeechTrigger.IsSubstantive(segments), $"Expected banter rejected: {line}");
            Assert.False(HeuristicSpeechTrigger.ContainsLikelyQuestion(segments), $"Expected non-question: {line}");
            Assert.False(HeuristicSpeechTrigger.ContainsResearchSignal(segments), $"Expected no research signal: {line}");
        }

        // Real questions still trigger
        TranscriptSegment[] directQuestion = [new(AudioChannel.RemoteSystem, "What is our Q4 launch target for enterprise?")];
        Assert.True(HeuristicSpeechTrigger.IsSubstantive(directQuestion));
        Assert.True(HeuristicSpeechTrigger.ContainsLikelyQuestion(directQuestion));

        TranscriptSegment[] implicitQuestion = [new(AudioChannel.RemoteSystem, "So how long will the vendor audit take")];
        Assert.True(HeuristicSpeechTrigger.IsSubstantive(implicitQuestion));
        Assert.True(HeuristicSpeechTrigger.ContainsLikelyQuestion(implicitQuestion));

        // Named-entity mentions without question marks still trigger research signal & substantiveness
        TranscriptSegment[] personMention = [new(AudioChannel.RemoteSystem, "We spoke with Jordan Miller about this earlier.")];
        Assert.True(HeuristicSpeechTrigger.IsSubstantive(personMention));
        Assert.True(HeuristicSpeechTrigger.ContainsResearchSignal(personMention));

        TranscriptSegment[] orgMention = [new(AudioChannel.LocalMic, "Let's check in with Beacon Capital next Tuesday.")];
        Assert.True(HeuristicSpeechTrigger.IsSubstantive(orgMention));
        Assert.True(HeuristicSpeechTrigger.ContainsResearchSignal(orgMention));
    }

    [Fact(DisplayName = "HeuristicSpeechTrigger.isBackchannelOnly filters short backchannels while keeping questions, figures, and substantive phrases")]
    public void HeuristicSpeechTriggerIsBackchannelOnly()
    {
        string[] backchannelCases =
        [
            "Yeah.",
            "Right, right.",
            "Got it.",
            "Makes sense",
            "Yeah, makes sense",
            "Cool",
            "Thanks!",
        ];
        foreach (var text in backchannelCases)
        {
            var segment = new TranscriptSegment(AudioChannel.RemoteSystem, text);
            Assert.True(HeuristicSpeechTrigger.IsBackchannelOnly(segment), $"Expected backchannel to return true: {text}");
        }

        string[] nonBackchannelCases =
        [
            "Right?",
            "$40M",
            "Send the deck",
            "What terms",
        ];
        foreach (var text in nonBackchannelCases)
        {
            var segment = new TranscriptSegment(AudioChannel.RemoteSystem, text);
            Assert.False(HeuristicSpeechTrigger.IsBackchannelOnly(segment), $"Expected non-backchannel to return false: {text}");
        }
    }
}
