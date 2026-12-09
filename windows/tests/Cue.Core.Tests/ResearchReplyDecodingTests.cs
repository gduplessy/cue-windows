// Windows: research replies with text after the JSON object; no Swift counterpart.
using Cue.Core.Agents;

namespace Cue.Core.Tests;

public class ResearchReplyDecodingTests
{
    // The shape seen in the plan 029 real-CLI soak: a fenced object, then prose that has braces of its own.
    private const string NotFoundWithRationale = """
        ```json
        {
          "found": false
        }
        ```

        **Rationale:**
        No tools are available, so the instruction to return `{"found": false}` applies.
        """;

    [Fact(DisplayName = "A research reply with braces after the JSON object still decodes")]
    public void TrailingTextWithBraces()
    {
        // The shared decoder keeps the upstream first-to-last-brace rule, which cannot read this.
        Assert.Null(PromptTemplates.DecodeJSON<ResearchWorkerOutput>(NotFoundWithRationale));

        var decoded = PromptTemplates.DecodeResearchReply(NotFoundWithRationale);

        Assert.NotNull(decoded);
        Assert.False(decoded.Found);
    }

    [Fact(DisplayName = "The first object wins, with nested objects and braces inside strings intact")]
    public void FirstObjectWins()
    {
        var decoded = PromptTemplates.DecodeResearchReply("""
            Result: {"found":true,"title":"A } in a title","links":[{"label":"Doc","url":"https://example.com"}]}
            For comparison, a miss would be {"found":false}.
            """);

        Assert.NotNull(decoded);
        Assert.True(decoded.Found);
        Assert.Equal("A } in a title", decoded.Title);
        Assert.Equal("Doc", Assert.Single(decoded.Links!.Value).Label);
    }

    [Theory(DisplayName = "Replies without a complete leading research object still fail")]
    [InlineData("")]
    [InlineData("No JSON here.")]
    [InlineData("""{"found":true,"title":"cut off""")]
    [InlineData("""Template {name} first, then {"found":false}""")]
    [InlineData("""{"title":"no found key"} then {"found":false}""")]
    public void Unreadable(string reply) => Assert.Null(PromptTemplates.DecodeResearchReply(reply));
}
