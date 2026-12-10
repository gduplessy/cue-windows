using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.JobObjects;
using Windows.Win32.System.Threading;

namespace CliSpike;

/// <summary>A launched child: raw stdio streams + exit task. Disposing kills the whole tree via the job.</summary>
public sealed class LaunchedProcess : IDisposable
{
    public required int Pid { get; init; }
    public required Stream StdIn { get; init; }
    public required Stream StdOut { get; init; }
    public required Stream StdErr { get; init; }
    public required Task<int> Exited { get; init; }
    public required JobObject Job { get; init; }
    public required string Variant { get; init; }
    internal IDisposable? Owner { get; init; }

    public void Dispose()
    {
        try { StdIn.Dispose(); } catch { }
        Job.Dispose(); // KILL_ON_JOB_CLOSE: terminates every process still in the job
        Owner?.Dispose();
    }
}

/// <summary>Job object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE. One job per launched CLI (not for the Cue process itself).</summary>
public sealed unsafe class JobObject : IDisposable
{
    readonly HANDLE _handle;
    bool _disposed;

    public JobObject()
    {
        _handle = PInvoke.CreateJobObject(null, default(PCWSTR));
        if (_handle.IsNull) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObject");
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!PInvoke.SetInformationJobObject(_handle, JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation, &info, (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SetInformationJobObject");
    }

    internal void Assign(HANDLE process)
    {
        if (!PInvoke.AssignProcessToJobObject(_handle, process))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "AssignProcessToJobObject");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        PInvoke.CloseHandle(_handle);
    }
}

public static unsafe class ProcessHost
{
    const uint PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x00020002;

    /// <summary>V1: Process.Start, then AssignProcessToJobObject. Racy: anything spawned before Assign escapes.</summary>
    public static LaunchedProcess StartV1(string exe, IEnumerable<string> args, IReadOnlyDictionary<string, string?>? envOverrides = null, string? cwd = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = Utf8.NoBom,
            StandardOutputEncoding = Utf8.NoBom,
            StandardErrorEncoding = Utf8.NoBom,
            WorkingDirectory = cwd ?? Environment.CurrentDirectory,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (envOverrides is not null)
            foreach (var (k, v) in envOverrides) { if (v is null) psi.Environment.Remove(k); else psi.Environment[k] = v; }

        var job = new JobObject();
        var p = Process.Start(psi)!;
        job.Assign(new HANDLE(p.Handle));
        return new LaunchedProcess
        {
            Pid = p.Id,
            StdIn = p.StandardInput.BaseStream,
            StdOut = p.StandardOutput.BaseStream,
            StdErr = p.StandardError.BaseStream,
            Exited = p.WaitForExitAsync().ContinueWith(_ => p.ExitCode),
            Job = job,
            Variant = "V1",
            Owner = p,
        };
    }

    /// <summary>
    /// V2: CreateProcessW(CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT),
    /// AssignProcessToJobObject, ResumeThread. Stdio over anonymous pipes; PROC_THREAD_ATTRIBUTE_HANDLE_LIST limits
    /// inheritance to exactly the three child pipe ends (so concurrent launches never leak each other's pipes).
    /// </summary>
    public static LaunchedProcess StartV2(string exe, IEnumerable<string> args, IReadOnlyDictionary<string, string?>? envOverrides = null, string? cwd = null)
    {
        var cmdLine = new StringBuilder();
        CommandLine.Append(cmdLine, exe);
        foreach (var a in args) CommandLine.Append(cmdLine, a);
        if (cmdLine.Length >= 32767)
            throw new Win32Exception(206, $"Command line is {cmdLine.Length} chars; CreateProcessW limit is 32,767");

        var sa = new SECURITY_ATTRIBUTES { nLength = (uint)sizeof(SECURITY_ATTRIBUTES), bInheritHandle = true };
        CreatePipeOrThrow(out var inRead, out var inWrite, &sa);
        CreatePipeOrThrow(out var outRead, out var outWrite, &sa);
        CreatePipeOrThrow(out var errRead, out var errWrite, &sa);
        // Parent ends must not be inheritable.
        foreach (var h in new[] { inWrite, outRead, errRead })
            PInvoke.SetHandleInformation(h, (uint)HANDLE_FLAGS.HANDLE_FLAG_INHERIT, 0);

        var job = new JobObject();
        var inheritList = stackalloc HANDLE[3] { inRead, outWrite, errWrite };

        nuint attrSize = 0;
        PInvoke.InitializeProcThreadAttributeList(default, 1, 0, &attrSize);
        var attrBuf = (void*)Marshal.AllocHGlobal((nint)attrSize);
        var attrList = new LPPROC_THREAD_ATTRIBUTE_LIST(attrBuf);
        PROCESS_INFORMATION pi = default;
        try
        {
            if (!PInvoke.InitializeProcThreadAttributeList(attrList, 1, 0, &attrSize))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList");
            if (!PInvoke.UpdateProcThreadAttribute(attrList, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, inheritList, (nuint)(sizeof(HANDLE) * 3), null, null))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute");

            var si = new STARTUPINFOEXW();
            si.StartupInfo.cb = (uint)sizeof(STARTUPINFOEXW);
            si.StartupInfo.dwFlags = STARTUPINFOW_FLAGS.STARTF_USESTDHANDLES;
            si.StartupInfo.hStdInput = inRead;
            si.StartupInfo.hStdOutput = outWrite;
            si.StartupInfo.hStdError = errWrite;
            si.lpAttributeList = attrList;

            var envBlock = BuildEnvironmentBlock(envOverrides);
            var cmdChars = (cmdLine.ToString() + '\0').ToCharArray();
            var flags = PROCESS_CREATION_FLAGS.CREATE_SUSPENDED | PROCESS_CREATION_FLAGS.CREATE_UNICODE_ENVIRONMENT |
                        PROCESS_CREATION_FLAGS.CREATE_NO_WINDOW | PROCESS_CREATION_FLAGS.EXTENDED_STARTUPINFO_PRESENT;
            fixed (char* pExe = exe)
            fixed (char* pCmd = cmdChars)
            fixed (char* pEnv = envBlock)
            fixed (char* pCwd = cwd ?? Environment.CurrentDirectory)
            {
                if (!PInvoke.CreateProcess(pExe, pCmd, null, null, true, flags, pEnv, pCwd, (STARTUPINFOW*)&si, &pi))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessW");
            }
        }
        finally
        {
            PInvoke.DeleteProcThreadAttributeList(attrList);
            Marshal.FreeHGlobal((nint)attrBuf);
            // Child ends belong to the child now.
            PInvoke.CloseHandle(inRead); PInvoke.CloseHandle(outWrite); PInvoke.CloseHandle(errWrite);
        }

        try
        {
            job.Assign(pi.hProcess); // before the first instruction runs: no escape window
        }
        catch
        {
            PInvoke.TerminateProcess(pi.hProcess, 1);
            throw;
        }
        if (PInvoke.ResumeThread(pi.hThread) == unchecked((uint)-1))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "ResumeThread");
        PInvoke.CloseHandle(pi.hThread);

        var procWait = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(pi.hProcess, ownsHandle: true) };
        var hProcess = pi.hProcess;
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        ThreadPool.RegisterWaitForSingleObject(procWait, (_, _) =>
        {
            uint code = 0;
            PInvoke.GetExitCodeProcess(hProcess, &code);
            exited.TrySetResult((int)code);
        }, null, Timeout.Infinite, executeOnlyOnce: true);

        return new LaunchedProcess
        {
            Pid = (int)pi.dwProcessId,
            StdIn = new FileStream(new SafeFileHandle(inWrite, true), FileAccess.Write, 1),
            StdOut = new FileStream(new SafeFileHandle(outRead, true), FileAccess.Read, 1),
            StdErr = new FileStream(new SafeFileHandle(errRead, true), FileAccess.Read, 1),
            Exited = exited.Task,
            Job = job,
            Variant = "V2",
            Owner = procWait,
        };
    }

    static void CreatePipeOrThrow(out HANDLE read, out HANDLE write, SECURITY_ATTRIBUTES* sa)
    {
        HANDLE r, w;
        if (!PInvoke.CreatePipe(&r, &w, sa, 0)) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe");
        read = r; write = w;
    }

    /// <summary>Sorted, double-NUL-terminated UTF-16 block of the current environment plus overrides (null value removes).</summary>
    static char[] BuildEnvironmentBlock(IReadOnlyDictionary<string, string?>? overrides)
    {
        var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            env[(string)e.Key] = (string?)e.Value ?? "";
        if (overrides is not null)
            foreach (var (k, v) in overrides) { if (v is null) env.Remove(k); else env[k] = v; }
        var sb = new StringBuilder();
        foreach (var (k, v) in env) sb.Append(k).Append('=').Append(v).Append('\0');
        sb.Append('\0');
        return sb.ToString().ToCharArray();
    }
}

/// <summary>MSVCRT / CommandLineToArgvW-compatible quoting (same rules as .NET's PasteArguments). Empty -> "".</summary>
public static class CommandLine
{
    public static void Append(StringBuilder sb, string arg)
    {
        if (sb.Length != 0) sb.Append(' ');
        if (arg.Length != 0 && !arg.Any(c => char.IsWhiteSpace(c) || c == '"')) { sb.Append(arg); return; }
        sb.Append('"');
        int i = 0;
        while (i < arg.Length)
        {
            char c = arg[i++];
            if (c == '\\')
            {
                int n = 1;
                while (i < arg.Length && arg[i] == '\\') { i++; n++; }
                if (i == arg.Length) sb.Append('\\', n * 2);
                else if (arg[i] == '"') { sb.Append('\\', n * 2 + 1).Append('"'); i++; }
                else sb.Append('\\', n);
                continue;
            }
            if (c == '"') { sb.Append("\\\""); continue; }
            sb.Append(c);
        }
        sb.Append('"');
    }
}

public static class Utf8
{
    public static readonly UTF8Encoding NoBom = new(encoderShouldEmitUTF8Identifier: false);
}
