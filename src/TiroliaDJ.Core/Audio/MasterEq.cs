namespace TiroliaDJ.Core.Audio;

/// <summary>Saved tone control; 0 dB everywhere = untouched sound.</summary>
public sealed class EqSettings
{
    public double LowDb { get; set; }
    public double MidDb { get; set; }
    public double HighDb { get; set; }
}

/// <summary>
/// Three-band tone control on the master bus (speakers and stream alike): a low shelf at 120 Hz, a presence bell at
/// 1 kHz and a high shelf at 8 kHz (the classic RBJ audio-EQ-cookbook filters), each -12..+12 dB. Gain changes glide
/// over ~40 ms so dragging a slider never clicks, and when everything sits at 0 dB the audio passes through untouched,
/// bit for bit. Any thread may call <see cref="SetGains"/>; <see cref="Process"/> runs on the audio thread.
/// </summary>
public sealed class MasterEq
{
    public const double MaxDb = 12;
    private const float LowHz = 120f, MidHz = 1000f, HighHz = 8000f, MidQ = 0.8f;
    private const int ChunkFrames = 128;                       // coefficients are refreshed per chunk while gliding
    private const float SettleDb = 0.02f;

    private readonly int _fs;
    private volatile float _wantLow, _wantMid, _wantHigh;      // written by the UI thread
    private float _low, _mid, _high;                           // what the filters are set to right now
    private readonly float _glide;
    private readonly Biquad _lowL = new(), _lowR = new(), _midL = new(), _midR = new(), _highL = new(), _highR = new();

    public MasterEq(int sampleRate = 44100)
    {
        _fs = sampleRate;
        _glide = (float)(1 - Math.Exp(-1.0 / (0.04 * sampleRate / ChunkFrames)));   // ~40 ms to settle
    }

    /// <summary>Not flat (or still gliding back to flat): the caller keeps a limiter behind a boosted signal.</summary>
    public bool Active => _wantLow != 0 || _wantMid != 0 || _wantHigh != 0 || _low != 0 || _mid != 0 || _high != 0;

    /// <summary>Values are clamped to ±<see cref="MaxDb"/>; anything unreadable (a hand-edited file) counts as 0.</summary>
    public void SetGains(double lowDb, double midDb, double highDb)
    {
        static float San(double v) => double.IsFinite(v) ? (float)Math.Clamp(v, -MaxDb, MaxDb) : 0f;
        _wantLow = San(lowDb); _wantMid = San(midDb); _wantHigh = San(highDb);
    }

    private bool _primed;

    public void Process(float[] buffer, int offset, int count)
    {
        if (!Active) { _primed = false; return; }              // flat: bit-exact passthrough
        if (!_primed)                                          // audio moved on while the EQ was bypassed: old filter
        {                                                      // state would click, so start the filters clean
            _lowL.Reset(); _lowR.Reset(); _midL.Reset(); _midR.Reset(); _highL.Reset(); _highR.Reset();
            _primed = true;
        }
        for (int done = 0; done + 1 < count; )
        {
            Glide();
            int until = Math.Min(count, done + ChunkFrames * 2);
            for (int i = done; i + 1 < until; i += 2)
            {
                float l = buffer[offset + i], r = buffer[offset + i + 1];
                if (!float.IsFinite(l)) l = 0;                 // a NaN would poison the filter state for good
                if (!float.IsFinite(r)) r = 0;
                l = _highL.Process(_midL.Process(_lowL.Process(l)));
                r = _highR.Process(_midR.Process(_lowR.Process(r)));
                buffer[offset + i] = l; buffer[offset + i + 1] = r;
            }
            done = until;
        }
    }

    /// <summary>One smoothing step towards the wanted gains; refreshes the filters only when something moved.</summary>
    private void Glide()
    {
        float wl = _wantLow, wm = _wantMid, wh = _wantHigh;
        if (wl == _low && wm == _mid && wh == _high) return;
        _low = Step(_low, wl); _mid = Step(_mid, wm); _high = Step(_high, wh);
        var lo = Shelf(_low, LowHz, _fs, high: false); _lowL.Set(lo); _lowR.Set(lo);
        var mi = Peak(_mid, MidHz, MidQ, _fs); _midL.Set(mi); _midR.Set(mi);
        var hi = Shelf(_high, HighHz, _fs, high: true); _highL.Set(hi); _highR.Set(hi);

        float Step(float now, float want)
        {
            float next = now + (want - now) * _glide;
            return MathF.Abs(next - want) < SettleDb ? want : next;
        }
    }

    // ------------------------------------------------------------------ filters (RBJ audio EQ cookbook)

    internal readonly struct Coefs
    {
        public readonly float B0, B1, B2, A1, A2;
        public Coefs(double b0, double b1, double b2, double a0, double a1, double a2)
        { B0 = (float)(b0 / a0); B1 = (float)(b1 / a0); B2 = (float)(b2 / a0); A1 = (float)(a1 / a0); A2 = (float)(a2 / a0); }
    }

    /// <summary>Direct form II transposed; <see cref="Set"/> keeps the state, so a glide never clicks.</summary>
    private sealed class Biquad
    {
        private Coefs _c = new(1, 0, 0, 1, 0, 0);
        private float _z1, _z2;
        public void Set(in Coefs c) => _c = c;
        public void Reset() => _z1 = _z2 = 0;
        public float Process(float x)
        {
            float y = _c.B0 * x + _z1;
            // + d - d flushes a tail below ~1e-25 to zero: during silence the state would otherwise decay into
            // subnormal floats, and .NET does no flush-to-zero, so every operation on them is many times slower -
            // exactly on the old PCs this program targets
            const float d = 1e-18f;
            _z1 = (_c.B1 * x - _c.A1 * y + _z2 + d) - d;
            _z2 = (_c.B2 * x - _c.A2 * y + d) - d;
            return y;
        }
    }

    internal static Coefs Shelf(float gainDb, float fc, int fs, bool high)
    {
        double A = Math.Pow(10, gainDb / 40.0);
        double w = 2 * Math.PI * fc / fs, cos = Math.Cos(w);
        double alpha = Math.Sin(w) / 2 * Math.Sqrt(2);                    // shelf slope S = 1
        double k = 2 * Math.Sqrt(A) * alpha;
        return high
            ? new Coefs(
                A * ((A + 1) + (A - 1) * cos + k), -2 * A * ((A - 1) + (A + 1) * cos), A * ((A + 1) + (A - 1) * cos - k),
                (A + 1) - (A - 1) * cos + k, 2 * ((A - 1) - (A + 1) * cos), (A + 1) - (A - 1) * cos - k)
            : new Coefs(
                A * ((A + 1) - (A - 1) * cos + k), 2 * A * ((A - 1) - (A + 1) * cos), A * ((A + 1) - (A - 1) * cos - k),
                (A + 1) + (A - 1) * cos + k, -2 * ((A - 1) + (A + 1) * cos), (A + 1) + (A - 1) * cos - k);
    }

    internal static Coefs Peak(float gainDb, float fc, float q, int fs)
    {
        double A = Math.Pow(10, gainDb / 40.0);
        double w = 2 * Math.PI * fc / fs, cos = Math.Cos(w), alpha = Math.Sin(w) / (2 * q);
        return new Coefs(1 + alpha * A, -2 * cos, 1 - alpha * A, 1 + alpha / A, -2 * cos, 1 - alpha / A);
    }
}
