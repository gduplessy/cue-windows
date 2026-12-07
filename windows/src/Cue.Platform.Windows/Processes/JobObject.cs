// Windows-only (ported from windows/spikes/CliSpike/ProcessHost.cs, plan 004).

using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.JobObjects;

namespace Cue.Platform.Windows.Processes;

/// <summary>
/// A job with kill-on-close: closing the only handle (here, or by Cue crashing) kills every process in it.
/// One job per launched CLI; the Cue process itself is never put in one.
/// </summary>
internal sealed unsafe class JobObject : IDisposable
{
    private readonly SafeFileHandle _handle;

    public JobObject()
    {
        _handle = PInvoke.CreateJobObject((global::Windows.Win32.Security.SECURITY_ATTRIBUTES?)null, (string?)null);
        if (_handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateJobObject");
        }

        var info = default(JOBOBJECT_EXTENDED_LIMIT_INFORMATION);
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!PInvoke.SetInformationJobObject(
            (HANDLE)_handle.DangerousGetHandle(),
            JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
            &info,
            (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)))
        {
            var error = Marshal.GetLastPInvokeError();
            _handle.Dispose();
            throw new Win32Exception(error, "SetInformationJobObject");
        }
    }

    internal void Assign(HANDLE process)
    {
        if (!PInvoke.AssignProcessToJobObject((HANDLE)_handle.DangerousGetHandle(), process))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "assigning the process to its job");
        }
    }

    public void Dispose() => _handle.Dispose();
}
