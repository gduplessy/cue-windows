// Windows: replaces macos/Sources/CueCore/Transcription/AppleSpeechEngine.swift (macOS SpeechAnalyzer) with
// sherpa-onnx. Same contract: one pipeline per channel, volatile results replace each other, finals commit,
// vocabulary applies live, StopAll finalizes pending text. Settings are the ones spike 005 measured.

using System.Threading.Channels;
using Cue.Core.Audio;
using Cue.Core.Logging;
using Cue.Core.Models;
using Cue.Core.Transcription;
using Cue.Speech.Models;
using SherpaOnnx;

namespace Cue.Speech;

/// <summary>A required model is not installed or could not be loaded.</summary>
public sealed class SpeechModelUnavailableException : Exception
{
    public SpeechModelUnavailableException()
    {
    }

    public SpeechModelUnavailableException(string message)
        : base(message)
    {
    }

    public SpeechModelUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public sealed class SherpaTranscriptionEngine : ITranscriptionEngine, IAsyncDisposable
{
    private const string Category = "speech";
    private const int Threads = 2;

    private readonly SpeechOptions _options;
    private readonly ModelManager _models;
    private readonly bool _ownsModels;
    private readonly CueLogger? _log;
    private readonly Func<TranscriptionMode> _modeProvider;

    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly SemaphoreSlim _channelGate = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly Dictionary<AudioChannel, ChannelPipeline> _pipelines = [];
    private readonly Dictionary<AudioChannel, int> _generations = [];

    private OnlineRecognizer? _online;
    private OfflineRecognizer? _offline;
    private string? _vadPath;
    private HotwordEncoder? _encoder;
    private IReadOnlyList<string> _terms = [];
    private HotwordSet _hotwords = new(0, "");
    private int _disposed;

    public SherpaTranscriptionEngine(
        SpeechOptions? options = null,
        ModelManager? models = null,
        CueLogger? log = null,
        Func<TranscriptionMode>? modeProvider = null)
    {
        _options = options ?? new SpeechOptions();
        _ownsModels = models is null;
        _models = models ?? new ModelManager(_options.ModelsRoot, log: log);
        _log = log;
        _modeProvider = modeProvider ?? (() => _options.Mode);
    }

    public RemotePitch RemotePitch { get; } = new();

    public string Name => "sherpa-onnx (On-Device)";

    /// <summary>
    /// The mode channels start in. <see cref="TranscriptionMode.Default"/> when high accuracy was requested but its
    /// download is not ready. Meaningful after <see cref="LoadAsync"/>.
    /// </summary>
    public TranscriptionMode ActiveMode { get; private set; } = TranscriptionMode.Default;

    /// <summary>
    /// Loads the models once; both channels share them. The app calls this at start-up so that call detection never
    /// waits (Parakeet takes 8-12 s cold). Call again after installing the optional download to pick it up.
    /// </summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        await _loadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            await Task.Run(Load, ct).ConfigureAwait(false);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    public async Task StartChannelAsync(
        AudioChannel channel,
        ChannelReader<AudioFrame> audioStream,
        Action<TranscriptionUpdate> onUpdate,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(audioStream);
        ArgumentNullException.ThrowIfNull(onUpdate);
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        // A newer start or a stop supersedes this one while it waits for the models.
        var generation = NextGeneration(channel);
        await _channelGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (_pipelines.Remove(channel, out var previous))
            {
                await previous.CancelAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _channelGate.Release();
        }

        await LoadAsync(ct).ConfigureAwait(false);

        await _channelGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (!IsCurrent(channel, generation) || ct.IsCancellationRequested)
            {
                return;
            }

            var processor = CreateProcessor(channel, onUpdate);
            _pipelines[channel] = new ChannelPipeline(
                audioStream,
                processor,
                error => _log?.Error(Category, $"Transcription failed on {channel}: {error.Message}"),
                dropped =>
                {
                    if (dropped == 1 || dropped % 50 == 0)
                    {
                        _log?.Warn(Category, $"Transcription queue full on {channel}; dropped {dropped} audio chunks");
                    }
                }, channel == AudioChannel.RemoteSystem ? RemotePitch : null);
            _log?.Info(Category, $"Transcribing {channel} ({ActiveMode})");
        }
        finally
        {
            _channelGate.Release();
        }
    }

    /// <summary>
    /// Takes effect on running channels at their next endpoint, without reloading the model or dropping audio.
    /// High-accuracy finals are not biased (Parakeet), only their partials.
    /// </summary>
    public Task UpdateVocabularyAsync(IReadOnlyList<string> terms)
    {
        ArgumentNullException.ThrowIfNull(terms);
        var normalized = VocabularyHelper.Normalize(terms, HotwordEncoder.MaxTerms).ToArray();
        lock (_stateLock)
        {
            if (!normalized.SequenceEqual(_terms, StringComparer.Ordinal))
            {
                _terms = normalized;
                PublishHotwords();
            }
        }

        return Task.CompletedTask;
    }

    public async Task StopAllAsync()
    {
        lock (_stateLock)
        {
            // Invalidate in-flight starts before draining.
            foreach (var channel in Enum.GetValues<AudioChannel>())
            {
                _generations[channel] = _generations.GetValueOrDefault(channel) + 1;
            }
        }

        await _channelGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_pipelines.Values.Select(p => p.FinishAsync()).ToArray()).ConfigureAwait(false);
            _pipelines.Clear();
        }
        finally
        {
            _channelGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAllAsync().ConfigureAwait(false);
        await _loadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _channelGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_pipelines.Count > 0)
                {
                    await Task.WhenAll(_pipelines.Values.Select(p => p.CancelAsync()).ToArray()).ConfigureAwait(false);
                    _pipelines.Clear();
                }

                _online?.Dispose();
                _offline?.Dispose();
                _online = null;
                _offline = null;
            }
            finally
            {
                _channelGate.Release();
            }
        }
        finally
        {
            _loadGate.Release();
        }

        if (_ownsModels)
        {
            _models.Dispose();
        }

        // _loadGate and _channelGate never allocate AvailableWaitHandle (no OS kernel handle);
        // leaving them for GC avoids ObjectDisposedException if a concurrent caller is still in finally { Release(); }.
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private int NextGeneration(AudioChannel channel)
    {
        lock (_stateLock)
        {
            return _generations[channel] = _generations.GetValueOrDefault(channel) + 1;
        }
    }

    private bool IsCurrent(AudioChannel channel, int generation)
    {
        lock (_stateLock)
        {
            return _generations.GetValueOrDefault(channel) == generation;
        }
    }

    private IChannelProcessor CreateProcessor(AudioChannel channel, Action<TranscriptionUpdate> onUpdate)
    {
        void Emit(string text, bool isFinal)
        {
            try
            {
                onUpdate(new TranscriptionUpdate(channel, text, isFinal));
            }
#pragma warning disable CA1031 // A faulty subscriber must not end transcription.
            catch (Exception error)
#pragma warning restore CA1031
            {
                _log?.Error(Category, $"Transcription subscriber failed on {channel}: {error.Message}");
            }
        }

        var highAccuracy = ActiveMode == TranscriptionMode.HighAccuracy;
        VoiceActivityDetector? vad = null;
        StreamingProcessor? streaming = null;
        try
        {
            vad = highAccuracy ? CreateVad(_vadPath!) : null;
            streaming = new StreamingProcessor(_online!, () => Volatile.Read(ref _hotwords), !highAccuracy, Emit);
            return vad is null ? streaming : new TwoPassProcessor(streaming, _offline!, vad, Emit);
        }
        catch
        {
            vad?.Dispose();
            streaming?.Dispose();
            throw;
        }
    }

    // Runs under _loadGate.
    private void Load()
    {
        if (_online is null)
        {
            var directory = StreamingDirectory()
                ?? throw new SpeechModelUnavailableException(
                    $"Speech model '{ModelManifest.ZipformerId}' is not installed.");
            var online = CreateOnline(directory);
            HotwordEncoder encoder;
            try
            {
                encoder = new HotwordEncoder(File.ReadAllLines(Path.Combine(directory, ModelManifest.TokensFile)));
            }
            catch
            {
                online.Dispose();
                throw;
            }

            _online = online;
            lock (_stateLock)
            {
                _encoder = encoder;
                PublishHotwords();
            }

            _log?.Info(Category, "Streaming speech model loaded");
        }

        // Windows: read the live mode on every load/call start so toggling HighAccuracy requires no restart.
        var requestedMode = _modeProvider();
        ActiveMode = requestedMode == TranscriptionMode.HighAccuracy && TryLoadHighAccuracy()
            ? TranscriptionMode.HighAccuracy
            : TranscriptionMode.Default;
    }

    private bool TryLoadHighAccuracy()
    {
        var directory = ParakeetDirectory();
        var vadPath = VadPath();
        if (directory is null || vadPath is null)
        {
            _log?.Warn(Category, "High-accuracy models are not installed; using the default mode");
            return false;
        }

        if (_offline is null)
        {
            try
            {
                using (var probe = CreateVad(vadPath))
                {
                }

                _offline = CreateOffline(directory);
                _vadPath = vadPath;
                _log?.Info(Category, "High-accuracy speech model loaded");
            }
#pragma warning disable CA1031 // The optional download must never block transcription.
            catch (Exception error)
#pragma warning restore CA1031
            {
                _log?.Error(Category, $"High-accuracy models failed to load, using the default mode: {error.Message}");
                return false;
            }
        }

        return true;
    }

    private string? StreamingDirectory() => ModelDirectory(
        _options.StreamingModelDirectory,
        ModelManifest.ZipformerId,
        ModelManifest.ZipformerEncoder,
        ModelManifest.ZipformerDecoder,
        ModelManifest.ZipformerJoiner,
        ModelManifest.TokensFile);

    private string? ParakeetDirectory() => ModelDirectory(
        _options.ParakeetModelDirectory,
        ModelManifest.ParakeetId,
        ModelManifest.ParakeetEncoder,
        ModelManifest.ParakeetDecoder,
        ModelManifest.ParakeetJoiner,
        ModelManifest.TokensFile);

    private string? ModelDirectory(string? provisioned, string modelId, params string[] files)
    {
        if (provisioned is not null)
        {
            return files.All(f => File.Exists(Path.Combine(provisioned, f))) ? provisioned : null;
        }

        return _models.GetStatus(modelId).State == ModelState.Ready ? _models.DirectoryFor(modelId) : null;
    }

    private string? VadPath()
    {
        if (_options.SileroVadPath is { } path)
        {
            return File.Exists(path) ? path : null;
        }

        return _models.GetStatus(ModelManifest.SileroVadId).State == ModelState.Ready
            ? Path.Combine(_models.DirectoryFor(ModelManifest.SileroVadId), ModelManifest.SileroVadFile)
            : null;
    }

    // Caller holds _stateLock.
    private void PublishHotwords()
    {
        if (_encoder is null || !_options.EnableHotwords)
        {
            return; // Stored; encoded when the model's tokens are loaded.
        }

        var encoded = _encoder.Encode(_terms, _options.HotwordsScore);
        var joined = string.Join('/', encoded.Lines);
        if (string.Equals(joined, _hotwords.Hotwords, StringComparison.Ordinal))
        {
            return;
        }

        Volatile.Write(ref _hotwords, new HotwordSet(_hotwords.Version + 1, joined));
        // Counts only: the terms are attendee names.
        _log?.Info(Category, $"Vocabulary: {encoded.Lines.Count} hotwords, {encoded.SkippedCount} untokenizable terms skipped");
    }

    private OnlineRecognizer CreateOnline(string directory)
    {
        var config = new OnlineRecognizerConfig();
        config.FeatConfig.SampleRate = ChannelPipeline.SampleRate;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.Transducer.Encoder = Path.Combine(directory, ModelManifest.ZipformerEncoder);
        config.ModelConfig.Transducer.Decoder = Path.Combine(directory, ModelManifest.ZipformerDecoder);
        config.ModelConfig.Transducer.Joiner = Path.Combine(directory, ModelManifest.ZipformerJoiner);
        config.ModelConfig.Tokens = Path.Combine(directory, ModelManifest.TokensFile);
        config.ModelConfig.NumThreads = Threads;
        config.ModelConfig.Provider = "cpu";
        config.ModelConfig.Debug = 0;
        config.EnableEndpoint = 1;
        config.Rule1MinTrailingSilence = 2.4f;
        config.Rule2MinTrailingSilence = 0.8f;
        config.Rule3MinUtteranceLength = 20f;
        config.DecodingMethod = _options.EnableHotwords ? "modified_beam_search" : "greedy_search";
        config.MaxActivePaths = 4;
        config.HotwordsScore = HotwordEncoder.ClampScore(_options.HotwordsScore);

        var recognizer = new OnlineRecognizer(config);
        return SherpaNative.IsValid(recognizer)
            ? recognizer
            : throw new SpeechModelUnavailableException(System.Text.Ascii.IsValid(directory)
                ? "The streaming speech model could not be loaded."
                // Windows: sherpa-onnx reads paths as UTF-8, the wrapper passes them in the ANSI code page.
                : "The streaming speech model could not be loaded. A non-ASCII model path needs a process whose "
                    + "active code page is UTF-8 (application manifest).");
    }

    private static OfflineRecognizer CreateOffline(string directory)
    {
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = ChannelPipeline.SampleRate;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.Transducer.Encoder = Path.Combine(directory, ModelManifest.ParakeetEncoder);
        config.ModelConfig.Transducer.Decoder = Path.Combine(directory, ModelManifest.ParakeetDecoder);
        config.ModelConfig.Transducer.Joiner = Path.Combine(directory, ModelManifest.ParakeetJoiner);
        config.ModelConfig.Tokens = Path.Combine(directory, ModelManifest.TokensFile);
        config.ModelConfig.ModelType = "nemo_transducer";
        config.ModelConfig.NumThreads = Threads;
        config.ModelConfig.Provider = "cpu";
        config.DecodingMethod = "greedy_search";

        var recognizer = new OfflineRecognizer(config);
        return SherpaNative.IsValid(recognizer)
            ? recognizer
            : throw new SpeechModelUnavailableException("The high-accuracy speech model could not be loaded.");
    }

    private static VoiceActivityDetector CreateVad(string modelPath)
    {
        var config = new VadModelConfig();
        config.SileroVad.Model = modelPath;
        config.SileroVad.Threshold = 0.5f;
        config.SileroVad.MinSilenceDuration = 0.5f;
        config.SileroVad.MinSpeechDuration = 0.25f;
        config.SileroVad.MaxSpeechDuration = 20f;
        config.SileroVad.WindowSize = 512;
        config.SampleRate = ChannelPipeline.SampleRate;
        config.NumThreads = 1;
        config.Provider = "cpu";

        var detector = new VoiceActivityDetector(config, 60);
        return SherpaNative.IsValid(detector)
            ? detector
            : throw new SpeechModelUnavailableException("The voice activity model could not be loaded.");
    }
}
