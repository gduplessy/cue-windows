using System.Diagnostics;
using Cue.Platform.Tests.Processes;
using Cue.Platform.Windows.Detection;

namespace Cue.Platform.Tests.Detection;

[Collection(ProcessSpawningCollection.Name)]
public class ProcessAndSystemEventsTests
{
    private static Func<int, ProcessNode?> Tree(params (int Pid, int Parent, string Exe, long Created)[] nodes)
    {
        var map = nodes.ToDictionary(n => n.Pid, n => new ProcessNode(n.Parent, n.Exe, n.Created));
        return pid => map.TryGetValue(pid, out var node) ? node : null;
    }

    [Fact]
    public void WebViewHostSkipsWebViewAncestors()
    {
        var tree = Tree(
            (1, 0, "ms-teams.exe", 10),
            (2, 1, ProcessAncestry.WebViewExe, 20),
            (3, 2, ProcessAncestry.WebViewExe, 30));

        Assert.Equal((1, "ms-teams.exe"), ProcessAncestry.FindWebViewHost(3, tree));
        Assert.Equal(1, ProcessAncestry.FindRoot(3, tree));
        Assert.Null(ProcessAncestry.FindWebViewHost(1, tree));
    }

    [Fact]
    public void UnknownOrReusedParentIsIgnored()
    {
        var orphan = Tree((3, 2, ProcessAncestry.WebViewExe, 30));
        Assert.Null(ProcessAncestry.FindWebViewHost(3, orphan));
        Assert.Equal(3, ProcessAncestry.FindRoot(3, orphan));

        // Pid 2 was created after its supposed child: the pid was reused.
        var reused = Tree((2, 0, "chrome.exe", 99), (3, 2, "chrome.exe", 30));
        Assert.Equal(3, ProcessAncestry.FindRoot(3, reused));
    }

    [Fact]
    public void RootIsTheTopmostSameExeAncestor()
    {
        var tree = Tree(
            (1, 0, "explorer.exe", 1),
            (2, 1, "chrome.exe", 2),
            (3, 2, "chrome.exe", 3),
            (4, 3, "chrome.exe", 4));

        Assert.Equal(2, ProcessAncestry.FindRoot(4, tree));
    }

    [Fact]
    public void RootClimbsSameFamilyHelpersAndStopsAtUnrelatedParent()
    {
        var zoomTree = Tree(
            (1, 0, "explorer.exe", 1),
            (2, 1, "zoom.exe", 2),
            (3, 2, "aomhost64.exe", 3),
            (4, 2, "cpthost.exe", 4));

        Assert.Equal(2, ProcessAncestry.FindRoot(3, zoomTree));
        Assert.Equal(2, ProcessAncestry.FindRoot(4, zoomTree));
        Assert.Equal(2, ProcessAncestry.FindRoot(2, zoomTree));
    }

    [Fact]
    public void ImageNameIsTheLowercasedFileName()
    {
        using var self = Process.GetCurrentProcess();

        Assert.Equal(Path.GetFileName(self.MainModule!.FileName).ToLowerInvariant(), ProcessTree.ImageName(self.Id));
        Assert.Null(ProcessTree.ImageName(0));
    }

    [Fact]
    public async Task WatchedProcessExitIsReportedWithTheRequestedPid()
    {
        using var events = new WindowsSystemEvents();
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        events.ProcessExited += pid => exited.TrySetResult(pid);

        // Waits on its redirected stdin until killed.
        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c pause")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        })!;
        events.WatchProcess(child.Id);
        events.WatchProcess(child.Id);
        Assert.False(exited.Task.IsCompleted);

        child.Kill();

        Assert.Equal(child.Id, await exited.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task PowerBroadcastsReportOneWakePerSuspend()
    {
        using var events = new WindowsSystemEvents();
        var sleeps = 0;
        List<double> wakes = [];
        events.WillSleep += _ => sleeps++;
        events.DidWake += (_, duration) => wakes.Add(duration);

        Assert.True(events.IsPowerRegistered);
        events.HandlePowerBroadcast(0x12); // resume without a seen suspend
        events.HandlePowerBroadcast(0x4); // suspend
        events.HandlePowerBroadcast(0x12); // resume automatic
        events.HandlePowerBroadcast(0x7); // resume suspend

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await events.FlushPowerEventsForTestingAsync(cts.Token);

        Assert.Equal(1, sleeps);
        Assert.True(Assert.Single(wakes) >= 0);
    }

    [Fact]
    public async Task PowerBroadcastsDispatchAsynchronouslyInOrderOffCallerThread()
    {
        using var events = new WindowsSystemEvents();
        using var sleepEntered = new ManualResetEventSlim();
        using var allowSleepToFinish = new ManualResetEventSlim();
        using var callerReturned = new ManualResetEventSlim();
        List<(string Kind, int ThreadId)> received = [];

        events.WillSleep += _ =>
        {
            received.Add(("sleep", Environment.CurrentManagedThreadId));
            sleepEntered.Set();
            allowSleepToFinish.Wait(TimeSpan.FromSeconds(5));
        };
        events.DidWake += (_, _) => received.Add(("wake", Environment.CurrentManagedThreadId));

        var callerThreadId = 0;
        var caller = new Thread(() =>
        {
            callerThreadId = Environment.CurrentManagedThreadId;
            events.HandlePowerBroadcast(0x4); // suspend
            events.HandlePowerBroadcast(0x12); // resume automatic
            callerReturned.Set();
        })
        {
            IsBackground = true,
        };
        caller.Start();

        Assert.True(callerReturned.Wait(TimeSpan.FromSeconds(5)));
        caller.Join(TimeSpan.FromSeconds(5));
        Assert.True(sleepEntered.Wait(TimeSpan.FromSeconds(5)));

        allowSleepToFinish.Set();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await events.FlushPowerEventsForTestingAsync(cts.Token);

        Assert.Equal<string>(["sleep", "wake"], received.Select(e => e.Kind));
        Assert.All(received, e => Assert.NotEqual(callerThreadId, e.ThreadId));
    }
}
