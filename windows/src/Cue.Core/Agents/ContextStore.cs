// Ported from Sources/CueCore/Agents/ContextStore.swift @ upstream 3c93cab
// Windows: SEAM from plan 011. Only the nested ActiveCardSummary value type is ported here, because
// PromptTemplates.ResearchWorkerPrompt takes it as a parameter. Plan 012 ports the rest of
// CallContextStore into this partial class (see "Carry-over from plan 011" in plans/012).

using Cue.Core.Models;

namespace Cue.Core.Agents;

public sealed partial class CallContextStore
{
    public record struct ActiveCardSummary
    {
        public ActiveCardSummary(
            string shortID,
            Guid cardID,
            string topicKey,
            string title,
            EquatableArray<string> bullets,
            string? detail = null,
            EquatableArray<string> sources = default,
            EquatableArray<CardLink> links = default,
            CardVisual? visual = null,
            int revision = 1)
        {
            ShortID = shortID;
            CardID = cardID;
            TopicKey = topicKey;
            Title = title;
            Bullets = bullets;
            Detail = detail;
            Sources = sources;
            Links = links;
            Visual = visual;
            Revision = revision;
        }

        public string ShortID { get; init; }

        public Guid CardID { get; init; }

        public string TopicKey { get; set; }

        public string Title { get; set; }

        public EquatableArray<string> Bullets { get; set; }

        public string? Detail { get; set; }

        public EquatableArray<string> Sources { get; set; }

        public EquatableArray<CardLink> Links { get; set; }

        public CardVisual? Visual { get; set; }

        public int Revision { get; set; }
    }
}
