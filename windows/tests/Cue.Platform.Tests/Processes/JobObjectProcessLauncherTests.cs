using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Cue.Platform.Windows.Processes;
using static Cue.Platform.Tests.Processes.ProcessTestSupport;

namespace Cue.Platform.Tests.Processes;

[Collection(ProcessSpawningCollection.Name)]
public class JobObjectProcessLauncherTests
{
    private readonly JobObjectProcessLauncher _launcher = new();

    [Fact]
    public async Task KillingJobKillsGrandchildren()
    {
        var process = _launcher.Start(Child("--depth", "3"));
        List<int> tree;
        try
        {
            await WaitUntilAsync(() => ChildTreePids(process.Id).Count == 4, TimeSpan.FromSeconds(20), "4 processes");
            tree = [.. Windows.Processes.ProcessTree.Descendants(process.Id).Prepend(process.Id)];
        }
        finally
        {
            await process.DisposeAsync();
        }

        await WaitUntilAsync(() => !tree.Any(IsAlive), TimeSpan.FromSeconds(2), "the tree to die");
    }

    [Fact]
    public async Task HostCrashKillsTree()
    {
        var startInfo = new ProcessStartInfo(ChildTree)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "--host-jobbed", "--depth", "3" })
        {
            startInfo.ArgumentList.Add(argument);
        }
        using var host = Process.Start(startInfo)!;
        List<int> tree = [];
        try
        {
            var line = await host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            var childPid = int.Parse(line!, System.Globalization.CultureInfo.InvariantCulture);
            await WaitUntilAsync(() => ChildTreePids(childPid).Count == 4, TimeSpan.FromSeconds(20), "4 processes");
            tree = [.. Windows.Processes.ProcessTree.Descendants(childPid).Prepend(childPid)];
        }
        finally
        {
            host.Kill(); // the host only, not its tree
        }

        await WaitUntilAsync(() => !tree.Any(IsAlive), TimeSpan.FromSeconds(3), "the tree to die");
    }

    [Fact]
    public async Task ConcurrentLaunchesReachEof()
    {
        for (var round = 0; round < 5; round++)
        {
            using var start = new ManualResetEventSlim();
            var sleeperTask = Task.Run(() =>
            {
                start.Wait();
                return _launcher.Start(Child("--depth", "0"));
            });
            var echoTask = Task.Run(() =>
            {
                start.Wait();
                return _launcher.Start(Child("--echo", "hi"));
            });
            start.Set();

            await using var sleeper = await sleeperTask;
            await using var echo = await echoTask;
            var output = await ReadAllAsync(echo.StandardOutput).WaitAsync(TimeSpan.FromSeconds(20));

            Assert.Equal("hi", output.Trim());
            Assert.False(sleeper.WaitForExitAsync().IsCompleted);
        }
    }

    [Fact]
    public async Task ExitCodeIsReported()
    {
        await using var process = _launcher.Start(Child("--nonsense"));

        Assert.Equal(2, await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void CommandLineQuotingRoundTrips()
    {
        string[] cases =
        [
            "", "plain", "has space", "a\"b", @"C:\path\", "trailing space\\", "back\\\\\"slash",
            """{"alwaysThinkingEnabled":false}""", "Priya Nair — café",
        ];
        var builder = new StringBuilder("x.exe");
        foreach (var argument in cases)
        {
            CommandLine.Append(builder, argument);
        }

        Assert.Equal(cases, ParseArguments(builder.ToString()).Skip(1));
    }

    [Fact]
    public void CommandLineLimitThrows206()
    {
        var before = ChildTreePids(Environment.ProcessId).Count;

        var error = Assert.Throws<Win32Exception>(() => _launcher.Start(Child("--echo", new string('x', 40_000))));

        Assert.Equal(206, error.NativeErrorCode);
        Assert.True(ChildTreePids(Environment.ProcessId).Count <= before);
    }

    [Fact]
    public void MissingExecutableThrows()
    {
        var spec = Child() with { Executable = Path.Combine(AppContext.BaseDirectory, "no-such-cli.exe") };

        var error = Assert.Throws<Win32Exception>(() => _launcher.Start(spec));

        Assert.Equal(2, error.NativeErrorCode);
    }

    [Fact]
    public async Task EnvironmentOverridesApplied()
    {
        Environment.SetEnvironmentVariable("CUE_TEST_REMOVE", "1");
        try
        {
            var overrides = new Dictionary<string, string?> { ["CUE_TEST_FOO"] = "bar", ["CUE_TEST_REMOVE"] = null };

            Assert.Equal("bar", await PrintAsync("CUE_TEST_FOO", overrides));
            Assert.Equal("<unset>", await PrintAsync("CUE_TEST_REMOVE", overrides));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CUE_TEST_REMOVE", null);
        }
    }

    [Fact]
    public async Task RepeatedShortLivedLaunchesCleanUpProcesses()
    {
        var before = ChildTreePids(Environment.ProcessId).Count;

        for (var i = 0; i < 50; i++)
        {
            await using var process = _launcher.Start(Child("--echo", "hi"));
            var output = await ReadAllAsync(process.StandardOutput).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal("hi", output.Trim());
            Assert.Equal(0, await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)));
        }

        await WaitUntilAsync(
            () => ChildTreePids(Environment.ProcessId).Count <= before,
            TimeSpan.FromSeconds(5),
            "all short-lived children to clean up");
    }

    [Fact]
    public async Task DisposingActiveProcessWhileRunningTearsDownCleanly()
    {
        for (var round = 0; round < 10; round++)
        {
            var process = _launcher.Start(Child("--depth", "0"));
            var pid = process.Id;
            Assert.False(process.WaitForExitAsync().IsCompleted);

            await process.DisposeAsync();
            await process.DisposeAsync(); // idempotent

            await WaitUntilAsync(() => !IsAlive(pid), TimeSpan.FromSeconds(5), $"child {pid} to exit after immediate dispose");
        }
    }

    private async Task<string> PrintAsync(string name, IReadOnlyDictionary<string, string?> overrides)
    {
        await using var process = _launcher.Start(Child("--print-env", name) with { EnvironmentOverrides = overrides });
        return (await ReadAllAsync(process.StandardOutput).WaitAsync(TimeSpan.FromSeconds(20))).Trim();
    }

    private static string[] ParseArguments(string commandLine)
    {
        var pointer = CommandLineToArgvW(commandLine, out var count);
        Assert.NotEqual(nint.Zero, pointer);
        try
        {
            var arguments = new string[count];
            for (var i = 0; i < count; i++)
            {
                arguments[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, i * nint.Size))!;
            }
            return arguments;
        }
        finally
        {
            LocalFree(pointer);
        }
    }

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CommandLineToArgvW(string commandLine, out int argumentCount);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LocalFree(nint memory);
}
