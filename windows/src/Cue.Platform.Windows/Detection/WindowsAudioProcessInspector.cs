// Windows: replaces the Core Audio process-object inspector (macos/Sources/CueCore/Audio/AudioProcessInspector.swift)
// with WASAPI audio sessions on every active render and capture endpoint (spike 006, hardened SessionMonitor).
// Poll-only: no session callbacks are registered by Cue, so nothing can block inside a WASAPI callback.

using System.Collections.Concurrent;
using System.Diagnostics;
using Cue.Core.Audio;
using Cue.Core.Logging;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Cue.Platform.Windows.Detection;

/// <summary>
/// Poll-based <see cref="IAudioProcessInspecting"/>. All COM work runs on one dedicated MTA thread.
/// </summary>
public sealed class WindowsAudioProcessInspector : IAudioProcessInspecting, IDisposable
{
    private static readonly TimeSpan RescanInterval = TimeSpan.FromSeconds(5);

    private readonly int? _excludedPid;
    private readonly CueLogger? _log;
    private readonly BlockingCollection<TaskCompletionSource<AudioInspectionSnapshot>> _requests = [];
    private readonly Thread _worker;

    // Worker-thread state.
    private readonly Dictionary<string, Endpoint> _endpoints = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (string ExeName, string? HostExeName)> _processes = [];
    private MMDeviceEnumerator? _enumerator;
    private MMDeviceNotificationClient? _notifications;
    private long _lastScan;
    private bool _failing;

    // Set by device callbacks (any thread): flag only, no locks, no COM calls.
    private volatile bool _endpointsDirty = true;
    private int _disposed;

    /// <summary>Drops this process's own sessions.</summary>
    public WindowsAudioProcessInspector(CueLogger? log = null)
        : this(Environment.ProcessId, log)
    {
    }

    /// <param name="excludedPid">Pid whose sessions are dropped; <c>null</c> keeps all (device tests).</param>
    public WindowsAudioProcessInspector(int? excludedPid, CueLogger? log = null)
    {
        _excludedPid = excludedPid;
        _log = log;
        _worker = new Thread(Run) { IsBackground = true, Name = "cue-audio-inspector" };
        _worker.SetApartmentState(ApartmentState.MTA);
        _worker.Start();
    }

    public Task<AudioInspectionSnapshot> CaptureSnapshotAsync()
    {
        var request = new TaskCompletionSource<AudioInspectionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _requests.Add(request);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            request.SetResult(new AudioInspectionSnapshot(Processes: null, CameraHot: null));
        }

        return request.Task;
    }

    /// <summary>Blocking variant, for the synchronous wake-presence check.</summary>
    public AudioInspectionSnapshot CaptureSnapshot() => CaptureSnapshotAsync().GetAwaiter().GetResult();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _requests.CompleteAdding();
        _worker.Join();
        _requests.Dispose();
    }

    private void Run()
    {
        try
        {
            foreach (var request in _requests.GetConsumingEnumerable())
            {
                request.SetResult(AudioSessionSnapshotMapper.Capture(Enumerate, _excludedPid, OnError));
            }
        }
        finally
        {
            ReleaseEndpoints();
            _notifications?.Dispose();
            _enumerator?.Dispose();
        }
    }

    private void OnError(Exception ex)
    {
        // Rebuild every endpoint before the next poll: the failing one may have been invalidated.
        _endpointsDirty = true;
        ReleaseEndpoints();
        if (!_failing)
        {
            _failing = true;
            _log?.Warn("call-detector", $"audio session enumeration failed: {ex.GetType().Name} 0x{ex.HResult:X8}");
        }
    }

    private IReadOnlyList<AudioSessionRow> Enumerate()
    {
        EnsureEnumerator();
        if (_endpointsDirty || Stopwatch.GetElapsedTime(_lastScan) >= RescanInterval)
        {
            ScanEndpoints();
        }

        var rows = new List<AudioSessionRow>();
        var seen = new HashSet<int>();
        Func<int, ProcessNode?>? lookup = null;
        foreach (var endpoint in _endpoints.Values)
        {
            endpoint.Manager.RefreshSessions();
            var sessions = endpoint.Manager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                using var session = sessions[i];
                var pid = (int)session.GetProcessID;
                var state = session.State;
                if (pid <= 0 || session.IsSystemSoundsSession || state == AudioSessionState.AudioSessionStateExpired)
                {
                    continue;
                }

                seen.Add(pid);
                if (!_processes.TryGetValue(pid, out var process))
                {
                    var exe = ProcessTree.ImageName(pid);
                    if (exe is null)
                    {
                        continue; // exited or protected process
                    }

                    var host = exe == ProcessAncestry.WebViewExe
                        ? ProcessAncestry.FindWebViewHost(pid, lookup ??= ProcessTree.CreateLookup())?.ExeName
                        : null;
                    process = _processes[pid] = (exe, host);
                }

                rows.Add(new AudioSessionRow(
                    pid,
                    process.ExeName,
                    process.HostExeName,
                    endpoint.IsCapture,
                    state == AudioSessionState.AudioSessionStateActive,
                    IsSystemSounds: false));
            }
        }

        // Evict pids that no longer own a live session, so a reused pid is resolved again.
        foreach (var gone in _processes.Keys.Where(pid => !seen.Contains(pid)).ToList())
        {
            _processes.Remove(gone);
        }

        _failing = false;
        return rows;
    }

    private void EnsureEnumerator()
    {
        if (_enumerator is not null)
        {
            return;
        }

        _enumerator = new MMDeviceEnumerator();
        _notifications = _enumerator.CreateNotificationClient(false);
        _notifications.DeviceAdded += (_, _) => _endpointsDirty = true;
        _notifications.DeviceRemoved += (_, _) => _endpointsDirty = true;
        _notifications.DeviceStateChanged += (_, _) => _endpointsDirty = true;
    }

    private void ScanEndpoints()
    {
        _endpointsDirty = false;
        var current = new HashSet<string>(StringComparer.Ordinal);
        foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
        {
            using var devices = _enumerator!.EnumerateAudioEndPoints(flow, DeviceState.Active);
            foreach (var device in devices)
            {
                var id = device.ID;
                current.Add(id);
                if (_endpoints.ContainsKey(id))
                {
                    device.Dispose();
                    continue;
                }

                _endpoints[id] = new Endpoint(device, device.AudioSessionManager, flow == DataFlow.Capture);
            }
        }

        foreach (var gone in _endpoints.Keys.Where(id => !current.Contains(id)).ToList())
        {
            _endpoints[gone].Release();
            _endpoints.Remove(gone);
        }

        _lastScan = Stopwatch.GetTimestamp();
    }

    private void ReleaseEndpoints()
    {
        foreach (var endpoint in _endpoints.Values)
        {
            endpoint.Release();
        }

        _endpoints.Clear();
    }

    private sealed record Endpoint(MMDevice Device, AudioSessionManager Manager, bool IsCapture)
    {
        public void Release()
        {
            try
            {
                Manager.Dispose();
                Device.Dispose();
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                // The endpoint is already gone; nothing left to release.
            }
        }
    }
}
