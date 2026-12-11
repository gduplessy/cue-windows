using Cue.Platform.Windows.Startup;
using Microsoft.Win32;

namespace Cue.Platform.Tests.Startup;

public sealed class StartupTests : IDisposable
{
    private readonly string _scratchKey = @"Software\CueTests\" + Guid.NewGuid().ToString("N");

    [Fact]
    public void RegistersTheQuotedExecutableAndRemovesIt()
    {
        var registration = new StartupRegistration(@"C:\Program Files\Cue\Cue.exe", _scratchKey);
        Assert.False(registration.IsEnabled);

        registration.SetEnabled(true);
        Assert.True(registration.IsEnabled);
        using (var key = Registry.CurrentUser.OpenSubKey(_scratchKey))
        {
            Assert.Equal("\"C:\\Program Files\\Cue\\Cue.exe\"", key!.GetValue(StartupRegistration.ValueName));
        }
        Assert.False(new StartupRegistration(@"C:\Other\Cue.exe", _scratchKey).IsEnabled);

        registration.SetEnabled(false);
        registration.SetEnabled(false);
        Assert.False(registration.IsEnabled);
    }

    [Fact]
    public void UninstallRemovesOnlyAValueInsideTheInstallFolder()
    {
        var registration = new StartupRegistration(@"C:\Users\a\AppData\Local\CueWindows\current\Cue.App.exe", _scratchKey);
        registration.SetEnabled(true);

        registration.RemoveIfUnder(@"C:\Users\a\AppData\Local\Cue");
        Assert.True(registration.IsEnabled);

        registration.RemoveIfUnder(@"C:\Users\a\AppData\Local\CueWindows\");
        Assert.False(registration.IsEnabled);
    }

    [Fact]
    public void SecondAcquireSignalsTheFirst()
    {
        var name = @"Local\Cue.Tests." + Guid.NewGuid().ToString("N");
        using var shown = new ManualResetEventSlim();
        using var first = SingleInstance.Acquire(name);
        Assert.NotNull(first);
        first.Listen(shown.Set);

        Assert.Null(SingleInstance.Acquire(name));
        Assert.True(shown.Wait(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void ReleasingAllowsAnotherInstance()
    {
        var name = @"Local\Cue.Tests." + Guid.NewGuid().ToString("N");
        SingleInstance.Acquire(name)!.Dispose();

        using var again = SingleInstance.Acquire(name);
        Assert.NotNull(again);
    }

    [Fact]
    public void ListenTwiceAndDisposeTwiceAreIdempotent()
    {
        var name = @"Local\Cue.Tests." + Guid.NewGuid().ToString("N");
        var firstCalls = 0;
        var secondCalls = 0;
        using var secondShown = new ManualResetEventSlim();

        var first = SingleInstance.Acquire(name);
        Assert.NotNull(first);
        first.Listen(() => Interlocked.Increment(ref firstCalls));
        first.Listen(() =>
        {
            Interlocked.Increment(ref secondCalls);
            secondShown.Set();
        });

        Assert.Null(SingleInstance.Acquire(name));
        Assert.True(secondShown.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, Volatile.Read(ref firstCalls));
        Assert.Equal(1, Volatile.Read(ref secondCalls));

        first.Dispose();
        first.Dispose();
        Assert.Throws<ObjectDisposedException>(() => first.Listen(() => { }));

        using var reacquired = SingleInstance.Acquire(name);
        Assert.NotNull(reacquired);
    }

    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(_scratchKey, throwOnMissingSubKey: false);
}
