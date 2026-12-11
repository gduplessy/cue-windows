// Windows: replaces the Core Audio listener half of macos/Sources/CueCore/Audio/AudioOutputRouteMonitor.swift.
// The pure model and heuristic are in Cue.Core.Audio.AudioOutputRouteMonitor.

using System.Runtime.InteropServices;
using Cue.Core.Audio;
using Cue.Core.Logging;
using NAudio.CoreAudioApi;

namespace Cue.Platform.Windows.Audio;

/// <summary>
/// Tracks the default render endpoint (Console role). Headphones come from <c>PKEY_AudioEndpoint_FormFactor</c>
/// (Headphones/Headset -> headphones; Speakers/LineLevel/... -> loudspeakers); an unknown form factor falls back
/// to the ported name heuristic. Bluetooth Hands-Free (HFP) endpoints are flagged via BTHHFENUM in the device path.
/// </summary>
public sealed class WindowsAudioOutputRouteMonitor : IAudioOutputRouteMonitor, IDisposable
{
    // EndpointFormFactor values (mmdeviceapi.h).
    private const uint RemoteNetworkDevice = 0;
    private const uint Speakers = 1;
    private const uint LineLevel = 2;
    private const uint Headphones = 3;
    private const uint Microphone = 4;
    private const uint Headset = 5;
    private const uint Handset = 6;
    private const uint UnknownDigitalPassthrough = 7;
    private const uint Spdif = 8;
    private const uint DigitalAudioDisplayDevice = 9;

    private readonly Lock _lock = new();
    private readonly CueLogger? _log;
    private AudioOutputRouteInfo _current;
    private string? _currentDeviceId;
    private Action<AudioOutputRouteInfo>? _onChange;
    private MMDeviceEnumerator? _enumerator;
    private MMDeviceNotificationClient? _client;
    private int _refreshVersion;

    public WindowsAudioOutputRouteMonitor(CueLogger? log = null)
    {
        _log = log;
        _current = QueryCurrentDefaultOutputRoute();
        _currentDeviceId = NormalizeDeviceId(_current.DeviceId);
    }

    public AudioOutputRouteInfo Current
    {
        get
        {
            lock (_lock)
            {
                return _current;
            }
        }
    }

    public void Start(Action<AudioOutputRouteInfo>? onChange)
    {
        Stop();
        var initial = QueryCurrentDefaultOutputRoute();
        var enumerator = new MMDeviceEnumerator();
        var client = enumerator.CreateNotificationClient(false);
        client.DefaultDeviceChanged += (_, e) =>
        {
            if (e.Flow == DataFlow.Render && e.Role == Role.Console)
            {
                lock (_lock)
                {
                    _currentDeviceId = NormalizeDeviceId(e.DeviceId);
                }

                RequestRefresh();
            }
        };
        client.PropertyValueChanged += (_, e) =>
        {
            if (ShouldRefreshForPropertyChange(e.DeviceId, e.PropertyKey))
            {
                RequestRefresh();
            }
        };
        lock (_lock)
        {
            _current = initial;
            _currentDeviceId = NormalizeDeviceId(initial.DeviceId);
            _onChange = onChange;
            _enumerator = enumerator;
            _client = client;
        }
    }

    public void Stop()
    {
        MMDeviceNotificationClient? client;
        MMDeviceEnumerator? enumerator;
        lock (_lock)
        {
            client = _client;
            enumerator = _enumerator;
            _client = null;
            _enumerator = null;
            _onChange = null;
        }

        client?.Dispose();
        enumerator?.Dispose();
    }

    public void Dispose() => Stop();

    /// <summary>Re-queries the route off the notification thread (debounced) and fires onChange if it changed.</summary>
    internal void RequestRefresh()
    {
        var version = Interlocked.Increment(ref _refreshVersion);
        _ = Task.Run(async () =>
        {
            await Task.Delay(300).ConfigureAwait(false);
            if (Volatile.Read(ref _refreshVersion) != version)
            {
                return;
            }

            var updated = QueryCurrentDefaultOutputRoute();
            Action<AudioOutputRouteInfo>? callback;
            lock (_lock)
            {
                if (_client is null)
                {
                    return;
                }

                _currentDeviceId = NormalizeDeviceId(updated.DeviceId);
                if (updated == _current)
                {
                    return;
                }

                _current = updated;
                callback = _onChange;
            }

            _log?.Info("aec", $"Output route changed to {updated.Summary} (aec={(updated.ShouldEnableAEC ? "enabled" : "bypassed")}, hfp={updated.IsBluetoothHandsFree})");
            callback?.Invoke(updated);
        });
    }

    internal bool ShouldRefreshForPropertyChange(string? deviceId, PropertyKey key)
    {
        if (!IsRelevantProperty(key))
        {
            return false;
        }

        string? currentDeviceId;
        lock (_lock)
        {
            currentDeviceId = _currentDeviceId;
        }

        return currentDeviceId is null || string.Equals(deviceId, currentDeviceId, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRelevantProperty(PropertyKey key) =>
        SamePropertyKey(key, PropertyKeys.PKEY_AudioEndpoint_FormFactor)
        || SamePropertyKey(key, PropertyKeys.PKEY_Device_FriendlyName);

    private static bool SamePropertyKey(PropertyKey left, PropertyKey right) =>
        left.formatId == right.formatId && left.propertyId == right.propertyId;

    private static string? NormalizeDeviceId(string? deviceId) =>
        string.IsNullOrEmpty(deviceId) ? null : deviceId;

    public static AudioOutputRouteInfo QueryCurrentDefaultOutputRoute()
    {
        var unknown = new AudioOutputRouteInfo("", "Unknown Output", AudioDeviceTransportType.Unknown, null, IsHeadphones: false);
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Console))
            {
                return unknown;
            }

            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
            return Describe(device);
        }
        catch (COMException)
        {
            return unknown;
        }
    }

    internal static AudioOutputRouteInfo Describe(MMDevice device)
    {
        var name = SafeGet(() => device.FriendlyName) ?? "Unknown Output";
        var formFactor = ReadFormFactor(device);
        var paths = $"{SafeGet(() => device.InstanceId)}|{SafeGet(() => ConnectedDevicePath(device))}";
        var isHfp = paths.Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase);
        var isBluetooth = isHfp || paths.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase)
                          || paths.Contains("BTHLEDEVICE", StringComparison.OrdinalIgnoreCase);
        var transport = isBluetooth ? AudioDeviceTransportType.Bluetooth
            : paths.Contains("USB", StringComparison.OrdinalIgnoreCase) ? AudioDeviceTransportType.Usb
            : formFactor == DigitalAudioDisplayDevice ? AudioDeviceTransportType.Hdmi
            : paths.Contains("HDAUDIO", StringComparison.OrdinalIgnoreCase) ? AudioDeviceTransportType.BuiltIn
            : AudioDeviceTransportType.Unknown;

        var headphones = ClassifyFormFactor(formFactor) ?? AudioOutputRouteMonitor.IsLikelyHeadphones(transport, null, name);
        return new AudioOutputRouteInfo(device.ID, name, transport, null, headphones, isHfp && formFactor == Headset);
    }

    /// <summary>Form-factor decision; null when the form factor does not decide (fall back to the name heuristic).</summary>
    internal static bool? ClassifyFormFactor(uint? formFactor) => formFactor switch
    {
        Headphones or Headset or Handset => true,
        Speakers or LineLevel or DigitalAudioDisplayDevice or Spdif or RemoteNetworkDevice => false,
        Microphone or UnknownDigitalPassthrough => null,
        _ => null,
    };

    private static uint? ReadFormFactor(MMDevice device)
    {
        try
        {
            var store = device.Properties;
            if (!store.Contains(PropertyKeys.PKEY_AudioEndpoint_FormFactor))
            {
                return null;
            }

            return store[PropertyKeys.PKEY_AudioEndpoint_FormFactor].Value switch
            {
                uint u => u,
                int i => (uint)i,
                _ => null,
            };
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static string? ConnectedDevicePath(MMDevice device)
    {
        var topology = device.DeviceTopology;
        return topology.ConnectorCount > 0 ? topology.GetConnector(0).ConnectedToDeviceId : null;
    }

    private static string? SafeGet(Func<string?> get)
    {
        try
        {
            return get();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or NotImplementedException or InvalidCastException)
        {
            return null;
        }
    }
}
