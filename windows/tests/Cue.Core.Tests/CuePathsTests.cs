using Cue.Core.Platform;

namespace Cue.Core.Tests;

[CollectionDefinition(nameof(CuePathsTests), DisableParallelization = true)]
[Collection(nameof(CuePathsTests))]
public sealed class CuePathsTests
{
    [Fact]
    public void ExpandTildeExpandsHomePrefixesAndRespectsHomeOverride()
    {
        var originalHome = CuePaths.Home;
        try
        {
            const string fakeHome = @"C:\Users\cue-test-home";
            CuePaths.Home = () => fakeHome;

            Assert.Equal(fakeHome, CuePaths.ExpandTilde("~"));
            Assert.Equal(Path.Join(fakeHome, "a"), CuePaths.ExpandTilde("~/a"));
            Assert.Equal(Path.Join(fakeHome, "a"), CuePaths.ExpandTilde(@"~\a"));
            Assert.Equal("~other/a", CuePaths.ExpandTilde("~other/a"));
            Assert.Equal(@"C:\abs\path", CuePaths.ExpandTilde(@"C:\abs\path"));
            Assert.Equal("", CuePaths.ExpandTilde(""));
        }
        finally
        {
            CuePaths.Home = originalHome;
        }
    }
}
