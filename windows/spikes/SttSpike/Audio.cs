namespace SttSpike;

/// <summary>Minimal WAV I/O and DSP helpers. Everything is mono float32 in [-1, 1].</summary>
public static class Audio
{
    public const int TargetRate = 16000;

    public static (float[] Samples, int Rate) ReadWav(string path)
    {
        using var br = new BinaryReader(File.OpenRead(path));
        if (new string(br.ReadChars(4)) != "RIFF") throw new InvalidDataException("not RIFF");
        br.ReadInt32();
        if (new string(br.ReadChars(4)) != "WAVE") throw new InvalidDataException("not WAVE");
        int fmt = 0, ch = 0, rate = 0, bits = 0;
        byte[]? data = null;
        while (br.BaseStream.Position + 8 <= br.BaseStream.Length)
        {
            var id = new string(br.ReadChars(4));
            int size = br.ReadInt32();
            long next = br.BaseStream.Position + size + (size & 1);
            if (id == "fmt ")
            {
                fmt = br.ReadInt16(); ch = br.ReadInt16(); rate = br.ReadInt32();
                br.ReadInt32(); br.ReadInt16(); bits = br.ReadInt16();
                if (fmt == unchecked((short)0xFFFE) || fmt == 0xFFFE)
                {
                    br.ReadInt16(); br.ReadInt16(); br.ReadInt32();
                    fmt = br.ReadInt16(); // sub-format GUID first 2 bytes: 1 = PCM, 3 = float
                }
            }
            else if (id == "data")
            {
                size = (int)Math.Min(size, br.BaseStream.Length - br.BaseStream.Position);
                data = br.ReadBytes(size);
            }
            br.BaseStream.Position = Math.Min(next, br.BaseStream.Length);
        }
        if (data == null || ch == 0) throw new InvalidDataException("missing fmt/data");
        int bps = bits / 8, frames = data.Length / (bps * ch);
        var mono = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            double acc = 0;
            for (int c = 0; c < ch; c++)
            {
                int o = (i * ch + c) * bps;
                acc += (fmt, bits) switch
                {
                    (1, 16) => BitConverter.ToInt16(data, o) / 32768.0,
                    (1, 24) => ((data[o] | (data[o + 1] << 8) | ((sbyte)data[o + 2] << 16))) / 8388608.0,
                    (1, 32) => BitConverter.ToInt32(data, o) / 2147483648.0,
                    (3, 32) => BitConverter.ToSingle(data, o),
                    _ => throw new NotSupportedException($"wav format {fmt}/{bits}")
                };
            }
            mono[i] = (float)(acc / ch);
        }
        return (mono, rate);
    }

    public static void WriteWav(string path, float[] s, int rate = TargetRate)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var bw = new BinaryWriter(File.Create(path));
        bw.Write("RIFF"u8); bw.Write(36 + s.Length * 2); bw.Write("WAVE"u8);
        bw.Write("fmt "u8); bw.Write(16); bw.Write((short)1); bw.Write((short)1);
        bw.Write(rate); bw.Write(rate * 2); bw.Write((short)2); bw.Write((short)16);
        bw.Write("data"u8); bw.Write(s.Length * 2);
        foreach (var x in s) bw.Write((short)Math.Clamp(Math.Round(x * 32767.0), -32768, 32767));
    }

    public static float[] LoadMono16k(string path)
    {
        var (s, r) = ReadWav(path);
        return r == TargetRate ? s : Resample(s, r, TargetRate);
    }

    /// <summary>Windowed-sinc resampler (Blackman, 32 taps each side). Fine for offline prep.</summary>
    public static float[] Resample(float[] x, int from, int to)
    {
        if (from == to) return (float[])x.Clone();
        const int half = 32;
        double ratio = (double)to / from, cutoff = Math.Min(1.0, ratio) * 0.95;
        int n = (int)Math.Floor(x.Length * ratio);
        var y = new float[n];
        Parallel.For(0, n, i =>
        {
            double t = i / ratio;
            int c = (int)Math.Floor(t);
            double acc = 0, wsum = 0;
            for (int k = c - half + 1; k <= c + half; k++)
            {
                if (k < 0 || k >= x.Length) continue;
                double d = t - k;
                double sinc = Math.Abs(d) < 1e-9 ? 1 : Math.Sin(Math.PI * cutoff * d) / (Math.PI * cutoff * d);
                double w = 0.42 + 0.5 * Math.Cos(Math.PI * d / half) + 0.08 * Math.Cos(2 * Math.PI * d / half);
                double h = cutoff * sinc * w;
                acc += x[k] * h; wsum += h;
            }
            y[i] = (float)(wsum != 0 ? acc / wsum * 1.0 : 0);
        });
        return y;
    }

    public static double Rms(ReadOnlySpan<float> s)
    {
        double a = 0; foreach (var v in s) a += v * v;
        return s.Length == 0 ? 0 : Math.Sqrt(a / s.Length);
    }

    /// <summary>Trim leading/trailing near-silence (TTS pads its output).</summary>
    public static float[] Trim(float[] s, double thresh = 0.003)
    {
        int a = 0, b = s.Length - 1;
        while (a < s.Length && Math.Abs(s[a]) < thresh) a++;
        while (b > a && Math.Abs(s[b]) < thresh) b--;
        return s[a..(b + 1)];
    }

    /// <summary>Approximate pink noise (Paul Kellet's filter), unit RMS.</summary>
    public static float[] PinkNoise(int n, int seed)
    {
        var rng = new Random(seed);
        var y = new float[n];
        double b0 = 0, b1 = 0, b2 = 0, b3 = 0, b4 = 0, b5 = 0, b6 = 0;
        for (int i = 0; i < n; i++)
        {
            double w = rng.NextDouble() * 2 - 1;
            b0 = 0.99886 * b0 + w * 0.0555179; b1 = 0.99332 * b1 + w * 0.0750759;
            b2 = 0.96900 * b2 + w * 0.1538520; b3 = 0.86650 * b3 + w * 0.3104856;
            b4 = 0.55000 * b4 + w * 0.5329522; b5 = -0.7616 * b5 - w * 0.0168980;
            y[i] = (float)(b0 + b1 + b2 + b3 + b4 + b5 + b6 + w * 0.5362); b6 = w * 0.115926;
        }
        var r = Rms(y); for (int i = 0; i < n; i++) y[i] = (float)(y[i] / r);
        return y;
    }

    /// <summary>Simulate a narrowband phone/VoIP leg: 300 Hz high-pass, 8 kHz round trip (3.4 kHz band), mild clipping.</summary>
    public static float[] PhoneBand(float[] s)
    {
        var down = Resample(s, TargetRate, 8000);
        double rc = 1.0 / (2 * Math.PI * 300), dt = 1.0 / 8000, a = rc / (rc + dt);
        double prevX = 0, prevY = 0;
        for (int i = 0; i < down.Length; i++)
        {
            double y = a * (prevY + down[i] - prevX);
            prevX = down[i]; prevY = y;
            down[i] = (float)Math.Tanh(y * 1.5) / 1.5f;
        }
        return Resample(down, 8000, TargetRate);
    }
}
