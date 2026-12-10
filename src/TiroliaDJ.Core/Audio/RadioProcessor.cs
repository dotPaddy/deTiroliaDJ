namespace TiroliaDJ.Core.Audio;

/// <summary>How hard the radio sound is pushed.</summary>
public enum RadioStrength { Mild = 0, Normal = 1, Strong = 2 }

/// <summary>
/// "Radio sound" for interleaved stereo float audio, in the spirit of SAM's processing chain and of real radio processors:
/// an automatic gain control (slowly turns the whole signal up or down towards a fixed level), then a three-band
/// compressor (bass, mid, treble each compressed on their own, so a booming kick does not push the vocals down and
/// everything sounds full and steady). Put a <see cref="Limiter"/> after it.
/// </summary>
public sealed class RadioProcessor
{
    // crossover frequencies between bass | mid | treble
    private const float LowCross = 150f, HighCross = 3000f;

    private const float AgcMaxBoostDb = 12f, AgcMaxCutDb = 12f;
    private const float AgcSilenceDb = -55f;      // below this the gain is held, so silence and room noise are not pumped up
    private const float KneeDb = 6f;

    private readonly int _fs;
    private readonly float _msCoef, _agcUp, _agcDown;
    private float _ms, _agcDb;
    private readonly Splitter _left, _right;
    private readonly Band[] _bands;
    private RadioStrength _strength = RadioStrength.Normal;
    private volatile float _agcTargetDb = -18f;

    /// <summary>For tests: switch a stage off to check the rest on its own.</summary>
    internal bool AgcEnabled = true, CompressorEnabled = true;

    public RadioProcessor(int sampleRate = 44100)
    {
        _fs = sampleRate;
        _msCoef = Coef(2.0); _agcUp = Coef(3.0); _agcDown = Coef(1.0);
        _left = new Splitter(sampleRate); _right = new Splitter(sampleRate);
        _bands = new[]
        {
            new Band(Coef(0.025), Coef(0.250)),               // bass: slow, so single notes are not chopped up
            new Band(Coef(0.008), Coef(0.150)),               // mid: where voices live
            new Band(Coef(0.003), Coef(0.100)),               // treble: fast
        };
        Strength = RadioStrength.Normal;

        float Coef(double seconds) => (float)(1 - Math.Exp(-1.0 / (seconds * sampleRate)));
    }

    public RadioStrength Strength
    {
        get => _strength;
        set { _strength = value; Apply(RadioTuning.FromStrength(value)); }
    }

    /// <summary>
    /// Takes any tuning (a preset or the DJ's own values from the advanced panel). Values are clamped to what the
    /// processor can do something sensible with; an unreadable value (a hand-edited settings file) falls back to the
    /// Normal preset's. May be called from the UI thread while audio runs.
    /// </summary>
    public void Apply(RadioTuning t)
    {
        static float San(float v, float lo, float hi, float fallback)
            => float.IsFinite(v) ? Math.Clamp(v, lo, hi) : fallback;
        _agcTargetDb = San(t.AgcTargetDb, -30f, -6f, -18f);
        _bands[0].Configure(San(t.BassThresholdDb, -60f, 0f, -26f), San(t.BassRatio, 1f, 20f, 3f), San(t.BassGainDb, -24f, 24f, 8.5f));
        _bands[1].Configure(San(t.MidThresholdDb, -60f, 0f, -25f), San(t.MidRatio, 1f, 20f, 3f), San(t.MidGainDb, -24f, 24f, 8f));
        _bands[2].Configure(San(t.TrebleThresholdDb, -60f, 0f, -26f), San(t.TrebleRatio, 1f, 20f, 3f), San(t.TrebleGainDb, -24f, 24f, 9f));
    }

    public float AgcGainDb => _agcDb;

    public void Reset()
    {
        _ms = 0; _agcDb = 0;
        _left.Reset(); _right.Reset();
        foreach (var b in _bands) b.Reset();
    }

    public void Process(float[] buffer, int offset, int count)
    {
        float agcTarget = _agcTargetDb;
        for (int i = 0; i + 1 < count; i += 2)
        {
            float l = buffer[offset + i], r = buffer[offset + i + 1];
            if (!float.IsFinite(l)) l = 0;
            if (!float.IsFinite(r)) r = 0;

            // ---- AGC: follow the average level and steer the gain towards the target
            if (AgcEnabled)
            {
                _ms += ((l * l + r * r) * 0.5f - _ms) * _msCoef;
                float rmsDb = 10f * MathF.Log10(_ms + 1e-12f);
                if (rmsDb > AgcSilenceDb)
                {
                    float wantDb = Math.Clamp(agcTarget - rmsDb, -AgcMaxCutDb, AgcMaxBoostDb);
                    _agcDb += (wantDb - _agcDb) * (wantDb > _agcDb ? _agcUp : _agcDown);
                }
                float agc = MathF.Pow(10f, _agcDb / 20f);
                l *= agc; r *= agc;
            }

            // ---- three bands, each with its own stereo-linked compressor
            _left.Split(l, out float lLow, out float lMid, out float lHigh);
            _right.Split(r, out float rLow, out float rMid, out float rHigh);
            if (CompressorEnabled)
            {
                float g0 = _bands[0].Gain(MathF.Max(MathF.Abs(lLow), MathF.Abs(rLow)));
                float g1 = _bands[1].Gain(MathF.Max(MathF.Abs(lMid), MathF.Abs(rMid)));
                float g2 = _bands[2].Gain(MathF.Max(MathF.Abs(lHigh), MathF.Abs(rHigh)));
                buffer[offset + i] = lLow * g0 + lMid * g1 + lHigh * g2;
                buffer[offset + i + 1] = rLow * g0 + rMid * g1 + rHigh * g2;
            }
            else
            {
                buffer[offset + i] = lLow + lMid + lHigh;
                buffer[offset + i + 1] = rLow + rMid + rHigh;
            }
        }
    }

    // ------------------------------------------------------------------ pieces

    /// <summary>One compressor band: peak detector, soft-knee gain computer, make-up gain.</summary>
    private sealed class Band
    {
        private readonly float _attack, _release;
        private float _env, _threshold, _ratio, _makeupDb;

        public Band(float attack, float release) { _attack = attack; _release = release; }

        public void Configure(float thresholdDb, float ratio, float makeupDb)
        { _threshold = thresholdDb; _ratio = ratio; _makeupDb = makeupDb; }

        public void Reset() => _env = 0;

        /// <summary>Linear gain (including make-up) for the band given its current peak level.</summary>
        public float Gain(float level)
        {
            _env += (level - _env) * (level > _env ? _attack : _release);
            float over = 20f * MathF.Log10(_env + 1e-9f) - _threshold;
            float reductionDb;
            if (over <= -KneeDb / 2) reductionDb = 0f;
            else if (over >= KneeDb / 2) reductionDb = (1f / _ratio - 1f) * over;
            else { float x = over + KneeDb / 2; reductionDb = (1f / _ratio - 1f) * x * x / (2f * KneeDb); }
            return MathF.Pow(10f, (reductionDb + _makeupDb) / 20f);
        }
    }

    internal sealed class Biquad
    {
        private readonly float _b0, _b1, _b2, _a1, _a2;
        private float _z1, _z2;
        public Biquad(float b0, float b1, float b2, float a1, float a2) { _b0 = b0; _b1 = b1; _b2 = b2; _a1 = a1; _a2 = a2; }
        public float Process(float x)
        {
            float y = _b0 * x + _z1;
            // + d - d flushes a tail below ~1e-25 to zero, as MasterEq does (review 25 nov, 2.6): in silence after
            // music the state decays into subnormal floats and can stay there, .NET does no flush-to-zero, and every
            // operation on them is many times slower - 24 of these filters run per frame, on the old PCs this targets
            const float d = 1e-18f;
            _z1 = (_b1 * x - _a1 * y + _z2 + d) - d;
            _z2 = (_b2 * x - _a2 * y + d) - d;
            return y;
        }
        public void Reset() { _z1 = _z2 = 0; }

        /// <summary>2nd-order Butterworth; two in a row make a Linkwitz-Riley 4th-order filter (low + high add up flat).</summary>
        public static Biquad Butterworth(float fc, int fs, bool lowPass)
        {
            float k = MathF.Tan(MathF.PI * fc / fs), q = 0.70710678f, n = 1 + k / q + k * k;
            float a1 = 2 * (k * k - 1) / n, a2 = (1 - k / q + k * k) / n;
            return lowPass ? new Biquad(k * k / n, 2 * k * k / n, k * k / n, a1, a2)
                           : new Biquad(1 / n, -2 / n, 1 / n, a1, a2);
        }
    }

    /// <summary>Splits one channel into bass / mid / treble; the three add up to the (phase-shifted) original.</summary>
    private sealed class Splitter
    {
        private readonly Biquad[] _f;
        public Splitter(int fs)
        {
            _f = new[]
            {
                Biquad.Butterworth(LowCross, fs, true),  Biquad.Butterworth(LowCross, fs, true),     // 0,1  low of crossover 1
                Biquad.Butterworth(LowCross, fs, false), Biquad.Butterworth(LowCross, fs, false),    // 2,3  rest of crossover 1
                Biquad.Butterworth(HighCross, fs, true), Biquad.Butterworth(HighCross, fs, true),    // 4,5  mid
                Biquad.Butterworth(HighCross, fs, false), Biquad.Butterworth(HighCross, fs, false),  // 6,7  treble
                Biquad.Butterworth(HighCross, fs, true), Biquad.Butterworth(HighCross, fs, true),    // 8,9  bass, matched in phase ...
                Biquad.Butterworth(HighCross, fs, false), Biquad.Butterworth(HighCross, fs, false),  // 10,11 ... to crossover 2 (all-pass)
            };
        }
        public void Reset() { foreach (var f in _f) f.Reset(); }

        public void Split(float x, out float low, out float mid, out float high)
        {
            float lo = _f[1].Process(_f[0].Process(x));
            float rest = _f[3].Process(_f[2].Process(x));
            mid = _f[5].Process(_f[4].Process(rest));
            high = _f[7].Process(_f[6].Process(rest));
            low = _f[9].Process(_f[8].Process(lo)) + _f[11].Process(_f[10].Process(lo));
        }
    }
}
