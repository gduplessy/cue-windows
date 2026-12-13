using Cue.Core.Agents;
using Cue.Core.Vision;

namespace Cue.Core.Tests;

public sealed class VisualReviewTests
{
    [Fact]
    public void MissingAndStaleFacesNeverCarryForward()
    {
        var review = new Review();
        review.Add(new(10, "face", X: .35));
        review.Add(new(400, "gap"));
        review.Add(new(500, "face"));
        Assert.Null(review.FrameAt(9));
        Assert.Equal(.35, review.FrameAt(399)!.X);
        Assert.Equal("gap", review.FrameAt(400)!.Kind);
        Assert.Null(review.FrameAt(1100));
        Assert.Throws<InvalidDataException>(() => review.Add(new(Review.Limit + 1, "face")));
    }

    [Fact]
    public void OutOfOrderCaptionsDoNotLeakFutureOrStaleText()
    {
        var review = new Review();
        review.Add(new(37000, "event", "Hand raised"));
        review.Add(new(36000, "speech", "future", End: 39000));
        review.Add(new(100, "speech", "old"));
        Assert.Null(CoachMoment.At(review, 38000));
        review.Add(new(30000, "speech", "Budget", End: 35000));
        var moment = CoachMoment.At(review, 38000)!;
        Assert.Contains("Budget", moment.Excerpt, StringComparison.Ordinal);
        Assert.Contains("Hand raised", moment.Excerpt, StringComparison.Ordinal);
        Assert.DoesNotContain("old", moment.Excerpt, StringComparison.Ordinal);
        Assert.DoesNotContain("future", moment.Excerpt, StringComparison.Ordinal);
        Assert.Equal(100, review.Entries[0].Ms);
    }

    [Fact]
    public Task CoachUsesIsolatedTextOnlyTurn() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = new OrchestratorSandbox();
        var backend = new RecordingMockBackend(_ => "What changes in June?");
        var call = sandbox.Make(ui, backend: backend);
        var review = new Review();
        review.Add(new(100, "speech", new string('x', 3000)));
        review.Add(new(200, "event", "Head turned"));
        var moment = CoachMoment.At(review, 400)!;
        Assert.True(moment.Excerpt.Length <= 2000);
        Assert.Equal("What changes in June?", await call.VisualQuestionAsync(moment, CancellationToken.None));
        var request = Assert.Single(backend.Requests);
        Assert.Equal(AgentRole.FastCoach, request.Role);
        Assert.True(request.SuppressTrace);
        Assert.False(request.AllowTools || request.AllowWebSearch || request.IncludeMCPServers ||
            request.IncludeCloudMCPServers || request.IncludeUserSkills);
        Assert.Contains("Head turned", request.Prompt, StringComparison.Ordinal);
        Assert.Empty(call.Transcript);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.VisualQuestionAsync(moment, cancel.Token));
        Assert.Single(backend.Requests);
    });

    [Fact]
    public void RatesUseOnlyTrackedExposureAndDistinguishUnavailableFromZero()
    {
        var review = new Review();
        review.Add(new(60000, "duration"));
        review.Add(new(1000, "event", "Hand raised"));
        Assert.Null(SavedReview.Capture(review, "No tracking").Rate("Hand raised"));
        for (int ms = 0; ms < 30000; ms += 250) review.Add(new(ms, "face"));
        review.Add(new(30000, "gap"));
        var saved = SavedReview.Capture(review, "First");
        Assert.Equal(2d, saved.Rate("Hand raised"));
        Assert.Equal(0d, saved.Rate("Head turned"));
        Assert.Null(saved.Rate("Quiet interval"));
        Assert.Empty(saved.Restore().Frames);
    }
}
