namespace TiroliaDJ.Core.Audio;

public readonly record struct LoudnessResult(double Lufs, double PeakDb);

/// <summary>
/// Integrated loudness in LUFS following ITU-R BS.1770 / EBU R128 (K-weighting, 400 ms blocks, absolute gate at
/// -70 LUFS and relative gate at -10 LU): the measure radio and streaming services use to even out songs.
/// </summary>
public static class LoudnessMeter
{
    public const double Silence = -70.0;
    private const int SampleRate = 44100;                 // TrackReader always delivers 44.1 kHz stereo
    private const int SubBlock = SampleRate / 10;         // 100 ms; a 400 ms block is four of them (75% overlap)

    public static LoudnessResult Analyze(string path, CancellationToken ct = default)
    {
        using var reader = new TrackReader(path);
        return Analyze(reader, ct);
    }

    /// <summary>Reads the whole source (interleaved stereo float, 44.1 kHz) and returns its integrated loudness and sample peak.</summary>
    public static LoudnessResult Analyze(ITrackReader reader, CancellationToken ct = default)
    {
        var (shelfL, hpL) = Filters(SampleRate);
        var (shelfR, hpR) = Filters(SampleRate);

        var buffer = new float[SubBlock * 2];
        var sub = new List<double>();                     // mean-square energy of each 100 ms sub-block
        double sumL = 0, sumR = 0, peak = 0;
        int inBlock = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int n = reader.Read(buffer, 0, buffer.Length);
            if (n <= 0) break;
            for (int i = 0; i + 1 < n; i += 2)
            {
                float l = buffer[i], r = buffer[i + 1];
                peak = Math.Max(peak, Math.Max(Math.Abs(l), Math.Abs(r)));
                double fl = hpL.Process(shelfL.Process(l)), fr = hpR.Process(shelfR.Process(r));
                sumL += fl * fl; sumR += fr * fr;
                if (++inBlock == SubBlock)
                {
                    sub.Add((sumL + sumR) / SubBlock);
                    sumL = sumR = 0; inBlock = 0;
                }
            }
        }
        if (inBlock > SubBlock / 4) sub.Add((sumL + sumR) / inBlock);     // a short tail still counts

        double peakDb = peak > 0 ? 20 * Math.Log10(peak) : -120;
        return new LoudnessResult(Integrated(sub), peakDb);
    }

    private static double ToLufs(double energy) => -0.691 + 10 * Math.Log10(energy);

    private static double Integrated(List<double> sub)
    {
        if (sub.Count == 0) return Silence;

        // 400 ms blocks, hopping 100 ms; very short material falls back to its single average
        var blocks = new List<double>();
        for (int j = 0; j + 3 < sub.Count; j++) blocks.Add((sub[j] + sub[j + 1] + sub[j + 2] + sub[j + 3]) / 4);
        if (blocks.Count == 0) blocks.Add(sub.Average());

        var absGated = blocks.Where(e => e > 0 && ToLufs(e) > Silence).ToList();
        if (absGated.Count == 0) return Silence;

        double relativeGate = ToLufs(absGated.Average()) - 10;
        var gated = absGated.Where(e => ToLufs(e) > relativeGate).ToList();
        return gated.Count == 0 ? ToLufs(absGated.Average()) : ToLufs(gated.Average());
    }

    private sealed class Biquad
    {
        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _z1, _z2;
        public Biquad(double b0, double b1, double b2, double a1, double a2) { _b0 = b0; _b1 = b1; _b2 = b2; _a1 = a1; _a2 = a2; }
        public double Process(double x)
        {
            double y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            return y;
        }
    }

    /// <summary>The two K-weighting stages: a high-frequency shelf and a 38 Hz high-pass (coefficients derived for any sample rate).</summary>
    private static (Biquad Shelf, Biquad HighPass) Filters(int fs)
    {
        double f0 = 1681.974450955533, g = 3.999843853973347, q = 0.7071752369554196;
        double k = Math.Tan(Math.PI * f0 / fs), vh = Math.Pow(10, g / 20), vb = Math.Pow(vh, 0.4996667741545416);
        double a0 = 1 + k / q + k * k;
        var shelf = new Biquad((vh + vb * k / q + k * k) / a0, 2 * (k * k - vh) / a0, (vh - vb * k / q + k * k) / a0,
                               2 * (k * k - 1) / a0, (1 - k / q + k * k) / a0);

        f0 = 38.13547087602444; q = 0.5003270373238773;
        k = Math.Tan(Math.PI * f0 / fs);
        double d = 1 + k / q + k * k;
        var hp = new Biquad(1, -2, 1, 2 * (k * k - 1) / d, (1 - k / q + k * k) / d);
        return (shelf, hp);
    }
}
