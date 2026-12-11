// Windows-only (ported from `StartV2` in windows/spikes/CliSpike/ProcessHost.cs, plan 004). Upstream uses
// Foundation `Process`; here the child is created suspended, put in its own kill-on-close job, then resumed,
// so no grandchild can escape the job.

using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Cue.Core.Agents;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Threading;

namespace Cue.Platform.Windows.Processes;

public sealed class JobObjectProcessLauncher : IProcessLauncher
{
    private const uint ProcThreadAttributeHandleList = 0x00020002;
    private const int ErrorFilenameExcedRange = 206;

    public unsafe IManagedProcess Start(ProcessLaunchSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var commandLine = BuildCommandLine(spec);
        var environment = BuildEnvironmentBlock(spec.EnvironmentOverrides);

        // Parent ends are closed on failure; child ends are always closed once the child holds them.
        SafeFileHandle? inRead = null, inWrite = null, outRead = null, outWrite = null, errRead = null, errWrite = null;
        JobObject? job = null;
        var launched = false;
        try
        {
            (inRead, inWrite) = CreatePipe(parentWrites: true);
            (outRead, outWrite) = CreatePipe(parentWrites: false);
            (errRead, errWrite) = CreatePipe(parentWrites: false);
            job = new JobObject();

            var information = CreateSuspended(spec, commandLine, environment, inRead, outWrite, errWrite);
            try
            {
                job.Assign(information.hProcess); // before the first instruction runs: no escape window
                if (PInvoke.ResumeThread(information.hThread) == uint.MaxValue)
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "ResumeThread");
                }
            }
            catch
            {
                // Never resume or leave behind a child that is not in a job.
                PInvoke.TerminateProcess(information.hProcess, 1);
                PInvoke.CloseHandle(information.hProcess);
                throw;
            }
            finally
            {
                PInvoke.CloseHandle(information.hThread);
            }

            var process = new JobProcess(
                (int)information.dwProcessId,
                new SafeWaitHandle(information.hProcess, ownsHandle: true),
                job,
                new FileStream(inWrite, FileAccess.Write, 1),
                new FileStream(outRead, FileAccess.Read, 1),
                new FileStream(errRead, FileAccess.Read, 1));
            launched = true;
            return process;
        }
        finally
        {
            inRead?.Dispose();
            outWrite?.Dispose();
            errWrite?.Dispose();
            if (!launched)
            {
                inWrite?.Dispose();
                outRead?.Dispose();
                errRead?.Dispose();
                job?.Dispose();
            }
        }
    }

    private static string BuildCommandLine(ProcessLaunchSpec spec)
    {
        var builder = new StringBuilder();
        CommandLine.Append(builder, spec.Executable);
        foreach (var argument in spec.PrefixArgs)
        {
            CommandLine.Append(builder, argument);
        }
        foreach (var argument in spec.Arguments)
        {
            CommandLine.Append(builder, argument);
        }
        if (builder.Length >= CommandLine.MaxLength)
        {
            throw new Win32Exception(
                ErrorFilenameExcedRange,
                $"Command line is {builder.Length} chars; the CreateProcessW limit is {CommandLine.MaxLength}");
        }
        return builder.ToString();
    }

    /// <summary>Sorted, double-NUL-terminated UTF-16 block of the current environment plus overrides (null removes).</summary>
    private static string BuildEnvironmentBlock(IReadOnlyDictionary<string, string?> overrides)
    {
        var environment = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            environment[(string)entry.Key] = (string?)entry.Value ?? "";
        }
        foreach (var (name, value) in overrides)
        {
            if (value is null)
            {
                environment.Remove(name);
            }
            else
            {
                environment[name] = value;
            }
        }
        var block = new StringBuilder();
        foreach (var (name, value) in environment)
        {
            block.Append(name).Append('=').Append(value).Append('\0');
        }
        block.Append('\0');
        return block.ToString();
    }

    private static unsafe (SafeFileHandle Read, SafeFileHandle Write) CreatePipe(bool parentWrites)
    {
        var attributes = new SECURITY_ATTRIBUTES { nLength = (uint)sizeof(SECURITY_ATTRIBUTES), bInheritHandle = true };
        HANDLE read, write;
        if (!PInvoke.CreatePipe(&read, &write, &attributes, 0))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreatePipe");
        }
        var pipe = (Read: new SafeFileHandle(read, ownsHandle: true), Write: new SafeFileHandle(write, ownsHandle: true));
        // The parent's end must not be inheritable.
        if (!PInvoke.SetHandleInformation(parentWrites ? write : read, (uint)HANDLE_FLAGS.HANDLE_FLAG_INHERIT, 0))
        {
            var error = Marshal.GetLastPInvokeError();
            pipe.Read.Dispose();
            pipe.Write.Dispose();
            throw new Win32Exception(error, "SetHandleInformation");
        }
        return pipe;
    }

    /// <summary>
    /// The handle list limits inheritance to exactly the three child pipe ends, so concurrent launches never
    /// inherit each other's pipes (which would keep stdout from reaching EOF).
    /// </summary>
    private static unsafe PROCESS_INFORMATION CreateSuspended(
        ProcessLaunchSpec spec,
        string commandLine,
        string environment,
        SafeFileHandle stdin,
        SafeFileHandle stdout,
        SafeFileHandle stderr)
    {
        var inherited = stackalloc HANDLE[3]
        {
            (HANDLE)stdin.DangerousGetHandle(),
            (HANDLE)stdout.DangerousGetHandle(),
            (HANDLE)stderr.DangerousGetHandle(),
        };

        nuint size = 0;
        PInvoke.InitializeProcThreadAttributeList(default, 1, 0, &size);
        var buffer = NativeMemory.Alloc(size);
        var attributes = new LPPROC_THREAD_ATTRIBUTE_LIST(buffer);
        var initialized = false;
        try
        {
            if (!PInvoke.InitializeProcThreadAttributeList(attributes, 1, 0, &size))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "InitializeProcThreadAttributeList");
            }
            initialized = true;
            if (!PInvoke.UpdateProcThreadAttribute(
                attributes, 0, ProcThreadAttributeHandleList, inherited, (nuint)(sizeof(HANDLE) * 3), null, (nuint*)null))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "UpdateProcThreadAttribute");
            }

            var startup = default(STARTUPINFOEXW);
            startup.StartupInfo.cb = (uint)sizeof(STARTUPINFOEXW);
            startup.StartupInfo.dwFlags = STARTUPINFOW_FLAGS.STARTF_USESTDHANDLES;
            startup.StartupInfo.hStdInput = inherited[0];
            startup.StartupInfo.hStdOutput = inherited[1];
            startup.StartupInfo.hStdError = inherited[2];
            startup.lpAttributeList = attributes;

            var flags = PROCESS_CREATION_FLAGS.CREATE_SUSPENDED
                | PROCESS_CREATION_FLAGS.CREATE_UNICODE_ENVIRONMENT
                | PROCESS_CREATION_FLAGS.CREATE_NO_WINDOW
                | PROCESS_CREATION_FLAGS.EXTENDED_STARTUPINFO_PRESENT;
            var mutableCommandLine = (commandLine + '\0').ToCharArray();
            PROCESS_INFORMATION information = default;
            fixed (char* application = spec.Executable)
            fixed (char* command = mutableCommandLine)
            fixed (char* block = environment)
            fixed (char* directory = spec.WorkingDirectory ?? Environment.CurrentDirectory)
            {
                if (!PInvoke.CreateProcess(
                    application, command, null, null, true, flags, block, directory, (STARTUPINFOW*)&startup, &information))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateProcessW");
                }
            }
            return information;
        }
        finally
        {
            if (initialized)
            {
                PInvoke.DeleteProcThreadAttributeList(attributes);
            }
            NativeMemory.Free(buffer);
        }
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeWaitHandle process) => SafeWaitHandle = process;
    }

    private sealed class JobProcess : IManagedProcess
    {
        private readonly JobObject _job;
        private readonly ProcessWaitHandle _processSignal;
        private readonly RegisteredWaitHandle _registration;
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposed;

        public unsafe JobProcess(int id, SafeWaitHandle process, JobObject job, Stream stdin, Stream stdout, Stream stderr)
        {
            Id = id;
            _job = job;
            StandardInput = stdin;
            StandardOutput = stdout;
            StandardError = stderr;
            _processSignal = new ProcessWaitHandle(process);
            _registration = ThreadPool.RegisterWaitForSingleObject(
                _processSignal,
                (_, _) =>
                {
                    uint code = 0;
                    var added = false;
                    try
                    {
                        process.DangerousAddRef(ref added);
                        PInvoke.GetExitCodeProcess((HANDLE)process.DangerousGetHandle(), &code);
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                    finally
                    {
                        if (added)
                        {
                            process.DangerousRelease();
                        }
                    }

                    _exited.TrySetResult(unchecked((int)code));
                },
                null,
                Timeout.Infinite,
                executeOnlyOnce: true);
        }

        public int Id { get; }

        public Stream StandardInput { get; }

        public Stream StandardOutput { get; }

        public Stream StandardError { get; }

        public Task<int> WaitForExitAsync(CancellationToken cancellationToken = default) =>
            _exited.Task.WaitAsync(cancellationToken);

        public void Kill() => _job.Dispose();

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            Kill();
            using (var timeoutCts = new CancellationTokenSource())
            {
                await Task.WhenAny(_exited.Task, Task.Delay(TimeSpan.FromSeconds(5), timeoutCts.Token)).ConfigureAwait(false);
                timeoutCts.Cancel();
            }
            using (var unregistered = new ManualResetEvent(false))
            {
                if (_registration.Unregister(unregistered))
                {
                    unregistered.WaitOne(TimeSpan.FromSeconds(2));
                }
            }
            _processSignal.Dispose();
            try
            {
                StandardInput.Dispose();
            }
            catch (IOException)
            {
            }
            StandardOutput.Dispose();
            StandardError.Dispose();
        }
    }
}
