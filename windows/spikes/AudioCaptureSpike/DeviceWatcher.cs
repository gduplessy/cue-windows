using NAudio.CoreAudioApi;

namespace AudioCaptureSpike;

/// <summary>
/// IMMNotificationClient (via NAudio 3's event wrapper, which owns the COM callback): logs every endpoint
/// event and triggers a mic re-open on default-capture change.
/// </summary>
internal sealed class DeviceWatcher : IDisposable
{
    private readonly EventLog _log;
    private readonly Action<string> _onDefaultCaptureChanged;
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly MMDeviceNotificationClient _client;
    private string? _lastCaptureDefault;

    public DeviceWatcher(EventLog log, Action<string> onDefaultCaptureChanged)
    {
        _log = log;
        _onDefaultCaptureChanged = onDefaultCaptureChanged;
        _client = _enumerator.CreateNotificationClient(false);
        _client.DeviceStateChanged += (_, e) => OnDeviceStateChanged(e.DeviceId, e.NewState);
        _client.DeviceAdded += (_, e) => OnDeviceAdded(e.DeviceId);
        _client.DeviceRemoved += (_, e) => OnDeviceRemoved(e.DeviceId);
        _client.DefaultDeviceChanged += (_, e) => OnDefaultDeviceChanged(e.Flow, e.Role, e.DeviceId);
        LogDefaults();
    }

    private void LogDefaults()
    {
        foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
        {
            if (_enumerator.TryGetDefaultAudioEndpoint(flow, Role.Console, out var d) && d is not null)
            {
                var mix = d.AudioClient.MixFormat;
                _log.Write("device", $"default {flow}: \"{d.FriendlyName}\" mix={MicRecorder.Describe(mix)}");
                if (flow == DataFlow.Capture) _lastCaptureDefault = d.ID;
                if (flow == DataFlow.Render) LogSessions(d);
            }
            else
            {
                _log.Write("device", $"default {flow}: none");
            }
        }
    }

    /// <summary>Which processes have audio sessions on the default render device (what "remote" should contain).</summary>
    private void LogSessions(MMDevice device)
    {
        try
        {
            var sessions = device.AudioSessionManager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                if (s.State != NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive) continue;
                var pid = (int)s.GetProcessID;
                string name;
                try { name = pid == 0 ? "System Sounds" : System.Diagnostics.Process.GetProcessById(pid).ProcessName; }
                catch { name = "?"; }
                _log.Write("device", $"active render session pid={pid} process={name} peak={s.AudioMeterInformation.MasterPeakValue:F3}");
            }
        }
        catch (Exception ex)
        {
            _log.Write("device", $"session enumeration failed: {ex.Message}");
        }
    }

    private void OnDeviceStateChanged(string deviceId, DeviceState newState) =>
        _log.Write("device", $"OnDeviceStateChanged id={deviceId} state={newState}");

    private void OnDeviceAdded(string pwstrDeviceId) =>
        _log.Write("device", $"OnDeviceAdded id={pwstrDeviceId}");

    private void OnDeviceRemoved(string deviceId) =>
        _log.Write("device", $"OnDeviceRemoved id={deviceId}");

    private void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        _log.Write("device", $"OnDefaultDeviceChanged flow={flow} role={role} id={defaultDeviceId ?? "(none)"}");
        if (flow == DataFlow.Capture && role == Role.Console && defaultDeviceId != _lastCaptureDefault)
        {
            _lastCaptureDefault = defaultDeviceId;
            // Never do audio work on the notification thread.
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(300); _onDefaultCaptureChanged("default capture changed"); });
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _enumerator.Dispose();
    }
}
