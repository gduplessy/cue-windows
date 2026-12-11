// Windows: window titles of a detected call's application, for the meeting name (spike 006 WindowMonitor).
// Titles are user data: this class never logs them, and callers must not log them unredacted.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Cue.Platform.Windows.Detection;

public static unsafe class WindowTitleReader
{
    /// <summary>
    /// Titles of the visible top-level windows of the application that owns <paramref name="pid"/> (its root
    /// process: a browser's audio process has no windows). Call only after a call is detected.
    /// </summary>
    public static IReadOnlyList<string> ReadTitles(int pid)
    {
        if (pid <= 0)
        {
            return [];
        }

        var query = new Query((uint)ProcessAncestry.FindRoot(pid, ProcessTree.CreateLookup()));
        var handle = GCHandle.Alloc(query);
        try
        {
            DetectionNative.EnumWindows(&OnWindow, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        return query.Titles;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OnWindow(nint window, nint parameter)
    {
        try
        {
            if (GCHandle.FromIntPtr(parameter).Target is not Query query)
            {
                return 0;
            }

            DetectionNative.GetWindowThreadProcessId(window, out var owner);
            if (owner != query.Pid || !DetectionNative.IsWindowVisible(window))
            {
                return 1;
            }

            var length = DetectionNative.GetWindowTextLength(window);
            if (length <= 0 || length > 32_768)
            {
                return 1;
            }

            var buffer = new char[length + 1];
            fixed (char* text = buffer)
            {
                var copied = DetectionNative.GetWindowText(window, text, buffer.Length);
                if (copied > 0)
                {
                    query.Titles.Add(new string(text, 0, copied));
                }
            }

            return 1;
        }
#pragma warning disable CA1031 // Managed exceptions must never cross an [UnmanagedCallersOnly] boundary (CLR FailFast).
        catch
#pragma warning restore CA1031
        {
            return 0;
        }
    }

    private sealed class Query(uint pid)
    {
        public uint Pid { get; } = pid;

        public List<string> Titles { get; } = [];
    }
}
