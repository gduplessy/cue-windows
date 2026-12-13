using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Cue.Core.Platform;
using Cue.Core.Vision;

namespace Cue.App.Vision;

internal static class VisionWorker
{
    private static string Root => Path.Combine(CuePaths.LocalAppData(), "Cue", "Vision");
    private static string Runtime => Path.Combine(Root, "runtime");
    private static string Python => Path.Combine(Runtime, "Scripts", "python.exe");
    private static string Folder => Path.Combine(AppContext.BaseDirectory, "vision");
    public static bool Installed => File.Exists(Python) && File.Exists(Path.Combine(Root, "face.task"))
        && File.Exists(Path.Combine(Root, "pose.task")) && File.Exists(Path.Combine(Root, "ready-v1"));

    public static async Task InstallAsync(CancellationToken token)
    {
        var uv = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(Path.IsPathFullyQualified).Select(p => Path.Combine(p, "uv.exe")).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("Install uv and restart Cue.");
        Directory.CreateDirectory(Root);
        var sync = StartInfo(uv, ["sync", "--frozen", "--no-dev", "--no-install-project", "--python", "3.12"]);
        sync.Environment["UV_PROJECT_ENVIRONMENT"] = Runtime;
        await RunAsync(sync, null, token);
        await RunAsync(StartInfo(Python, ["-I", "models.py", Root]), null, token);
        await File.WriteAllTextAsync(Path.Combine(Root, "ready-v1"), "", token);
    }

    public static Task AnalyzeAsync(string[] source, Action<Observation> receive, CancellationToken token) =>
        RunAsync(StartInfo(Python, ["-I", "-u", "worker.py", Root, .. source, "--watch"]), receive, token);

    private static ProcessStartInfo StartInfo(string binary, string[] args)
    {
        var info = new ProcessStartInfo(binary)
        {
            WorkingDirectory = Folder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    private static async Task RunAsync(ProcessStartInfo info, Action<Observation>? receive, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException();
        try
        {
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            bool complete = receive is null;
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (receive is null) continue;
                var item = JsonSerializer.Deserialize<Observation>(line) ?? throw new InvalidDataException();
                if (item.Kind == "done") complete = true;
                else receive(item);
            }
            await Task.WhenAll(process.WaitForExitAsync(token), errors);
            if (process.ExitCode != 0 || !complete) throw new InvalidDataException();
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* exited while cancelling */ }
            }
        }
    }
}
