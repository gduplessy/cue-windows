using System.Text;
using Cue.Core.Vision;
using Cue.Platform.Windows.Vision;
using Cue.Speech;

namespace Cue.Platform.Tests;

public sealed class ReviewStoreTests
{
    [Fact]
    public void RemotePitchIsOptInAndSuppressesSilence()
    {
        var meter = new RemotePitch();
        float[] tone = [.. Enumerable.Range(0, 1600).Select(n => (float)Math.Sin(n * Math.PI / 40))];
        meter.Sample(tone);
        Assert.Equal(0, meter.Hertz);
        meter.Enabled = true;
        meter.Sample(tone);
        Assert.InRange(meter.Hertz, 197, 203);
        meter.Sample(new float[1600]);
        Assert.Equal(0, meter.Hertz);
        meter.Sample(tone);
        meter.Enabled = false;
        Assert.Equal(0, meter.Hertz);
    }

    [Fact]
    public void ProtectedReviewsRoundTripIndependentlyAndCanBeDeleted()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new ReviewStore(root.FullName);
            var review = new Review();
            review.Add(new(200, "speech", "Confidential example", End: 2400));
            review.Add(new(300, "audio", Value: .3, Pitch: 120));
            review.Add(new(500, "face", X: .854));
            var saved = SavedReview.Capture(review, "Interview");
            store.Save(saved);
            string path = Assert.Single(root.GetFiles()).FullName;
            Assert.DoesNotContain("Confidential", Encoding.UTF8.GetString(File.ReadAllBytes(path)), StringComparison.Ordinal);
            var restored = store.Load(saved.Id)!.Restore();
            Assert.Equal("Confidential example", Assert.Single(restored.Entries).Text);
            Assert.Equal(120, Assert.Single(restored.Audio).Pitch);
            Assert.Empty(restored.Frames);
            File.WriteAllText(path, "corrupt");
            Assert.Null(store.Load(saved.Id));
            var second = SavedReview.Capture(review, "Another interview");
            store.Save(second);
            store.Delete(saved.Id);
            Assert.Equal(second.Id, Assert.Single(store.List()));
            Assert.NotNull(store.Load(second.Id));
        }
        finally { root.Delete(recursive: true); }
    }
}
