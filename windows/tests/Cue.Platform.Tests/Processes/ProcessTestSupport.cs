using System.Diagnostics;
using System.Text;
using Cue.Core.Agents;

namespace Cue.Platform.Tests.Processes;

internal static class ProcessTestSupport
{
    public static string ChildTree => Path.Combine(AppContext.BaseDirectory, "Cue.TestChildTree.exe");

    public static ProcessLaunchSpec Child(params string[] arguments) =>
        new() { Executable = ChildTree, Arguments = arguments };

    public static Task<string> ReadAllAsync(Stream stream) =>
        Task.Run(() =>
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            return reader.ReadToEnd();
        });

    public static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < timeout, $"timed out after {timeout.TotalSeconds}s waiting for {what}");
            await Task.Delay(50);
        }
    }

    public static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Number of Cue.TestChildTree processes in the tree rooted at (and including) <paramref name="rootPid"/>.</summary>
    public static List<int> ChildTreePids(int rootPid)
    {
        var pids = new List<int>();
        foreach (var pid in Windows.Processes.ProcessTree.Descendants(rootPid).Prepend(rootPid))
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.ProcessName == "Cue.TestChildTree")
                {
                    pids.Add(pid);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
            }
        }
        return pids;
    }
}
