using SherpaOnnx;

namespace SttSpike;

public readonly record struct EngineEvent(bool IsFinal, string Text);

/// <summary>One audio channel's recognizer state. Models are shared across channels via <see cref="ModelSet"/>.</summary>
public interface IChannelEngine : IDisposable
{
    void Accept(float[] chunk16k, List<EngineEvent> sink);
    void Finish(List<EngineEvent> sink);
}

public sealed class EngineOptions
{
    public string Kind = "zipformer";        // zipformer | parakeet | twopass
    public string Model = "";                // streaming model dir (zipformer/nemotron) or offline dir for kind=parakeet
    public string Model2 = "";               // offline model dir for twopass
    public string Vad = "";                  // silero_vad.onnx
    public string Provider = "cpu";
    public int Threads = 2;
    public string? Hotwords;                 // file with one phrase per line
    public float HotwordsScore = 1.5f;
    public bool PreferInt8 = true;
    public float EndpointSilence = 0.8f;     // rule2: trailing silence after speech
    public float VadMinSilence = 0.5f;
}

/// <summary>Loads the recognizers once; creates per-channel engines.</summary>
public sealed class ModelSet : IDisposable
{
    public OnlineRecognizer? Online;
    public OfflineRecognizer? Offline;
    public long ModelBytes;                  // on-disk bytes of every model file actually loaded (incl. VAD)
    private readonly EngineOptions _o;

    public ModelSet(EngineOptions o)
    {
        _o = o;
        switch (o.Kind)
        {
            case "zipformer": Online = CreateOnline(o.Model); break;
            case "parakeet": Offline = CreateOffline(o.Model); break;
            case "twopass": Online = CreateOnline(o.Model); Offline = CreateOffline(o.Model2); break;
            default: throw new ArgumentException($"unknown kind {o.Kind}");
        }
        if (o.Kind != "zipformer" && File.Exists(o.Vad)) ModelBytes += new FileInfo(o.Vad).Length;
    }

    public IChannelEngine CreateChannel() => _o.Kind switch
    {
        "zipformer" => new StreamingChannel(Online!, emitFinals: true),
        "parakeet" => new VadOfflineChannel(Offline!, null, _o),
        "twopass" => new VadOfflineChannel(Offline!, new StreamingChannel(Online!, emitFinals: false), _o),
        _ => throw new InvalidOperationException()
    };

    public static string Pick(string dir, string part, bool int8)
    {
        var all = Directory.GetFiles(dir, "*.onnx").Where(f => Path.GetFileName(f).Contains(part, StringComparison.OrdinalIgnoreCase)).ToList();
        if (all.Count == 0) throw new FileNotFoundException($"no *{part}*.onnx in {dir}");
        var q = all.Where(f => f.Contains(".int8.")).ToList();
        var fp = all.Except(q).ToList();
        // decoders are tiny and often only shipped in fp32; int8 decoder hurts accuracy on some models
        if (part == "decoder" && fp.Count > 0) return fp.OrderBy(f => f.Length).First();
        return (int8 && q.Count > 0 ? q : (fp.Count > 0 ? fp : q)).OrderBy(f => f.Length).First();
    }

    private OnlineRecognizer CreateOnline(string dir)
    {
        var c = new OnlineRecognizerConfig();
        c.FeatConfig.SampleRate = 16000;
        c.FeatConfig.FeatureDim = 80;
        c.ModelConfig.Transducer.Encoder = Pick(dir, "encoder", _o.PreferInt8);
        c.ModelConfig.Transducer.Decoder = Pick(dir, "decoder", _o.PreferInt8);
        c.ModelConfig.Transducer.Joiner = Pick(dir, "joiner", _o.PreferInt8);
        c.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
        c.ModelConfig.NumThreads = _o.Threads;
        c.ModelConfig.Provider = _o.Provider;
        c.ModelConfig.Debug = 0;
        c.DecodingMethod = "greedy_search";
        c.EnableEndpoint = 1;
        c.Rule1MinTrailingSilence = 2.4f;
        c.Rule2MinTrailingSilence = _o.EndpointSilence;
        c.Rule3MinUtteranceLength = 20f;
        if (!string.IsNullOrEmpty(_o.Hotwords))
        {
            c.DecodingMethod = "modified_beam_search";
            c.MaxActivePaths = 4;
            c.HotwordsFile = _o.Hotwords;
            c.HotwordsScore = _o.HotwordsScore;
            var vocab = Path.Combine(dir, "bpe.vocab");
            if (File.Exists(vocab)) { c.ModelConfig.ModelingUnit = "bpe"; c.ModelConfig.BpeVocab = vocab; }
        }
        ModelBytes += Size(c.ModelConfig.Transducer.Encoder, c.ModelConfig.Transducer.Decoder, c.ModelConfig.Transducer.Joiner, c.ModelConfig.Tokens);
        Console.Error.WriteLine($"[load] online {Path.GetFileName(c.ModelConfig.Transducer.Encoder)} / {Path.GetFileName(c.ModelConfig.Transducer.Decoder)} / {Path.GetFileName(c.ModelConfig.Transducer.Joiner)} decoding={c.DecodingMethod}");
        return new OnlineRecognizer(c);
    }

    private OfflineRecognizer CreateOffline(string dir)
    {
        var c = new OfflineRecognizerConfig();
        c.FeatConfig.SampleRate = 16000;
        c.FeatConfig.FeatureDim = 80;
        c.ModelConfig.Transducer.Encoder = Pick(dir, "encoder", _o.PreferInt8);
        c.ModelConfig.Transducer.Decoder = Pick(dir, "decoder", _o.PreferInt8);
        c.ModelConfig.Transducer.Joiner = Pick(dir, "joiner", _o.PreferInt8);
        c.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
        c.ModelConfig.ModelType = "nemo_transducer";
        c.ModelConfig.NumThreads = _o.Threads;
        c.ModelConfig.Provider = _o.Provider;
        c.DecodingMethod = "greedy_search";
        ModelBytes += Size(c.ModelConfig.Transducer.Encoder, c.ModelConfig.Transducer.Decoder, c.ModelConfig.Transducer.Joiner, c.ModelConfig.Tokens);
        Console.Error.WriteLine($"[load] offline {Path.GetFileName(c.ModelConfig.Transducer.Encoder)} / {Path.GetFileName(c.ModelConfig.Transducer.Decoder)} / {Path.GetFileName(c.ModelConfig.Transducer.Joiner)}");
        return new OfflineRecognizer(c);
    }

    private static long Size(params string[] files) => files.Sum(f => new FileInfo(f).Length);

    public void Dispose() { Online?.Dispose(); Offline?.Dispose(); }
}

/// <summary>Streaming transducer: volatile partials, finals on endpoint (when emitFinals).</summary>
public sealed class StreamingChannel : IChannelEngine
{
    private readonly OnlineRecognizer _r;
    private OnlineStream _s;
    private readonly bool _emitFinals;
    private string _last = "";

    public StreamingChannel(OnlineRecognizer r, bool emitFinals) { _r = r; _s = r.CreateStream(); _emitFinals = emitFinals; }

    public void Accept(float[] chunk, List<EngineEvent> sink)
    {
        _s.AcceptWaveform(Audio.TargetRate, chunk);
        Drain(sink, finishing: false);
    }

    private void Drain(List<EngineEvent> sink, bool finishing)
    {
        while (_r.IsReady(_s)) _r.Decode(_s);
        var text = _r.GetResult(_s).Text.Trim();
        bool endpoint = finishing || _r.IsEndpoint(_s);
        if (endpoint)
        {
            if (text.Length > 0) sink.Add(new EngineEvent(_emitFinals, text));
            _r.Reset(_s);
            _last = "";
        }
        else if (text != _last && text.Length > 0)
        {
            sink.Add(new EngineEvent(false, text));
            _last = text;
        }
    }

    public void Finish(List<EngineEvent> sink)
    {
        _s.AcceptWaveform(Audio.TargetRate, new float[Audio.TargetRate * 6 / 10]); // tail padding
        _s.InputFinished();
        Drain(sink, finishing: true);
    }

    public void Dispose() => _s.Dispose();
}

/// <summary>Silero VAD segments -> offline recognizer finals. Optional streaming engine supplies partials (two-pass).</summary>
public sealed class VadOfflineChannel : IChannelEngine
{
    private readonly OfflineRecognizer _off;
    private readonly StreamingChannel? _partials;
    private readonly VoiceActivityDetector _vad;
    private readonly List<EngineEvent> _tmp = new();

    public VadOfflineChannel(OfflineRecognizer off, StreamingChannel? partials, EngineOptions o)
    {
        _off = off; _partials = partials;
        var c = new VadModelConfig();
        c.SileroVad.Model = o.Vad;
        c.SileroVad.Threshold = 0.5f;
        c.SileroVad.MinSilenceDuration = o.VadMinSilence;
        c.SileroVad.MinSpeechDuration = 0.25f;
        c.SileroVad.MaxSpeechDuration = 20f;
        c.SileroVad.WindowSize = 512;
        c.SampleRate = Audio.TargetRate;
        c.NumThreads = 1;
        c.Provider = "cpu";
        _vad = new VoiceActivityDetector(c, 60);
    }

    public void Accept(float[] chunk, List<EngineEvent> sink)
    {
        if (_partials != null)
        {
            _tmp.Clear();
            _partials.Accept(chunk, _tmp);
            foreach (var e in _tmp) sink.Add(e with { IsFinal = false });
        }
        _vad.AcceptWaveform(chunk);
        DrainVad(sink);
    }

    private void DrainVad(List<EngineEvent> sink)
    {
        while (!_vad.IsEmpty())
        {
            var seg = _vad.Front();
            var samples = seg.Samples;
            _vad.Pop();
            using var s = _off.CreateStream();
            // small pad helps the offline model on clipped segment edges
            var padded = new float[samples.Length + 3200];
            Array.Copy(samples, 0, padded, 1600, samples.Length);
            s.AcceptWaveform(Audio.TargetRate, padded);
            _off.Decode(s);
            var text = s.Result.Text.Trim();
            if (text.Length > 0) sink.Add(new EngineEvent(true, text));
        }
    }

    public void Finish(List<EngineEvent> sink)
    {
        if (_partials != null) { _tmp.Clear(); _partials.Finish(_tmp); foreach (var e in _tmp) sink.Add(e with { IsFinal = false }); }
        _vad.Flush();
        DrainVad(sink);
    }

    public void Dispose() { _vad.Dispose(); _partials?.Dispose(); }
}
