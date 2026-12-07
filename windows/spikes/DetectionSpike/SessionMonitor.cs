using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace DetectionSpike;

/// <summary>
/// WASAPI audio-session recorder over every active render and capture endpoint.
/// Push: IAudioSessionNotification (session created, registered by NAudio's AudioSessionManager
/// after the first GetSessionEnumerator) + per-session IAudioSessionEvents (OnStateChanged / disconnect).
/// Poll: re-enumerates every tick and logs anything the push path missed (detail "via=poll").
/// Also tracks a coarse audible/silent flag from IAudioMeterInformation (poll only).
/// </summary>
internal sealed class SessionMonitor : IDisposable
{
    private sealed class Tracked
    {
        public required string Key;
        public required string Endpoint;
        public required int Pid;
        public required AudioSessionControl Control;
        public string State = "";
        public bool Audible;
        public DateTime LastLoud = DateTime.MinValue;
        public Handler? Events;
    }

    private sealed class Handler(SessionMonitor owner, string key) : IAudioSessionEventsHandler
    {
        public void OnStateChanged(AudioSessionState state) => owner.OnPushState(key, Map(state));
        public void OnSessionDisconnected(AudioSessionDisconnectReason reason) => owner.OnPushState(key, "Disconnected:" + reason);
        public void OnVolumeChanged(float volume, bool isMuted) { }
        public void OnDisplayNameChanged(string displayName) { }
        public void OnIconPathChanged(string iconPath) { }
        public void OnChannelVolumeChanged(uint channelCount, IntPtr newVolumes, uint channelIndex) { }
        public void OnGroupingParamChanged(ref Guid groupingId) { }
    }

    private readonly Timeline _timeline;
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly Dictionary<string, (MMDevice device, AudioSessionManager manager, string label)> _endpoints = new();
    private readonly Dictionary<string, Tracked> _sessions = new();
    private readonly object _gate = new();
    // WASAPI callbacks must never block: the audio service holds an internal lock while it
    // dispatches them, and a callback waiting on _gate (held by Poll inside a COM call) deadlocks.
    // Callbacks only enqueue (with their own timestamp); Poll drains the queue.
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _pushQueue = new();
    private DateTime _lastEndpointScan = DateTime.MinValue;

    public SessionMonitor(Timeline timeline) => _timeline = timeline;

    public static string Map(AudioSessionState s) => s switch
    {
        AudioSessionState.AudioSessionStateActive => "Active",
        AudioSessionState.AudioSessionStateInactive => "Inactive",
        AudioSessionState.AudioSessionStateExpired => "Expired",
        _ => s.ToString(),
    };

    /// <summary>Snapshot used by the console summary and the analysis helpers.</summary>
    public (int renderActive, int captureActive, List<string> captureExes, List<string> renderExes) Summary()
    {
        lock (_gate)
        {
            var active = _sessions.Values.Where(t => t.State == "Active").ToList();
            var cap = active.Where(t => t.Endpoint.StartsWith("capture", StringComparison.Ordinal)).ToList();
            var ren = active.Where(t => t.Endpoint.StartsWith("render", StringComparison.Ordinal)).ToList();
            return (ren.Count, cap.Count,
                cap.Select(t => ProcInfo.Get(t.Pid).Exe).Distinct().ToList(),
                ren.Select(t => ProcInfo.Get(t.Pid).Exe).Distinct().ToList());
        }
    }

    public IReadOnlyCollection<int> ActivePids()
    {
        lock (_gate) return _sessions.Values.Where(t => t.State == "Active").Select(t => t.Pid).Distinct().ToList();
    }

    public void Poll(bool initial)
    {
        lock (_gate)
        {
            DrainPush();
            if (initial || DateTime.UtcNow - _lastEndpointScan > TimeSpan.FromSeconds(5))
            {
                ScanEndpoints();
                _lastEndpointScan = DateTime.UtcNow;
            }

            var seen = new HashSet<string>();
            foreach (var (id, ep) in _endpoints)
            {
                SessionCollection sessions;
                try
                {
                    ep.manager.RefreshSessions();
                    sessions = ep.manager.Sessions;
                }
                catch (Exception ex)
                {
                    _timeline.Write("session", ep.label, -1, "", "", "EnumError", ex.GetType().Name + ": " + ex.Message);
                    continue;
                }

                for (var i = 0; i < sessions.Count; i++)
                {
                    var ctl = sessions[i];
                    string key;
                    try { key = id + "|" + ctl.GetSessionInstanceIdentifier; }
                    catch { continue; }
                    seen.Add(key);
                    var state = Map(ctl.State);
                    if (!_sessions.TryGetValue(key, out var t))
                    {
                        t = new Tracked { Key = key, Endpoint = ep.label, Pid = (int)ctl.GetProcessID, Control = ctl };
                        _sessions[key] = t;
                        t.Events = new Handler(this, key);
                        try { ctl.RegisterEventClient(t.Events); } catch { t.Events = null; }
                        // New sessions: always log in the initial snapshot; afterwards only log if the
                        // push path (OnSessionCreated) did not already announce it.
                        Emit(t, state, initial ? "via=initial" : "via=poll new-session", describe: true);
                        continue;
                    }

                    if (t.State != state) Emit(t, state, "via=poll", describe: false);

                    // Coarse loudness: audible when peak > -66 dBFS; silent after 2 s below it.
                    if (state == "Active")
                    {
                        float peak = 0;
                        try { peak = ctl.AudioMeterInformation.MasterPeakValue; } catch { }
                        var now = DateTime.UtcNow;
                        if (peak > 0.0005f) t.LastLoud = now;
                        var audible = now - t.LastLoud < TimeSpan.FromSeconds(2);
                        if (audible != t.Audible)
                        {
                            t.Audible = audible;
                            var p = ProcInfo.Get(t.Pid);
                            _timeline.Write("session", t.Endpoint, t.Pid, p.Exe, p.ParentExe, audible ? "Audible" : "Silent",
                                $"via=poll peak={peak:0.0000}");
                        }
                    }
                }
            }

            foreach (var gone in _sessions.Keys.Where(k => !seen.Contains(k)).ToList())
            {
                var t = _sessions[gone];
                if (t.State != "Gone") Emit(t, "Gone", "via=poll removed-from-enumeration", describe: false);
                _sessions.Remove(gone);
            }
            DrainPush();
        }
    }

    private void DrainPush()
    {
        while (_pushQueue.TryDequeue(out var a)) a();
    }

    private void OnPushState(string key, string state)
    {
        var at = DateTime.UtcNow;
        _pushQueue.Enqueue(() =>
        {
            if (_sessions.TryGetValue(key, out var t) && t.State != state) Emit(t, state, "via=push OnStateChanged", describe: false, at);
        });
    }

    private void OnPushCreated(string endpointId, IAudioSessionControl raw)
    {
        var at = DateTime.UtcNow;
        _pushQueue.Enqueue(() =>
        {
            if (!_endpoints.TryGetValue(endpointId, out var ep)) return;
            var ctl = new AudioSessionControl(raw);
            string key;
            try { key = endpointId + "|" + ctl.GetSessionInstanceIdentifier; } catch { return; }
            if (_sessions.ContainsKey(key)) return;
            var t = new Tracked { Key = key, Endpoint = ep.label, Pid = (int)ctl.GetProcessID, Control = ctl };
            _sessions[key] = t;
            t.Events = new Handler(this, key);
            try { ctl.RegisterEventClient(t.Events); } catch { t.Events = null; }
            Emit(t, Map(ctl.State), "via=push OnSessionCreated", describe: true, at);
        });
    }

    private void Emit(Tracked t, string state, string via, bool describe, DateTime? at = null)
    {
        t.State = state;
        var p = ProcInfo.Get(t.Pid);
        var detail = via;
        if (describe)
        {
            if (p.Marker.Length > 0) detail += " marker=" + p.Marker;
            if (p.RootPid != t.Pid) detail += $" root={p.RootExe}#{p.RootPid}";
            try { if (t.Control.IsSystemSoundsSession) detail += " system-sounds"; } catch { }
            try
            {
                var sid = t.Control.GetSessionIdentifier;
                // Session identifiers embed the exe path ("...|\Device\HarddiskVolumeN\...\app.exe%b{GUID}");
                // keep only the tail so packaged-app identities stay visible without leaking user paths.
                var tail = sid.Split('|').LastOrDefault() ?? "";
                var slash = tail.LastIndexOf('\\');
                if (slash >= 0) tail = tail[(slash + 1)..];
                detail += " sid=" + tail;
            }
            catch { }
        }
        _timeline.Write("session", t.Endpoint, t.Pid, p.Exe, p.ParentExe, state, detail, at);
    }

    private void ScanEndpoints()
    {
        var current = new HashSet<string>();
        foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
        {
            foreach (var dev in _enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                current.Add(dev.ID);
                if (_endpoints.ContainsKey(dev.ID)) continue;
                var label = (flow == DataFlow.Render ? "render:" : "capture:") + dev.FriendlyName;
                var mgr = dev.AudioSessionManager; // constructor calls GetSessionEnumerator, then RegisterSessionNotification
                var id = dev.ID;
                mgr.OnSessionCreated += (_, raw) => OnPushCreated(id, raw);
                _endpoints[dev.ID] = (dev, mgr, label);
                _timeline.Write("session", label, -1, "", "", "EndpointAdded", flow.ToString());
            }
        }
        foreach (var gone in _endpoints.Keys.Where(k => !current.Contains(k)).ToList())
        {
            _timeline.Write("session", _endpoints[gone].label, -1, "", "", "EndpointRemoved", "");
            _endpoints.Remove(gone);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var t in _sessions.Values)
            {
                if (t.Events is not null) try { t.Control.UnRegisterEventClient(t.Events); } catch { }
            }
            _sessions.Clear();
            foreach (var ep in _endpoints.Values) try { ep.manager.Dispose(); } catch { }
            _endpoints.Clear();
        }
        _enumerator.Dispose();
    }
}
