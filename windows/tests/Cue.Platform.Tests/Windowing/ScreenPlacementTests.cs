using Cue.Platform.Windows.Windowing;

namespace Cue.Platform.Tests.Windowing;

public sealed class ScreenPlacementTests
{
    private static readonly MonitorArea Primary =
        new(new PixelRect(0, 0, 3840, 2160), new PixelRect(0, 0, 3840, 2088), 1.5, IsPrimary: true);

    private static readonly MonitorArea Left =
        new(new PixelRect(-1920, 0, 1920, 1080), new PixelRect(-1920, 0, 1920, 1032), 1.0, IsPrimary: false);

    [Fact]
    public void TheHudStartsAtTheTopRightScaledToTheMonitor()
    {
        var (width, height) = ScreenPlacement.HudSize(Primary);

        var rect = ScreenPlacement.TopRight(Primary, width, height);

        Assert.Equal((400.0, 660.0), (width, height));
        Assert.Equal(new PixelRect(3840 - 600 - 27, 27, 600, 990), rect);
    }

    [Fact]
    public void BannersStackUpwardFromTheBottomRight()
    {
        var first = ScreenPlacement.BottomRight(Left, 356, 76);
        var second = ScreenPlacement.BottomRight(Left, 356, 76, offsetDip: 84);

        Assert.Equal(new PixelRect(-374, 938, 356, 76), first);
        Assert.Equal(first with { Y = first.Y - 84 }, second);
    }

    [Fact]
    public void AWindowStillReachableStaysPut()
    {
        var onLeft = new PixelRect(-1800, 100, 400, 600);

        Assert.Equal(onLeft, ScreenPlacement.EnsureOnScreen(onLeft, [Primary, Left]));
    }

    [Fact]
    public void AWindowOnAMissingMonitorMovesToThePrimary()
    {
        var onLeft = new PixelRect(-1800, 100, 400, 600);

        var moved = ScreenPlacement.EnsureOnScreen(onLeft, [Primary]);

        Assert.True(moved.X >= 0 && moved.Right <= Primary.Work.Right && moved.Y >= 0);
    }

    [Fact]
    public void EachArrangementHasItsOwnKeyWhateverTheOrder()
    {
        Assert.Equal(
            ScreenPlacement.ConfigurationKey([Primary, Left]),
            ScreenPlacement.ConfigurationKey([Left, Primary]));
        Assert.NotEqual(
            ScreenPlacement.ConfigurationKey([Primary, Left]),
            ScreenPlacement.ConfigurationKey([Primary]));
    }
}
