# Plan 029 diagnostic: count a process's open handles by object type (File, Event, Thread, Key, ...).
# Reads the system handle table with NtQuerySystemInformation, so it needs no extra tool. Dot-source it, then call
# [CueHandleTypes]::Count($pid), which returns a dictionary of type name to count.
if (-not ('CueHandleTypes' -as [type])) {
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

public static class CueHandleTypes
{
    [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int cls, IntPtr buffer, int length, out int returned);
    [DllImport("ntdll.dll")] static extern int NtQueryObject(IntPtr handle, int cls, IntPtr buffer, int length, out int returned);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool DuplicateHandle(IntPtr source, IntPtr handle, IntPtr target, out IntPtr result, uint access, bool inherit, uint options);

    const int SystemExtendedHandleInformation = 64;
    const int ObjectTypeInformation = 2;
    const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    const uint ProcessDupHandle = 0x0040;
    const uint DuplicateSameAccess = 2;
    const int EntrySize = 40; // SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX on 64-bit
    static readonly Dictionary<ushort, string> Names = new Dictionary<ushort, string>();

    public static Dictionary<string, int> Count(int pid)
    {
        var length = 32 << 20;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            while (true)
            {
                buffer = Marshal.AllocHGlobal(length);
                int status = NtQuerySystemInformation(SystemExtendedHandleInformation, buffer, length, out int needed);
                if (status == 0) break;
                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;
                if (status != StatusInfoLengthMismatch) throw new InvalidOperationException("NtQuerySystemInformation 0x" + status.ToString("X"));
                length = Math.Max(length * 2, needed + (4 << 20));
            }

            var entries = (long)Marshal.ReadIntPtr(buffer);
            var perType = new Dictionary<ushort, int>();
            var sample = new Dictionary<ushort, IntPtr>();
            for (long i = 0; i < entries; i++)
            {
                var entry = buffer + 16 + (int)(i * EntrySize);
                if ((long)Marshal.ReadIntPtr(entry, 8) != pid) continue;
                var type = (ushort)Marshal.ReadInt16(entry, 30);
                perType.TryGetValue(type, out int count);
                perType[type] = count + 1;
                if (!Names.ContainsKey(type) && !sample.ContainsKey(type)) sample[type] = Marshal.ReadIntPtr(entry, 16);
            }

            if (sample.Count > 0) ResolveNames(pid, sample);
            if (perType.Keys.Any(k => !Names.ContainsKey(k))) FillFromTypeTable();
            var result = new Dictionary<string, int>();
            foreach (var pair in perType)
            {
                result[Names.TryGetValue(pair.Key, out var name) ? name : "Type" + pair.Key] = pair.Value;
            }
            return result;
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }
    }

    // Types that cannot be duplicated (for example ETW registrations): the type table lists names in index order from 2.
    static void FillFromTypeTable()
    {
        var length = 1 << 20;
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (NtQueryObject(IntPtr.Zero, 3, buffer, length, out _) != 0) return;
            var count = Marshal.ReadInt32(buffer);
            var at = buffer + 8;
            for (var i = 0; i < count; i++)
            {
                var chars = Marshal.ReadInt16(at) / 2;
                var text = Marshal.ReadIntPtr(at, 8);
                var index = (ushort)(Marshal.ReadByte(at, 90));
                if (index != 0 && !Names.ContainsKey(index)) Names[index] = Marshal.PtrToStringUni(text, chars);
                var end = (long)text + Marshal.ReadInt16(at, 2);
                at = new IntPtr((end + 7) & ~7L);
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    // A type index maps to one name for the whole boot: duplicate one handle of each new type and ask its name.
    static void ResolveNames(int pid, Dictionary<ushort, IntPtr> sample)
    {
        var process = OpenProcess(ProcessDupHandle, false, pid);
        if (process == IntPtr.Zero) return;
        var info = Marshal.AllocHGlobal(1024);
        try
        {
            foreach (var pair in sample)
            {
                if (!DuplicateHandle(process, pair.Value, GetCurrentProcess(), out var copy, 0, false, DuplicateSameAccess)) continue;
                try
                {
                    if (NtQueryObject(copy, ObjectTypeInformation, info, 1024, out _) != 0) continue;
                    var chars = Marshal.ReadInt16(info) / 2;
                    Names[pair.Key] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(info, 8), chars);
                }
                finally { CloseHandle(copy); }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(info);
            CloseHandle(process);
        }
    }
}
'@
}
