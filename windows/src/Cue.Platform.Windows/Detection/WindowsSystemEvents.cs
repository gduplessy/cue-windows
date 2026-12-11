// Windows: replaces the NSWorkspace willSleep / didWake / didTerminateApplication notifications used by
// macos/Sources/CueCore/Audio/CallDetector.swift.

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Cue.Core.Audio;
using Cue.Core.Logging;
using Microsoft.Win32.SafeHandles;

namespace Cue.Platform.Windows.Detection;

/// <summary>
/// Suspend/resume notifications plus exit watching of application root processes. Events are raised on system or
/// thread-pool threads and never while an internal lock is held.
/// </summary>
public sealed class WindowsSystemEvents : ISystemEvents, IDisposable
{
    // The unmanaged callback context is a key into this map, so a late callback can never touch a freed handle.
    private static readonly ConcurrentDictionary<nint, WindowsSystemEvents> Instances = new();
    private static int s_nextId;

    private readonly CueLogger? _log;
    private readonly Lock _gate = new();
    private readonly Dictionary<int, Watch> _watches = []; // keyed by root pid
    private readonly Channel<Action> _powerEvents = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly nint _id;
    private unsafe DetectionNative.DeviceNotifySubscribeParameters* _parameters;
    private nint _registration;
    private DateTimeOffset? _suspendedAt;
    private bool _disposed;

    public WindowsSystemEvents(CueLogger? log = null)
    {
        _log = log;
        _id = Interlocked.Increment(ref s_nextId);
        Instances[_id] = this;
        _ = Task.Run(DispatchPowerEventsAsync);
        unsafe
        {
            _parameters = (DetectionNative.DeviceNotifySubscribeParameters*)NativeMemory.Alloc(
                (nuint)sizeof(DetectionNative.DeviceNotifySubscribeParameters));
            _parameters->Callback = &OnPowerNotification;
            _parameters->Context = _id;
            _registration = DetectionNative.RegisterSuspendResumeNotification(_parameters, DetectionNative.DeviceNotifyCallback);
        }

        if (_registration == 0)
        {
            _log?.Warn("call-detector", $"suspend/resume registration failed: win32={Marshal.GetLastPInvokeError()}");
        }
    }

    public event Action<DateTimeOffset>? WillSleep;

    public event Action<DateTimeOffset, double>? DidWake;

    public event Action<int>? ProcessExited;

    internal bool IsPowerRegistered => _registration != 0;

    public void WatchProcess(int pid)
    {
        if (pid <= 0)
        {
            return;
        }

        // Watch the application root: e.g. the browser's audio-service child can restart while the browser stays open.
        var root = ProcessAncestry.FindRoot(pid, ProcessTree.CreateLookup());
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_watches.TryGetValue(root, out var existing))
            {
                existing.RequestedPids.Add(pid);
                return;
            }

            var process = DetectionNative.OpenProcess(
                DetectionNative.Synchronize | DetectionNative.ProcessQueryLimitedInformation,
                false,
                root);
            if (process.IsInvalid)
            {
                // Already gone or not accessible; the audio-session drop still ends the call.
                _log?.Info("call-detector", $"cannot watch pid={root}: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");
                process.Dispose();
                return;
            }

            var watch = new Watch(process);
            watch.RequestedPids.Add(pid);
            _watches[root] = watch;
            watch.Registration = ThreadPool.RegisterWaitForSingleObject(
                watch.Handle,
                (_, _) => OnExited(root, watch),
                null,
                Timeout.Infinite,
                executeOnlyOnce: true);
        }
    }

    public void Dispose()
    {
        List<Watch> watches;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            Volatile.Write(ref _disposed, true);
            watches = [.. _watches.Values];
            _watches.Clear();
            _powerEvents.Writer.TryComplete();
        }

        Instances.TryRemove(_id, out _);
        if (_registration != 0)
        {
            DetectionNative.UnregisterSuspendResumeNotification(_registration);
            _registration = 0;
        }

        unsafe
        {
            NativeMemory.Free(_parameters);
            _parameters = null;
        }

        foreach (var watch in watches)
        {
            watch.Release(fromCallback: false);
        }
    }

    internal void HandlePowerBroadcast(uint type)
    {
        var now = DateTimeOffset.UtcNow;
        switch (type)
        {
            case DetectionNative.PbtApmSuspend:
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _suspendedAt = now;
                    _powerEvents.Writer.TryWrite(() =>
                    {
                        if (!Volatile.Read(ref _disposed))
                        {
                            WillSleep?.Invoke(now);
                        }
                    });
                }

                break;

            // Resume sends "automatic" and may also send "suspend"; report only the first.
            case DetectionNative.PbtApmResumeAutomatic:
            case DetectionNative.PbtApmResumeSuspend:
                lock (_gate)
                {
                    if (_disposed || _suspendedAt is not { } started)
                    {
                        return;
                    }

                    _suspendedAt = null;
                    var elapsed = Math.Max(0, (now - started).TotalSeconds);
                    _powerEvents.Writer.TryWrite(() =>
                    {
                        if (!Volatile.Read(ref _disposed))
                        {
                            DidWake?.Invoke(now, elapsed);
                        }
                    });
                }

                break;
        }
    }

    internal Task FlushPowerEventsForTestingAsync(CancellationToken ct = default)
    {
        var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_powerEvents.Writer.TryWrite(() => flushed.TrySetResult()))
        {
            flushed.TrySetResult();
        }

        return flushed.Task.WaitAsync(ct);
    }

    private async Task DispatchPowerEventsAsync()
    {
        await foreach (var action in _powerEvents.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                action();
            }
#pragma warning disable CA1031 // A faulty subscriber must not stop power event dispatch.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _log?.Error("call-detector", $"power notification subscriber failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint OnPowerNotification(nint context, uint type, nint setting)
    {
        if (Instances.TryGetValue(context, out var events))
        {
            try
            {
                events.HandlePowerBroadcast(type);
            }
            catch (Exception ex)
            {
                // Nothing may escape into the OS caller.
                events._log?.Error("call-detector", $"power notification handler failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return 0;
    }

    private void OnExited(int root, Watch watch)
    {
        lock (_gate)
        {
            if (_disposed || !_watches.TryGetValue(root, out var current) || current != watch)
            {
                return;
            }

            _watches.Remove(root);
        }

        // The watch is out of the map, so RequestedPids can no longer change.
        try
        {
            foreach (var pid in watch.RequestedPids)
            {
                ProcessExited?.Invoke(pid);
            }
        }
        catch (Exception ex)
        {
            _log?.Error("call-detector", $"process exit handler failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            watch.Release(fromCallback: true);
        }
    }

    private sealed class Watch(SafeProcessHandle process)
    {
        private int _released;

        public WaitHandle Handle { get; } = new ProcessWaitHandle(process);

        public HashSet<int> RequestedPids { get; } = [];

        public RegisteredWaitHandle? Registration { get; set; }

        public void Release(bool fromCallback)
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            var registration = Registration;
            if (registration is not null)
            {
                if (fromCallback)
                {
                    // Waiting for callback completion from inside the callback itself deadlocks; with
                    // executeOnlyOnce: true the wait thread has already stopped watching Handle.
                    registration.Unregister(null);
                }
                else
                {
                    using var done = new ManualResetEvent(false);
                    if (registration.Unregister(done))
                    {
                        done.WaitOne(TimeSpan.FromSeconds(2));
                    }
                }
            }

            Handle.Dispose();
        }
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeProcessHandle process)
        {
            // Ownership of the OS handle moves to this wait handle.
            SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: true);
            process.SetHandleAsInvalid();
        }
    }
}
