// Child processes for the process host tests. Modes:
//   --depth N               spawn a copy of itself N levels deep, then sleep
//   --echo <text>           print one line and exit
//   --print-env <NAME>      print the variable, or <unset>, and exit
//   --host-jobbed --depth N launch `--depth N` through JobObjectProcessLauncher, print the child PID, then sleep

using System.Diagnostics;
using System.Globalization;
using Cue.Core.Agents;
using Cue.Platform.Windows.Processes;

// Bounded so that a failed test never leaves a process behind for long.
var sleep = TimeSpan.FromMinutes(2);
var self = Environment.ProcessPath!;

switch (args)
{
    case ["--echo", var text]:
        Console.WriteLine(text);
        return 0;

    case ["--print-env", var name]:
        Console.WriteLine(Environment.GetEnvironmentVariable(name) ?? "<unset>");
        return 0;

    case ["--depth", var levels]:
        var depth = int.Parse(levels, CultureInfo.InvariantCulture);
        if (depth > 0)
        {
            var child = new ProcessStartInfo(self) { UseShellExecute = false };
            child.ArgumentList.Add("--depth");
            child.ArgumentList.Add((depth - 1).ToString(CultureInfo.InvariantCulture));
            using var started = Process.Start(child);
        }
        Thread.Sleep(sleep);
        return 0;

    case ["--host-jobbed", "--depth", var levels]:
        await using (var jobbed = new JobObjectProcessLauncher().Start(
            new ProcessLaunchSpec { Executable = self, Arguments = ["--depth", levels] }))
        {
            Console.WriteLine(jobbed.Id.ToString(CultureInfo.InvariantCulture));
            Console.Out.Flush();
            Thread.Sleep(sleep);
        }
        return 0;

    default:
        Console.Error.WriteLine("usage: --depth N | --echo <text> | --print-env <NAME> | --host-jobbed --depth N");
        return 2;
}
