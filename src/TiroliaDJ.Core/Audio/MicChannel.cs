using NAudio.Wave;

namespace TiroliaDJ.Core.Audio;

public enum MicRoute { Stream = 0, Speakers = 1, Cue = 2 }

/// <summary>What the DJ can set for the microphone. Saved with the settings; values are clamped when applied.</summary>
public sealed class MicSettings
{
    /// <summary>Capture device by name; empty = the system default input.</summary>
    public string Device { get; set; } = "";
    /// <summary>Microphone level: -30 .. +20 dB.</summary>
    public float InputGainDb { get; set; } = 0;
    /// <summary>Cuts rumble and plosives below about 80 Hz.</summary>
    public bool LowCut { get; set; } = true;
    /// <summary>Below this level the microphone counts as silent (noise gate / voice detection), -80 .. -20 dB.</summary>
    public float GateDb { get; set; } = -50;
    /// <summary>Music goes down automatically while the DJ talks.</summary>
    public bool AutoDuck { get; set; } = true;
    /// <summary>How far the music goes down while talking: 0 .. 40 dB.</summary>
    public float DuckDb { get; set; } = 12;
    /// <summary>The music stays down this long after the voice stops (so short pauses do not make it pump).</summary>
    public int DuckHoldMs { get; set; } = 600;
    /// <summary>... and then comes back over this time.</summary>
    public int DuckReleaseMs { get; set; } = 800;
    /// <summary>Where the microphone is heard. Default: only in the stream (an open microphone next to speakers feeds back).</summary>
    public bool ToStream { get; set; } = true;
    public bool ToSpeakers { get; set; } = false;
    /// <summary>The music in the speakers also goes down while the DJ talks, even when the microphone itself is not heard there.</summary>
    public bool DuckSpeakers { get; set; } = true;
    /// <summary>The DJ's headphones (cue output).</summary>
    public bool ToCue { get; set; } = false;
}

/// <summary>
/// The DJ's microphone: voice processing (level, low cut, noise gate, gentle compressor) on the capture thread, and a
/// shared buffer that each destination (stream, speakers, headphones) reads from on its own audio thread. While the
/// DJ talks the music is turned down automatically ("ducking"). Everything is click-free: fades instead of switches.
/// </summary>
public sealed class MicChannel
{
    private const int Fs = 44100;
    private const int RingSize = 1 << 17, Mask = RingSize - 1;           // about 3 s of mono audio

    // How far each destination reads behind the microphone. The microphone delivers 20 ms at a time and
    // an output asks for a whole block at once (75 ms for WaveOutEvent with DesiredLatency 150). At the start of a read
    // the reserve must therefore hold that block, plus one microphone chunk that may not have arrived yet, plus room
    // for a late driver or a busy PC: about 155 ms in the app. The old 62 ms ran right at the writer's heels, so every
    // late chunk and a microphone clock that ran a little slow became a gap of silence in the voice.
    private const int CaptureChunk = Fs * MicCapture.ChunkMilliseconds / 1000;
    private const int Margin = Fs * 60 / 1000;                            // 60 ms for late deliveries
    private const int MaxLatency = Fs / 2;                                // further behind than 0.5 s: jump to recent audio

    // Clock drift: the microphone and the sound card each count time with their own crystal, and they never agree
    // exactly (0.01-0.1 % is normal for a USB microphone). Left alone the reserve slowly drains (gaps) or fills up
    // (ever more delay, then a jump). So each destination reads a tiny bit faster or slower, steered by the average
    // reserve. At most 0.5 %: far below what an ear notices in a voice.
    private const double DriftGain = 0.02, MaxDrift = 0.005, ReserveAverageSeconds = 1.5;
    private const float RestartFadeStep = 1f / (0.005f * Fs);             // 5 ms fade-in after a gap or a jump
    private const double EdgeFade = Fs * 0.005;                           // ... and 5 ms fade-out just before running dry

    private readonly float[] _ring = new float[RingSize];
    private long _write;

    private MicSettings _s = new();
    private volatile bool _toggle, _ptt;

    // settings, resolved to numbers
    private float _gain = 1f, _gateLin = 0.003f, _duckLin = 0.25f;
    private float _duckAttackStep, _duckReleaseStep;
    private int _holdSamples = Fs / 2;
    private bool _lowCut = true, _autoDuck = true;
    private volatile bool _toStream = true, _toSpeakers, _toCue, _duckSpeakers = true;

    // voice chain state (capture thread only)
    private double _hpX1, _hpX2, _hpY1, _hpY2;
    private float _gateEnv, _gateGain = 1f, _compEnv;
    private int _gateHold, _voiceHold;
    private volatile bool _talking;
    private volatile float _level;

    private readonly Path[] _paths = { new(), new(), new() };

    private sealed class Path
    {
        public double Pos;                 // read position in the ring; fractional because drift correction changes the speed
        public double Step = 1;            // microphone samples per output sample: 1, or a hair faster/slower
        public double ReserveAvg;          // average distance to the writer at the start of a read, in samples
        public double LastReserve;
        public bool Init, Waiting;         // Waiting: gathering the full reserve (again) before reading on
        public bool RanEmpty;              // ... because it ran empty, not because the microphone just started
        public int MaxBlock;               // the largest block this destination asked for (samples per channel)
        public int Gaps, Jumps;
        public float MicGain, Duck = 1f, Fade = 1f;
    }

    /// <summary>
    /// A destination where the voice is heard ran out of microphone audio (a gap in the voice), or fell so far behind
    /// that it jumped ahead. Raised on the audio thread, once per occurrence, at the moment it happens; the text is
    /// meant for the log.
    /// </summary>
    public event Action<string>? Glitch;

    /// <summary>For tests: what happened to one destination so far, and its reserve at the start of the last read.</summary>
    internal (int Gaps, int Jumps, double ReserveMs, double TargetMs) Stats(MicRoute route)
    {
        var p = _paths[(int)route];
        return (p.Gaps, p.Jumps, p.LastReserve * 1000 / Fs, Target(p) * 1000.0 / Fs);
    }

    private static int Target(Path p) => Math.Min(p.MaxBlock + CaptureChunk + Margin, MaxLatency / 2);


    public MicChannel() => ApplySettings();

    // ------------------------------------------------------------ control

    public MicSettings Settings { get => _s; set { _s = value ?? new MicSettings(); ApplySettings(); } }

    /// <summary>Call after changing a property of <see cref="Settings"/>.</summary>
    public void ApplySettings()
    {
        var s = _s;
        _gain = (float)Math.Pow(10, Math.Clamp(s.InputGainDb, -30f, 20f) / 20.0);
        _gateLin = (float)Math.Pow(10, Math.Clamp(s.GateDb, -80f, -20f) / 20.0);
        float duckDb = Math.Clamp(s.DuckDb, 0f, 40f);
        _duckLin = (float)Math.Pow(10, -duckDb / 20.0);
        float depth = 1f - _duckLin;
        _duckAttackStep = depth / (0.08f * Fs);                                   // down in about 80 ms
        _duckReleaseStep = depth / (Math.Clamp(s.DuckReleaseMs, 50, 5000) / 1000f * Fs);
        _holdSamples = Math.Clamp(s.DuckHoldMs, 0, 5000) * Fs / 1000;
        _lowCut = s.LowCut; _autoDuck = s.AutoDuck;
        _toStream = s.ToStream; _toSpeakers = s.ToSpeakers; _toCue = s.ToCue; _duckSpeakers = s.DuckSpeakers;
    }

    /// <summary>The on/off button.</summary>
    public bool Toggle { get => _toggle; set => _toggle = value; }
    /// <summary>The hold-to-talk key.</summary>
    public void SetPushToTalk(bool down) => _ptt = down;
    /// <summary>The microphone is live: switched on, or the talk key is held down.</summary>
    public bool OnAir => _toggle || _ptt;
    /// <summary>A voice is being picked up right now (and the microphone is live).</summary>
    public bool Talking => IsTalking;

    // When the capture stops (microphone unplugged) Feed is no longer called and the last "talking" would stick,
    // keeping the music turned down for good. Voice information older than half a second therefore counts as silence.
    private long _lastFeed;
    internal Func<long> Clock { get; set; } = () => Environment.TickCount64;
    private bool Fresh => Clock() - Volatile.Read(ref _lastFeed) < 500;
    private bool IsTalking => _talking && Fresh;

    /// <summary>Recording (re)starts: count from now when watching for a microphone that delivers nothing.</summary>
    public void CaptureStarted() => Volatile.Write(ref _lastFeed, Clock());

    /// <summary>How long ago the microphone last delivered audio (a capture that silently stopped keeps growing this).</summary>
    public long MillisecondsSinceFeed => Clock() - Volatile.Read(ref _lastFeed);

    /// <summary>The capture stopped: forget the voice, so ducking ends and the meter drops.</summary>
    public void CaptureStopped() { _talking = false; _level = 0f; Volatile.Write(ref _lastFeed, 0); }
    /// <summary>Microphone level for the meter, 0 .. 1 (peak, falls back slowly).</summary>
    public float Level => Fresh ? _level : 0f;

    private bool Enabled(MicRoute r) => r switch { MicRoute.Stream => _toStream, MicRoute.Speakers => _toSpeakers, _ => _toCue };

    /// <summary>Where the music is turned down while the DJ talks: in the stream, and in the speakers when that option is on. Never in the headphones.</summary>
    private bool DuckEnabled(MicRoute r) => r switch { MicRoute.Stream => _toStream, MicRoute.Speakers => _toSpeakers || _duckSpeakers, _ => false };

    // ------------------------------------------------------------ capture side

    /// <summary>Feeds raw microphone samples (mono, 44.1 kHz, float). Called from the capture thread.</summary>
    public void Feed(float[] samples, int count)
    {
        float peak = 0;
        long w = _write;
        bool onAir = OnAir;
        for (int i = 0; i < count; i++)
        {
            float x = samples[i];
            if (!float.IsFinite(x)) x = 0;
            x *= _gain;
            if (_lowCut) x = HighPass(x);
            float ax = Math.Abs(x);
            if (ax > peak) peak = ax;

            // ---- noise gate (also the "is someone talking" detector)
            _gateEnv = ax > _gateEnv ? ax : _gateEnv * 0.9995f;
            bool above = _gateEnv > _gateLin;
            if (above) { _gateHold = Fs / 4; _voiceHold = _holdSamples; }
            else { if (_gateHold > 0) _gateHold--; if (_voiceHold > 0) _voiceHold--; }
            float gateTarget = (above || _gateHold > 0) ? 1f : 0.06f;             // about -24 dB, not fully shut
            _gateGain += (gateTarget - _gateGain) * (gateTarget > _gateGain ? 0.01f : 0.0006f);
            x *= _gateGain;

            // ---- gentle compressor for speech: threshold -20 dB, ratio 3:1, make-up +4 dB
            float level = Math.Abs(x);
            _compEnv += (level - _compEnv) * (level > _compEnv ? 0.005f : 0.0004f);
            float over = 20f * MathF.Log10(_compEnv + 1e-9f) + 20f;
            float comp = over > 0 ? (1f / 3f - 1f) * over : 0f;
            x *= MathF.Pow(10f, (comp + 4f) / 20f);

            _ring[w & Mask] = Math.Clamp(x, -0.98f, 0.98f);
            w++;
        }
        Volatile.Write(ref _write, w);

        float decayed = _level * 0.92f;
        _level = Math.Min(1f, Math.Max(peak, decayed));
        _talking = onAir && _voiceHold > 0;
        Volatile.Write(ref _lastFeed, Clock());
    }

    // 2nd-order Butterworth high-pass at 80 Hz
    private static readonly double HpK = Math.Tan(Math.PI * 80.0 / Fs);
    private static readonly double HpN = 1 + HpK / 0.7071 + HpK * HpK;
    private static readonly double HpB0 = 1 / HpN, HpB1 = -2 / HpN, HpB2 = 1 / HpN;
    private static readonly double HpA1 = 2 * (HpK * HpK - 1) / HpN, HpA2 = (1 - HpK / 0.7071 + HpK * HpK) / HpN;

    private float HighPass(float x)
    {
        double y = HpB0 * x + HpB1 * _hpX1 + HpB2 * _hpX2 - HpA1 * _hpY1 - HpA2 * _hpY2;
        _hpX2 = _hpX1; _hpX1 = x; _hpY2 = _hpY1; _hpY1 = y;
        return (float)y;
    }

    // ------------------------------------------------------------ playback side

    /// <summary>Soft limiting for sums of music and voice: transparent below 0.9, never above 1.0, no delay.</summary>
    public static float SoftClip(float x)
    {
        float a = Math.Abs(x);
        if (a <= 0.9f) return x;
        float y = 0.9f + 0.1f * MathF.Tanh((a - 0.9f) / 0.1f);
        return x < 0 ? -y : y;
    }

    /// <summary>
    /// True while the destination still has something to do (microphone live, or fades not finished). When false the
    /// caller can use its buffer as it is and just call <see cref="Skip"/>.
    /// </summary>
    public bool NeedsMix(MicRoute route)
    {
        var p = _paths[(int)route];
        bool wantMic = OnAir && Enabled(route);
        return wantMic || p.MicGain > 0f || p.Duck < 1f || (_autoDuck && IsTalking && DuckEnabled(route));
    }

    /// <summary>The destination did not mix this time: forget its read position so it restarts at a fresh point.</summary>
    public void Skip(MicRoute route) => _paths[(int)route].Init = false;

    /// <summary>
    /// Mixes the microphone into an interleaved stereo float buffer for one destination, turning the music in that
    /// buffer down while the DJ talks (not for the headphones). <paramref name="count"/> is the number of samples.
    /// <para>
    /// A playing jingle comes along (<paramref name="jingle"/>, the same layout from index 0, with its own ducking per
    /// frame in <paramref name="jingleDuck"/>): the music takes the DEEPER of the two duckings, never both on top of each
    /// other, and the jingle itself is not turned down by the voice.
    /// </para>
    /// </summary>
    public void Mix(MicRoute route, float[] buffer, int offset, int count, float[]? jingle = null, float[]? jingleDuck = null)
    {
        var p = _paths[(int)route];
        int frames = count / 2;
        if (frames > p.MaxBlock) p.MaxBlock = frames;
        int target = Target(p);
        long write = Volatile.Read(ref _write);

        bool enabled = Enabled(route);
        float micTarget = OnAir && enabled ? 1f : 0f;
        // Only where the voice can be heard do gaps and jumps count (and reach the log). A destination that is mixed
        // only to turn the music down (by default: the speakers) still keeps its place, but its gaps are inaudible.
        bool voiced = micTarget > 0f || p.MicGain > 0f;

        if (!p.Init || p.Pos > write) Restart(p, write, target, Fresh);
        else if (write - p.Pos > MaxLatency)
        {
            Restart(p, write, target, Fresh);                                   // old speech is worse than a jump
            if (voiced) { p.Jumps++; Glitch?.Invoke(JumpText[(int)route]); }
        }
        else if (p.Waiting && write - p.Pos >= target)
        {
            // The reserve is back: read on, fading in. After a gap, keep what arrived meanwhile (no speech is lost; the
            // drift correction takes the bit of extra delay away again). Right after the microphone started there is
            // nothing to keep: begin exactly the reserve behind.
            p.Waiting = false;
            if (p.RanEmpty) p.RanEmpty = false;
            else p.Pos = write - target;
            p.ReserveAvg = write - p.Pos;
        }

        double reserve = write - p.Pos;
        p.LastReserve = reserve;
        if (!p.Waiting)
        {
            // drift correction: read a hair faster when the reserve is above target on average, slower when below
            p.ReserveAvg += (reserve - p.ReserveAvg) * (1 - Math.Exp(-frames / (ReserveAverageSeconds * Fs)));
            p.Step = 1 + Math.Clamp(DriftGain * (p.ReserveAvg - target) / target, -MaxDrift, MaxDrift);
        }

        float duckTarget = _autoDuck && IsTalking && DuckEnabled(route) ? _duckLin : 1f;
        const float micStep = 1f / (0.01f * Fs);                            // 10 ms fade for the microphone itself

        for (int i = 0; i + 1 < count; i += 2)
        {
            float m = 0;
            if (!p.Waiting)
            {
                long k = (long)p.Pos;
                if (k + 2 < write)
                {
                    // Within the last 5 ms before the newest microphone audio the voice fades out, so running dry
                    // ends softly instead of with a click. Normally the reader never comes that close.
                    double left = write - 3 - p.Pos;
                    float edge = left < EdgeFade ? (float)(left / EdgeFade) : 1f;
                    m = Sample(k, (float)(p.Pos - k)) * p.Fade * edge;
                    p.Pos += p.Step;
                    if (p.Fade < 1f) p.Fade = Math.Min(1f, p.Fade + RestartFadeStep);
                }
                else
                {
                    // Ran empty: the microphone delivered late, or stopped. Wait until the whole reserve is back: one
                    // gap, instead of running at the writer's heels with a little gap in every block from now on.
                    p.Waiting = true; p.RanEmpty = true; p.Fade = 0f;
                    if (voiced) { p.Gaps++; Glitch?.Invoke(GapText[(int)route]); }
                }
            }

            if (p.MicGain < micTarget) p.MicGain = Math.Min(micTarget, p.MicGain + micStep);
            else if (p.MicGain > micTarget) p.MicGain = Math.Max(micTarget, p.MicGain - micStep);

            p.Duck = Ducking.Step(p.Duck, duckTarget, _duckAttackStep, _duckReleaseStep);

            float v = m * p.MicGain;
            float duck = jingleDuck != null ? Math.Min(p.Duck, jingleDuck[i >> 1]) : p.Duck;
            float jl = 0f, jr = 0f;
            if (jingle != null) { jl = jingle[i]; jr = jingle[i + 1]; }
            buffer[offset + i] = SoftClip(buffer[offset + i] * duck + v + jl);
            buffer[offset + i + 1] = SoftClip(buffer[offset + i + 1] * duck + v + jr);
        }
    }

    /// <summary>
    /// Starts reading the full reserve behind the writer. Waits for it when the microphone has not delivered that much
    /// yet, or when it is not delivering at all: what is in the ring could then be from hours ago.
    /// </summary>
    private static void Restart(Path p, long write, int target, bool delivering)
    {
        p.Init = true; p.Step = 1; p.ReserveAvg = target; p.Fade = 0f; p.RanEmpty = false;
        p.Waiting = write < target || !delivering;
        p.Pos = !delivering ? write : p.Waiting ? 0 : write - target;
    }

    /// <summary>
    /// The microphone signal at a fractional position. Drift correction reads at a speed just off 1, so positions
    /// fall between samples; a 4-point cubic curve (Catmull-Rom) keeps the voice clear where a straight line between
    /// two samples would dull it slightly, on and off.
    /// </summary>
    private float Sample(long k, float t)
    {
        float x0 = _ring[k & Mask];
        if (t == 0f) return x0;
        float xm = _ring[(k - 1) & Mask], x1 = _ring[(k + 1) & Mask], x2 = _ring[(k + 2) & Mask];
        return x0 + 0.5f * t * (x1 - xm + t * (2f * xm - 5f * x0 + 4f * x1 - x2 + t * (3f * (x0 - x1) + x2 - xm)));
    }

    private static readonly string[] GapText = Enum.GetNames<MicRoute>()
        .Select(r => $"Microphone ({r}): ran out of microphone audio (late or stopped); short gap in the voice").ToArray();
    private static readonly string[] JumpText = Enum.GetNames<MicRoute>()
        .Select(r => $"Microphone ({r}): fell more than half a second behind the microphone and jumped ahead").ToArray();

    /// <summary>Microphone-only audio for the headphones (cue) output.</summary>
    public ISampleProvider CueSource => _cueSource ??= new CueProvider(this);
    private CueProvider? _cueSource;

    private sealed class CueProvider : ISampleProvider
    {
        private readonly MicChannel _mic;
        public CueProvider(MicChannel mic) => _mic = mic;
        public NAudio.Wave.WaveFormat WaveFormat => TrackReader.MasterFormat;
        public int Read(float[] buffer, int offset, int count)
        {
            AudioBuf.Clear(buffer, offset, count);
            if (_mic.NeedsMix(MicRoute.Cue)) _mic.Mix(MicRoute.Cue, buffer, offset, count);
            else _mic.Skip(MicRoute.Cue);
            return count;
        }
    }
}
