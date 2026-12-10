using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Cue.App.Services;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Audio;
using Cue.Core.Logging;
using Cue.Core.Models;
using Cue.Core.Transcription;

namespace Cue.App.Tests;

/// <summary>
/// One STA thread with a dispatcher for every WPF test: the HUD theme's styles belong to the thread that loaded them.
/// </summary>
internal static class Sta
{
    private static readonly Lazy<Dispatcher> Shared = new(() =>
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            ready.SetResult(dispatcher);
            Dispatcher.Run();
        })
        {
            IsBackground = true,
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.GetAwaiter().GetResult();
    });

    public static void Run(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        Shared.Value.Invoke(
            () =>
            {
                try
                {
                    action();
                }
#pragma warning disable CA1031 // Rethrown on the test thread.
                catch (Exception error)
#pragma warning restore CA1031
                {
                    failure = ExceptionDispatchInfo.Capture(error);
                }
            },
            TimeSpan.FromSeconds(60));
        failure?.Throw();
    }

    /// <summary>Runs queued dispatcher work (renders, layout) before the test looks at the result.</summary>
    public static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false, DispatcherPriority.ApplicationIdle);
        Dispatcher.PushFrame(frame);
    }
}

internal static class Visuals
{
    public static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child))
            {
                yield return nested;
            }
        }
    }

    public static string Text(DependencyObject root) => string.Join(
        "\n",
        Descendants(root).Prepend(root)
            .OfType<TextBlock>()
            .Where(IsShown)
            .Select(t => t.Text));

    public static Button Button(DependencyObject root, string name) => Descendants(root)
        .OfType<Button>()
        .Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == name);

    public static void Click(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    private static bool IsShown(DependencyObject element)
    {
        for (var current = element; current is not null; current = LogicalTreeHelper.GetParent(current))
        {
            if (current is UIElement { Visibility: not Visibility.Visible })
            {
                return false;
            }
        }
        return true;
    }

}

internal sealed class HudSandbox : IDisposable
{
    public HudSandbox()
    {
        Root = Directory.CreateTempSubdirectory("cue-hud-").FullName;
        Log = new CueLogger(Path.Combine(Root, "logs"));
        Settings = new SettingsStore(new MemorySettings());
        var settings = Settings.Settings;
        settings.ExportDirectory = Path.Combine(Root, "export");
        settings.MemoryDirectory = Path.Combine(Root, "vault");
        settings.WorkingDirectory = Root;
        Settings.Settings = settings;
    }

    public string Root { get; }

    public CueLogger Log { get; }

    public SettingsStore Settings { get; }

    private readonly List<CallOrchestrator> _orchestrators = [];

    /// <summary>Call on the STA thread: the orchestrator captures its context.</summary>
    public CallOrchestrator Orchestrator()
    {
        var orchestrator = new CallOrchestrator(
            Settings,
            new SilentSpeech(),
            new SilentAudio(),
            SynchronizationContext.Current!,
            logger: Log);
        _orchestrators.Add(orchestrator);
        return orchestrator;
    }

    public void Dispose()
    {
        Sta.Run(() => _orchestrators.ForEach(o => o.Dispose()));
        try
        {
            Log.Flush();
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A late log write may hold a file; the temp folder is disposable.
        }
    }

    private sealed class MemorySettings : ISettingsStorage
    {
        private byte[]? _data;

        public bool HasNonDataValue => false;

        public byte[]? Read() => _data;

        public void Write(byte[] data) => _data = data;

        public void WriteCorruptedBackup(byte[] data)
        {
        }
    }

    private sealed class SilentSpeech : ITranscriptionEngine
    {
        public string Name => "silent";

        public Task StartChannelAsync(
            AudioChannel channel,
            ChannelReader<AudioFrame> audioStream,
            Action<TranscriptionUpdate> onUpdate,
            CancellationToken ct = default) => Task.CompletedTask;

        public Task StopAllAsync() => Task.CompletedTask;
    }

    private sealed class SilentAudio : IDualAudioCapture
    {
        public Task<DualAudioStreams> StartAsync(
            bool captureMic = true,
            bool captureSystemAudio = true,
            Action<float>? onMicLevel = null,
            Action<float>? onRemoteLevel = null,
            Action<bool>? onRemoteSilentWarning = null,
            Action? onAudioRouteOrConfigChanged = null,
            CancellationToken ct = default) => Task.FromResult(new DualAudioStreams(
                AudioFrameChannel.CreateBounded().Reader,
                AudioFrameChannel.CreateBounded().Reader));

        public void Stop()
        {
        }
    }
}

internal sealed class RecordingNotifier : INotifier
{
    public List<string> Events { get; } = [];

    public void Show(string title, string message, Action? onClick = null) => Events.Add($"notice:{title}");

    public void ShowCallDetected(DetectedCall detected, Action start, Action dismiss) =>
        Events.Add($"detected:{detected.AppName}");

    public void DismissCallDetected() => Events.Add("detected:dismissed");

    public void ShowAutoEnd(PendingAutoEnd pending, Action keepListening, Action endNow) => Events.Add("autoend");

    public void DismissAutoEnd() => Events.Add("autoend:dismissed");
}
