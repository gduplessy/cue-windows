using Cue.Platform.Windows.Windowing;

namespace Cue.Platform.Tests.Windowing;

public sealed class StealthFallbackTests
{
    /// <summary>Rejects the listed modes with the given Win32 error.</summary>
    private sealed class FakeAffinity(int error, params uint[] rejected) : IDisplayAffinityApi
    {
        private uint _mode;

        public List<uint> Requested { get; } = [];

        public bool Unreadable { get; init; }

        public int SetMode(uint mode)
        {
            Requested.Add(mode);
            if (rejected.Contains(mode))
            {
                return error;
            }
            _mode = mode;
            return 0;
        }

        public uint? ReadMode() => Unreadable ? null : _mode;
    }

    [Fact]
    public void SuccessHasNoWarning()
    {
        var result = StealthWindow.Apply(new FakeAffinity(0), enabled: true);

        Assert.True(result.IsHidden);
        Assert.Null(result.Warning);
    }

    [Fact]
    public void TurningOffClearsTheAffinity()
    {
        var api = new FakeAffinity(0);
        StealthWindow.Apply(api, enabled: true);

        var result = StealthWindow.Apply(api, enabled: false);

        Assert.Equal(DisplayAffinity.None, result.Readback);
        Assert.False(result.IsHidden);
        Assert.Null(result.Warning);
    }

    [Fact]
    public void AnOldBuildFallsBackToTheBlackBox()
    {
        var api = new FakeAffinity(87, DisplayAffinity.ExcludeFromCapture);

        var result = StealthWindow.Apply(api, enabled: true);

        Assert.Equal([DisplayAffinity.ExcludeFromCapture, DisplayAffinity.Monitor], api.Requested);
        Assert.Equal(DisplayAffinity.Monitor, result.Readback);
        Assert.False(result.IsHidden);
        Assert.Equal(StealthResult.LimitedWarning, result.Warning);
    }

    [Theory]
    [InlineData(5, new uint[] { 0x11 })]
    [InlineData(87, new uint[] { 0x11, 0x01 })]
    public void OtherFailuresReportThatTheHudIsVisible(int error, uint[] rejected)
    {
        var result = StealthWindow.Apply(new FakeAffinity(error, rejected), enabled: true);

        Assert.Equal(DisplayAffinity.None, result.Readback);
        Assert.Equal(error, result.Win32Error);
        Assert.Equal(StealthResult.UnavailableWarning, result.Warning);
    }

    [Fact]
    public void StealthWindowsDoesNotConfirmIsNeverReported()
    {
        var result = StealthWindow.Apply(new FakeAffinity(0) { Unreadable = true }, enabled: true);

        Assert.False(result.IsHidden);
        Assert.Equal(StealthResult.UnavailableWarning, result.Warning);
    }
}
