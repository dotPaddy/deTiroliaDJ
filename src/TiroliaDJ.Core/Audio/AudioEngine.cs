using System.Runtime.InteropServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using TiroliaDJ.Core.Audio.Pulse;

namespace TiroliaDJ.Core.Audio;

/// <summary>Taps the master bus so the encoder can receive exactly what goes to air.</summary>
internal sealed class TapSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    public event Action<float[], int, int>? Samples;
    public float MasterVolume = 1f;
    public volatile LevelingMode Mode = LevelingMode.Normalize;
    public readonly RadioProcessor Radio = new();
    public readonly MasterEq Eq = new();
    private readonly Limiter _limiter = new();
    private LevelingMode _lastMode = LevelingMode.Normalize;
    private bool _limiterOn = true, _started;
    private int _blendLeft;                                    // stereo frames left of the dry<->limited crossfade
    private float[] _dry = Array.Empty<float>();
    private const int BlendFrames = 256;                       // ~6 ms: masks the limiter's 64-frame delay stepping in or out
    public volatile float PeakL, PeakR;

    private readonly MicChannel? _mic;
    private float[] _streamScratch = new float[8192];

    // The jingles: mixed in after the music's own chain (master volume, EQ, levelling, limiter) and next to the
    // microphone, so the music can be ducked under them and the voice never ducks the jingle. Pre-sized buffers:
    // a sound card asks for 75 ms (6615 samples), so they never grow on the audio thread.
    private readonly JinglePlayer? _jingles;
    private float[] _jingleBuf = new float[16384], _jingleDuck = new float[8192];

    public TapSampleProvider(ISampleProvider source, MicChannel? mic = null, JinglePlayer? jingles = null) { _source = source; _mic = mic; _jingles = jingles; }
    public WaveFormat WaveFormat => _source.WaveFormat;

    /// <summary>Notices an output that stops reading (fed on every read).</summary>
    public readonly OutputWatchdog Watchdog = new();
    /// <summary>Something inside the chain threw; the output got silence for that block instead of stopping for good.</summary>
    public event Action<Exception>? Failed;
    private long? _failedReportedAt;

    public int Read(float[] buffer, int offset, int count)
    {
        long started = Environment.TickCount64;
        Watchdog.ReadStarted(started);
        float[] streamBuf = buffer; int streamOff = offset; int n = count;
        try { n = ReadCore(buffer, offset, count, out streamBuf, out streamOff); }
        catch (Exception ex)
        {
            // An exception here would end NAudio's playback loop: no speakers and no stream until a restart.
            // Silence for one block is far better; report it at most once a minute so it ends up in the log.
            for (int i = 0; i < count; i++) buffer[offset + i] = 0f;
            streamBuf = buffer; streamOff = offset; n = count;
            ReportFailure(ex);
        }
        long finished = Environment.TickCount64;
        Watchdog.ReadFinished(finished);
        if (finished - started > 1000) SlowRead?.Invoke(finished - started);
        // the stream gets every block (silence too, so listeners stay connected); its errors never reach the speakers
        try { Samples?.Invoke(streamBuf, streamOff, n); } catch (Exception ex) { ReportFailure(ex); }
        return n;
    }

    private void ReportFailure(Exception ex)
    {
        long now = Environment.TickCount64;
        if (_failedReportedAt is not { } last || now - last > 60_000) { _failedReportedAt = now; try { Failed?.Invoke(ex); } catch { } }   // once a minute at most
    }

    /// <summary>A single read took this many milliseconds (a slow disk or network share).</summary>
    public event Action<long>? SlowRead;

    private int ReadCore(float[] buffer, int offset, int count, out float[] streamBuf, out int streamOff)
    {
        int n = _source.Read(buffer, offset, count);
        for (int i = 0; i < n; i++) buffer[offset + i] *= MasterVolume;

        // tone and volume levelling: what the speakers AND the stream receive
        Eq.Process(buffer, offset, n);
        var mode = Mode;
        if (mode != _lastMode) { Radio.Reset(); _limiter.Reset(); _lastMode = mode; }
        if (mode == LevelingMode.Realtime) Radio.Process(buffer, offset, n);
        // The limiter also protects crossfades of loud songs; with the levelling off it still guards an EQ boost,
        // which can push past full scale (below the ceiling it is transparent, so "off" keeps its meaning). It
        // delays the sound by its look-ahead, so switching it in or out MID-STREAM would click (a hole, then a
        // time jump): crossfade between the dry and the limited path instead, and keep feeding it while it leaves.
        bool limit = mode != LevelingMode.Off || Eq.Active;
        if (limit != _limiterOn)
        {
            if (limit) _limiter.Reset();                       // it was skipped for a while: its delay line is stale
            _limiterOn = limit;
            if (_started) _blendLeft = BlendFrames;            // the very first block has no sound to splice
        }
        _started = true;
        if (_blendLeft > 0)
        {
            if (_dry.Length < n) _dry = new float[n];
            AudioBuf.Copy(buffer, offset, _dry, 0, n);
            _limiter.Process(buffer, offset, n);
            int i = 0;
            for (; i + 1 < n && _blendLeft > 0; i += 2, _blendLeft--)
            {
                float w = 1f - (float)_blendLeft / BlendFrames;          // 0 -> 1 over the fade
                float wl = _limiterOn ? w : 1f - w;                      // weight of the limited path
                buffer[offset + i] = _dry[i] + (buffer[offset + i] - _dry[i]) * wl;
                buffer[offset + i + 1] = _dry[i + 1] + (buffer[offset + i + 1] - _dry[i + 1]) * wl;
            }
            if (!_limiterOn && i < n) AudioBuf.Copy(_dry, i, buffer, offset + i, n - i);   // fade finished: dry again
        }
        else if (_limiterOn) _limiter.Process(buffer, offset, n);

        // A jingle, if one plays: its sound and, per frame, how far the music goes down under it.
        bool jingle = false;
        if (_jingles != null)
        {
            if (_jingleBuf.Length < n) _jingleBuf = new float[n];
            if (_jingleDuck.Length < n / 2 + 1) _jingleDuck = new float[n / 2 + 1];
            jingle = _jingles.Render(_jingleBuf, _jingleDuck, n, MasterVolume);
        }
        float[]? jb = jingle ? _jingleBuf : null, jd = jingle ? _jingleDuck : null;

        // The microphone. What the SPEAKERS get and what the STREAM gets can differ: by default the DJ is only in the
        // stream (an open microphone next to the speakers would feed back), and the music is turned down only there.
        // A jingle is in both. Whenever the microphone touches either one, the stream gets its own copy of the music:
        // the voice meant for the speakers alone must never leak into the stream through a shared buffer.
        streamBuf = buffer; streamOff = offset;
        bool micStream = _mic?.NeedsMix(MicRoute.Stream) == true, micSpeakers = _mic?.NeedsMix(MicRoute.Speakers) == true;
        if (_mic != null && (micStream || micSpeakers))
        {
            if (_streamScratch.Length < n) _streamScratch = new float[n];
            AudioBuf.Copy(buffer, offset, _streamScratch, 0, n);                  // music as the speakers have it ... (never Array.Copy here: see AudioBuf)
            if (micStream) _mic.Mix(MicRoute.Stream, _streamScratch, 0, n, jb, jd);   // ... plus the voice (and the jingle) for the stream
            else { _mic.Skip(MicRoute.Stream); if (jingle) MixJingle(_streamScratch, 0, n); }
            if (micSpeakers) _mic.Mix(MicRoute.Speakers, buffer, offset, n, jb, jd);
            else { _mic.Skip(MicRoute.Speakers); if (jingle) MixJingle(buffer, offset, n); }
            streamBuf = _streamScratch; streamOff = 0;
        }
        else
        {
            _mic?.Skip(MicRoute.Stream); _mic?.Skip(MicRoute.Speakers);
            if (jingle) MixJingle(buffer, offset, n);                              // speakers and stream alike: one buffer
        }

        float pl = 0, pr = 0;
        for (int i = 0; i < n; i += 2)
        {
            pl = Math.Max(pl, Math.Abs(buffer[offset + i]));
            pr = Math.Max(pr, Math.Abs(buffer[offset + i + 1]));
        }
        PeakL = pl; PeakR = pr;
        return n;
    }

    /// <summary>The music, ducked under the jingle, plus the jingle; soft-limited like music plus voice.</summary>
    private void MixJingle(float[] buffer, int offset, int n)
    {
        var jb = _jingleBuf; var jd = _jingleDuck;
        for (int i = 0; i + 1 < n; i += 2)
        {
            float d = jd[i >> 1];
            buffer[offset + i] = MicChannel.SoftClip(buffer[offset + i] * d + jb[i]);
            buffer[offset + i + 1] = MicChannel.SoftClip(buffer[offset + i + 1] * d + jb[i + 1]);
        }
    }
}

public sealed class AudioEngine : IDisposable, IOutputControl
{
    private readonly MixingSampleProvider _mixer;
    private readonly TapSampleProvider _tap;
    private IWavePlayer? _mainOut, _cueOut;
    private OutputGate? _mainGate, _cueGate;
    private MicCapture? _micCapture;

    /// <summary>The DJ's microphone (voice chain, ducking and routing).</summary>
    public MicChannel Mic { get; } = new();
    /// <summary>The jingle board's player: straight into the mix (speakers and stream), never on a deck.</summary>
    public JinglePlayer Jingles { get; }
    private readonly Timer _timer;
    private readonly object _xfLock = new();

    public DeckPlayer DeckA { get; }
    public DeckPlayer DeckB { get; }
    /// <summary>Preview player; routed to the cue device only, never to air.</summary>
    public DeckPlayer Cue { get; }

    public double CrossfadeSeconds { get; set; } = 4;
    public bool AutoCrossfade { get; set; } = true;
    public bool AutoDj { get; set; }
    /// <summary>
    /// Supplies the next track for Auto DJ: the first usable queued song, otherwise a random one; null for nothing.
    /// The provider should not take the song out of its queue yet: <see cref="TrackPrepared"/> says when it really
    /// was loaded (a song on an unplugged USB stick fails to load and must stay queued). Called on a worker thread.
    /// </summary>
    public Func<Track?>? NextTrackProvider { get; set; }

    /// <summary>Auto DJ loaded this track into a deck. Raised on a worker thread.</summary>
    public event Action<DeckPlayer, Track>? TrackPrepared;

    public float MasterVolume { get => _tap.MasterVolume; set => _tap.MasterVolume = Math.Clamp(value, 0f, 1.5f); }
    public (float L, float R) MasterPeak => (_tap.PeakL, _tap.PeakR);
    public bool IsRunning => _mainDevice != null;

    /// <summary>
    /// What a sound card reads: the mix on its way to the speakers and the stream. The scenario tests run without sound
    /// devices (<c>TIROLIADJ_NOAUDIO</c>) and read this at real-time pace as a virtual sound card, so the decks' time
    /// runs and the stream gets audio. Nothing in the app uses it.
    /// </summary>
    internal ISampleProvider OnAirMixForScenarioTests => _tap;

    /// <summary>Interleaved stereo float samples at 44.1 kHz, delivered on the audio thread.</summary>
    public event Action<float[], int, int>? MasterSamples
    {
        add => _tap.Samples += value;
        remove => _tap.Samples -= value;
    }

    /// <summary>A track started playing on air (manual play, crossfade or Auto DJ).</summary>
    public event Action<DeckPlayer, Track>? TrackStarted;
    /// <summary>Raised on the timer thread; UI should marshal to its own thread.</summary>
    public event Action<string>? Error;

    /// <summary>
    /// An output stopped by itself (device unplugged, driver error, or no audio requested for 2 seconds).
    /// <c>true</c> = the speakers/on-air output (the stream depends on it), <c>false</c> = the headphones (cue).
    /// Raised on a worker thread; the caller decides how to reopen it.
    /// </summary>
    public event Action<bool, string>? OutputLost;

    /// <summary>The microphone stopped recording by itself (USB microphone unplugged). Raised on a worker thread.</summary>
    public event Action<string>? MicLost;

    /// <param name="readerFactory">Opens a track for playback; defaults to real files. Tests inject failing readers.</param>
    public AudioEngine(Func<string, ITrackReader>? readerFactory = null)
    {
        DeckA = new("Deck A", readerFactory); DeckB = new("Deck B", readerFactory); Cue = new("Cue", readerFactory);
        _mixer = new MixingSampleProvider(TrackReader.MasterFormat) { ReadFully = true };
        _mixer.AddMixerInput(DeckA);
        _mixer.AddMixerInput(DeckB);
        Jingles = new JinglePlayer(readerFactory) { GainFor = JingleGain, Measure = MeasureJingle };
        foreach (var v in Jingles.Voices)
        {
            v.Starved += OnDeckStarved;
            v.Failed += (d, ex) => ThreadPool.QueueUserWorkItem(_ => Log.Warn($"{d.Name}: the jingle stopped, its file could not be read: {ex.Message}"));
        }
        _tap = new TapSampleProvider(_mixer, Mic, Jingles);
        _tap.Failed += ex => ThreadPool.QueueUserWorkItem(_ =>
        {
            Log.Error("Audio chain failed; silence for one block", ex);      // not on the audio thread
            Error?.Invoke(ex.Message);
        });
        _tap.SlowRead += ms => ThreadPool.QueueUserWorkItem(_ => Log.Warn($"Reading audio took {ms} ms (slow disk or network share?)"));
        Mic.Glitch += text => ThreadPool.QueueUserWorkItem(_ => Log.Warn(text));
        DeckA.Ended += OnDeckFinished; DeckA.FadedOut += OnDeckFinished;
        DeckB.Ended += OnDeckFinished; DeckB.FadedOut += OnDeckFinished;
        DeckA.Failed += OnDeckFailed; DeckB.Failed += OnDeckFailed;
        DeckA.Starved += OnDeckStarved; DeckB.Starved += OnDeckStarved; Cue.Starved += OnDeckStarved;
        DeckA.TrackLoaded += OnTrackLoaded; DeckB.TrackLoaded += OnTrackLoaded;
        _timer = new Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
    }

    // ---------------------------------------------------------------- volume levelling

    private LevelingMode _leveling = LevelingMode.Normalize;

    /// <summary>Measures songs and supplies their playback gain (needed for <see cref="LevelingMode.Normalize"/>).</summary>
    public LoudnessNormalizer? Normalizer { get; set; }

    /// <summary>How hard the radio sound is pushed (used in Realtime mode).</summary>
    public RadioStrength RadioStrength
    {
        get => _radioStrength;
        set { _radioStrength = value; ApplyRadio(); }
    }
    private RadioStrength _radioStrength = RadioStrength.Normal;

    /// <summary>The DJ's own radio-sound values from the advanced panel; null = the chosen strength's preset.</summary>
    public RadioTuning? RadioTuning
    {
        get => _radioTuning;
        set { _radioTuning = value; ApplyRadio(); }
    }
    private RadioTuning? _radioTuning;

    private void ApplyRadio() => _tap.Radio.Apply(_radioTuning ?? RadioTuning.FromStrength(_radioStrength));

    /// <summary>Tone control on everything the listeners hear (speakers and stream, jingles too; the headphone preview stays clean).</summary>
    public void SetEq(EqSettings eq) { _tap.Eq.SetGains(eq.LowDb, eq.MidDb, eq.HighDb); Jingles.SetEq(eq); }

    /// <summary>
    /// A jingle is levelled like the music: its measured loudness gain, in both levelling modes - it does not pass the
    /// radio processor (which would pump on it and fight the ducking), so in "radio sound" it needs the gain too. Off
    /// means off. Null = not measured yet: the player then has it measured and glides to it.
    /// </summary>
    private float? JingleGain(Track t)
    {
        if (_leveling == LevelingMode.Off || Normalizer is not { } n) return 1f;
        return t.Lufs == null ? null : n.GainFor(t);
    }

    private void MeasureJingle(Track t, Action<float> ready)
    {
        if (_leveling != LevelingMode.Off) Normalizer?.Request(t, g => { if (_leveling != LevelingMode.Off) ready(g); });
    }

    public LevelingMode Leveling
    {
        get => _leveling;
        set { _leveling = value; _tap.Mode = value; foreach (var d in new[] { DeckA, DeckB }) OnTrackLoaded(d); }
    }

    /// <summary>
    /// A track was loaded: set its normalisation gain right away if its loudness is known; otherwise measure it in the
    /// background (Auto DJ preloads while the previous song plays, so it is usually ready long before it goes on air).
    /// </summary>
    private void OnTrackLoaded(DeckPlayer d)
    {
        d.SetNormalization(1f, immediate: true);
        if (_leveling != LevelingMode.Normalize || Normalizer == null || d.Track is not { } track) return;
        if (track.Lufs != null) { d.SetNormalization(Normalizer.GainFor(track), immediate: true); return; }
        Normalizer.Request(track, gain =>
        {
            if (ReferenceEquals(d.Track, track) && _leveling == LevelingMode.Normalize)
                d.SetNormalization(gain, immediate: d.State != DeckState.Playing);   // glide if it is already on air
        });
    }

    private static WaveOutCapabilities GetCaps(int i)
    {
        WaveInterop.waveOutGetDevCaps((IntPtr)i, out var caps, Marshal.SizeOf<WaveOutCapabilities>());
        return caps;
    }

    public static IReadOnlyList<string> ListOutputDevices()
    {
        if (OperatingSystem.IsLinux()) return PulseDevices.Outputs().Select(d => d.Description).ToList();
        var list = new List<string>();
        if (!OperatingSystem.IsWindows()) return list;
        for (int i = 0; i < WaveInterop.waveOutGetNumDevs(); i++) list.Add(GetCaps(i).ProductName);
        return list;
    }

    private static int FindDevice(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return -1; // WAVE_MAPPER (default device)
        for (int i = 0; i < WaveInterop.waveOutGetNumDevs(); i++)
        {
            // WinMM truncates product names to 31 chars
            var n = GetCaps(i).ProductName;
            if (name.StartsWith(n, StringComparison.OrdinalIgnoreCase) || n.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    // The device each output really runs on: null = closed, "" = the system's standard device, otherwise its name.
    // Names, not WinMM numbers: the numbers shift whenever any device appears or disappears (a monitor going to sleep).
    private volatile string? _mainDevice, _cueDevice;

    // Every swap of the output fields happens under this lock, with the identity re-checked inside: the UI thread
    // (Start/Stop), the outputs' own stopped-callbacks and the Linux device watcher all mutate them, and an unlocked
    // interleaving could null out a JUST-opened output - which would keep playing with no owner. Opening and closing
    // devices stays outside the lock; only the bookkeeping is in it.
    private readonly object _swapLock = new();

    /// <summary>
    /// Makes the output for this platform: WinMM on Windows, the sound server (PulseAudio/PipeWire) on Linux. Returns
    /// null when a NAMED device is not connected and <paramref name="fallbackToDefault"/> is false (the headphones
    /// rule). <c>Verify</c> re-checks the device after it was opened; only WinMM needs that (its numbers shift).
    /// </summary>
    private static (IWavePlayer Player, string Opened, Action? Verify)? CreatePlayer(string? device, bool fallbackToDefault, string streamName)
    {
        if (OperatingSystem.IsWindows())
        {
            int number = FindDevice(device);
            if (number < 0 && !fallbackToDefault && !string.IsNullOrWhiteSpace(device)) return null;
            string opened = number < 0 ? "" : GetCaps(number).ProductName;
            var player = new WaveOutEvent { DeviceNumber = number, DesiredLatency = 150 };
            return (player, opened, () => EnsureSameDevice(number, opened));
        }
        if (OperatingSystem.IsLinux())
        {
            var hit = PulseDevices.Find(PulseDevices.Outputs(), device);
            if (hit == null && !fallbackToDefault && !string.IsNullOrWhiteSpace(device)) return null;
            return (new PulseOut(hit?.Name, streamName), hit?.Description ?? "", null);
        }
        throw new PlatformNotSupportedException("Audio output is implemented for Windows and Linux.");
    }

    /// <summary>Opens the speaker/on-air output and the headphones output.</summary>
    public void Start(string? mainDevice, string? cueDevice)
    {
        StartMain(mainDevice);
        if (!StartCue(cueDevice)) Log.Warn($"Headphones device '{cueDevice}' is not connected; previewing waits for it");
    }

    /// <summary>
    /// Opens the speaker/on-air output on this device (a name that is not connected plays on the standard device). The
    /// new device is opened BEFORE the old one is closed: if it refuses, the running output simply carries on.
    /// </summary>
    public void StartMain(string? device)
    {
        var (player, opened, verify) = CreatePlayer(device, fallbackToDefault: true, "TiroliaDJ on air")!.Value;
        var gate = new OutputGate(_tap);
        player.PlaybackStopped += (_, e) => OnPlaybackStopped(player, isMain: true, e.Exception);
        try
        {
            player.Init(gate);                                          // the device is opened here
            verify?.Invoke();
        }
        catch { CloseQuietly(player, null, background: false); throw; }

        IWavePlayer? oldPlayer; OutputGate? oldGate;
        lock (_swapLock)
        {
            (oldPlayer, oldGate) = (_mainOut, _mainGate);
            _tap.Watchdog.Start(Environment.TickCount64);
            _mainOut = player; _mainGate = gate; _mainDevice = opened;
        }
        CloseQuietly(oldPlayer, oldGate, background: true);           // a hung driver must not block the caller
        player.Play();
        _timer.Change(100, 100);          // Auto DJ runs as soon as the on-air output does
    }

    /// <summary>
    /// Stored as the cue device when the DJ has no headphones at all (the default: most of our DJs never pre-listen).
    /// The whole preview side is then off: no cue output, and the preview buttons show as disabled.
    /// </summary>
    public const string NoDevice = "<geen>";

    /// <summary>The DJ chose "no headphones": previewing is off until a cue device is picked in the settings.</summary>
    public bool CueOff { get; private set; }

    /// <summary>
    /// (Re)opens only the headphones (cue) output; the on-air output and Auto DJ keep running. Returns false (and closes
    /// the headphones output) when a chosen device is not connected: the preview never falls back to the standard
    /// device, which is often the mixing desk. Throws when the device refuses to open; the running output then stays.
    /// </summary>
    public bool StartCue(string? device)
    {
        if (device == NoDevice)
        {
            IWavePlayer? off_p; OutputGate? off_g;
            lock (_swapLock)
            {
                (off_p, off_g) = (_cueOut, _cueGate);
                _cueOut = null; _cueGate = null; _cueDevice = null;
            }
            CueOff = true;
            CloseQuietly(off_p, off_g, background: true);
            StopCue();                                          // a running preview has nowhere to go any more
            return true;                                        // "no headphones" opened successfully: by staying closed
        }
        CueOff = false;
        var created = CreatePlayer(device, fallbackToDefault: false, "TiroliaDJ headphones");
        if (created == null)
        {
            IWavePlayer? p; OutputGate? g;
            lock (_swapLock)
            {
                (p, g) = (_cueOut, _cueGate);
                _cueOut = null; _cueGate = null; _cueDevice = null;
            }
            CloseQuietly(p, g, background: true);
            return false;
        }
        var (player, opened, verify) = created.Value;
        var gate = new OutputGate(new MixingSampleProvider(new[] { (ISampleProvider)Cue, Mic.CueSource }) { ReadFully = true });
        player.PlaybackStopped += (_, e) => OnPlaybackStopped(player, isMain: false, e.Exception);
        try
        {
            player.Init(gate);
            verify?.Invoke();
        }
        catch { CloseQuietly(player, null, background: false); throw; }

        IWavePlayer? oldPlayer; OutputGate? oldGate;
        lock (_swapLock)
        {
            (oldPlayer, oldGate) = (_cueOut, _cueGate);
            _cueOut = player; _cueGate = gate; _cueDevice = opened;
        }
        CloseQuietly(oldPlayer, oldGate, background: true);
        player.Play();
        return true;
    }

    public void Stop()
    {
        _timer.Change(Timeout.Infinite, Timeout.Infinite);
        _tap.Watchdog.Stop();
        // forget the outputs first: their PlaybackStopped then belongs to an output we closed on purpose
        IWavePlayer? main, cue; OutputGate? mainGate, cueGate;
        lock (_swapLock)
        {
            (main, mainGate, cue, cueGate) = (_mainOut, _mainGate, _cueOut, _cueGate);
            _mainOut = null; _cueOut = null; _mainGate = null; _cueGate = null;
            _mainDevice = _cueDevice = null;
        }
        CloseQuietly(main, mainGate, background: false);
        CloseQuietly(cue, cueGate, background: false);
    }

    /// <summary>WinMM numbers shift when a device comes or goes; if that happened while opening, we may hold the wrong one.</summary>
    private static void EnsureSameDevice(int number, string expected)
    {
        if (number >= 0 && GetCaps(number).ProductName != expected)
            throw new IOException("The list of sound devices changed while opening; trying again.");
    }

    /// <summary>Closes an output; never throws. In the background when it may hang in its driver.</summary>
    private static void CloseQuietly(IWavePlayer? player, OutputGate? gate, bool background)
    {
        gate?.Close();
        if (player == null) return;
        void Close()
        {
            try { player.Dispose(); }
            catch (Exception ex) { Log.Warn("Closing a sound output failed: " + ex.Message); }
        }
        if (background) ThreadPool.QueueUserWorkItem(_ => Close()); else Close();
    }

    /// <summary>NAudio ends its playback loop on a device error or an exception: unless we closed it ourselves, say so.</summary>
    private void OnPlaybackStopped(IWavePlayer player, bool isMain, Exception? ex)
    {
        lock (_swapLock)
        {
            if (!ReferenceEquals(player, isMain ? _mainOut : _cueOut)) return;  // closed or replaced on purpose
            if (isMain) { _mainDevice = null; _tap.Watchdog.Stop(); } else _cueDevice = null;
        }
        var reason = ex?.Message ?? "stopped";
        Log.Error($"{(isMain ? "Speaker" : "Headphones")} output stopped by itself: {reason}", ex);
        try { OutputLost?.Invoke(isMain, reason); } catch (Exception e) { Log.Error("OutputLost handler failed", e); }
    }

    /// <summary>True when an output device with this name is connected (an empty name: any output device exists).</summary>
    public static bool OutputDeviceAvailable(string? name)
    {
        if (OperatingSystem.IsLinux())
        {
            var outputs = PulseDevices.Outputs();
            return string.IsNullOrWhiteSpace(name) ? outputs.Count > 0 : PulseDevices.Find(outputs, name) != null;
        }
        if (!OperatingSystem.IsWindows()) return false;
        if (string.IsNullOrWhiteSpace(name)) return WaveInterop.waveOutGetNumDevs() > 0;
        return FindDevice(name) >= 0;
    }

    /// <summary>WinMM cuts names at 31 characters, so a saved name and a device name match when one starts with the other.</summary>
    public static bool SameDevice(string? wanted, string? opened)
    {
        if (opened == null) return false;
        if (string.IsNullOrWhiteSpace(wanted)) return opened.Length == 0;
        if (opened.Length == 0) return false;
        return wanted.StartsWith(opened, StringComparison.OrdinalIgnoreCase) || opened.StartsWith(wanted, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when the on-air output runs on this device. A chosen device that was missing when the output opened (so it
    /// plays on the standard device) does not count; "" means the standard device.
    /// </summary>
    public bool MainOpenOn(string? device) => SameDevice(device, _mainDevice);
    public bool CueOpenOn(string? device) =>
        device == NoDevice ? CueOff && _cueDevice == null       // "no headphones" is satisfied by a closed output
                           : SameDevice(device, _cueDevice);

    /// <summary>The on-air output is open (on whatever device).</summary>
    public bool MainIsOpen => _mainDevice != null;
    /// <summary>The headphones output is open (on whatever device).</summary>
    public bool CueIsOpen => _cueDevice != null;

    /// <summary>True when the microphone is recording from the device this name points to right now.</summary>
    public bool MicOpenOn(string? device) => _micCapture?.IsOpenOn(device) == true;

    // ---- IOutputControl (used by OutputRecovery)
    bool IOutputControl.MainOpenOn(string device) => MainOpenOn(device);
    bool IOutputControl.CueOpenOn(string device) => CueOpenOn(device);
    bool IOutputControl.Available(string device) => OutputDeviceAvailable(device);

    bool IOutputControl.TryStartMain(string device)
    {
        try { StartMain(device); return true; }
        catch (Exception ex)
        {
            Log.Warn($"Could not open the speaker output on '{(device == "" ? "the standard device" : device)}': {ex.Message}");
            return false;
        }
    }

    bool IOutputControl.TryStartCue(string device)
    {
        try { return StartCue(device); }
        catch (Exception ex)
        {
            Log.Warn($"Could not open the headphones output on '{(device == "" ? "the standard device" : device)}': {ex.Message}");
            return false;
        }
    }

    public DeckPlayer Other(DeckPlayer d) => ReferenceEquals(d, DeckA) ? DeckB : DeckA;
    /// <summary>Starts recording from the chosen microphone (empty = default input). Throws if the device cannot be opened.</summary>
    public void StartMic(string? device)
    {
        if (_micCapture == null)
        {
            _micCapture = new MicCapture(Mic);
            _micCapture.Failed += reason =>
            {
                Mic.CaptureStopped();                    // no voice any more: the music must not stay turned down
                Log.Warn("Microphone stopped by itself: " + reason);
                try { MicLost?.Invoke(reason); } catch (Exception e) { Log.Error("MicLost handler failed", e); }
            };
        }
        _micCapture.Start(device);
    }

    public void StopMic() => _micCapture?.Stop();

    public bool MicRunning => _micCapture?.IsRunning == true;

    public DeckPlayer? PlayingDeck => DeckA.State == DeckState.Playing ? DeckA : DeckB.State == DeckState.Playing ? DeckB : null;

    /// <summary>
    /// The deck whose song is "now playing": the one that plays, and during a crossfade the one coming in (the other one
    /// is on its way out). <see cref="PlayingDeck"/> prefers deck A whatever its part, so a stream that went live during
    /// a crossfade from A to B gave the website the song that was leaving (review 25 nov, 2.5).
    /// </summary>
    public DeckPlayer? OnAirDeck
    {
        get
        {
            bool a = DeckA.State == DeckState.Playing, b = DeckB.State == DeckState.Playing;
            if (a && b) return DeckA.IsFadingOut ? DeckB : DeckA;
            return a ? DeckA : b ? DeckB : null;
        }
    }

    public void PlayDeck(DeckPlayer d)
    {
        _autoHold = false;                       // the DJ started something: Auto DJ may carry on from here
        bool already = d.State == DeckState.Playing;
        d.Play();
        // Play on a deck that already plays starts no new song: no second line in the history, no new title (review 2.5)
        if (!already && d.Track != null) TrackStarted?.Invoke(d, d.Track);
    }

    /// <summary>
    /// The show begins (USER 25 nov: "Stream starten" also starts the music). Nothing happens while a deck plays.
    /// Otherwise the deck that holds a song starts, deck A before deck B: a loaded song from its beginning, a paused
    /// one where it stood. With no song in a deck Auto DJ is let go, so it starts the first song it gets ready.
    /// Returns the deck that started, or null.
    /// </summary>
    public DeckPlayer? StartTheShow()
    {
        if (PlayingDeck != null) return null;
        var deck = new[] { DeckA, DeckB }.FirstOrDefault(d => d.Track != null && d.State is DeckState.Ready or DeckState.Paused);
        if (deck == null) { _autoHold = false; return null; }
        if (deck.State == DeckState.Paused) UserResume(deck); else PlayDeck(deck);
        return deck;
    }

    // ---------------------------------------------------------------- the DJ takes control

    private volatile bool _autoHold;

    /// <summary>
    /// True after the DJ silenced the radio on purpose (pause, stop or eject while nothing else was playing). Auto DJ then
    /// waits instead of starting a deck by itself, until the DJ presses play. A song that simply ends does not set this.
    /// </summary>
    public bool AutoHold => _autoHold;

    /// <summary>
    /// For the moment the app opens: Auto DJ still loads the first songs into the decks but waits for the DJ to press
    /// play before anything goes on air.
    /// </summary>
    public void HoldAtStart() => _autoHold = true;

    private void HoldIfSilent()
    {
        if (PlayingDeck == null) { _autoHold = true; Error?.Invoke(Loc.T("AutoHold")); }
    }

    /// <summary>The Pause button.</summary>
    public void UserPause(DeckPlayer d) { d.Pause(); HoldIfSilent(); }

    /// <summary>The Stop button.</summary>
    public void UserStop(DeckPlayer d) { d.Stop(); d.MarkPlayed(); HoldIfSilent(); }

    /// <summary>
    /// The DJ ended the show (stopping the stream also stops the music, when that option is on): stop what plays or
    /// is paused. A deck that only stands ready keeps its song unmarked, so pressing play later simply starts it.
    /// </summary>
    public void UserStopAll()
    {
        // first, not via HoldIfSilent: between two songs nothing is playing, and Auto DJ would otherwise
        // start the next track within a tick of "the show is over"
        _autoHold = true;
        foreach (var d in new[] { DeckA, DeckB })
            if (d.State is DeckState.Playing or DeckState.Paused) UserStop(d);
    }

    /// <summary>The Eject button.</summary>
    public void UserEject(DeckPlayer d)
    {
        var track = d.Track;
        bool unplayed = d.State == DeckState.Ready && !d.HasPlayed;
        d.Eject();
        if (unplayed && track != null)
            try { PreparedTrackEjected?.Invoke(track); } catch (Exception ex) { Log.Error("PreparedTrackEjected handler failed", ex); }
        HoldIfSilent();
    }

    /// <summary>The DJ ejected a song that was ready but had not been played (a request must not get lost that way).</summary>
    public event Action<Track>? PreparedTrackEjected;

    /// <summary>Play after a pause: carries on where it stopped, without announcing a new song.</summary>
    public void UserResume(DeckPlayer d) { _autoHold = false; d.Play(); }

    /// <summary>Start the other deck with a fade-in while this deck fades out.</summary>
    public bool CrossfadeFrom(DeckPlayer from)
    {
        lock (_xfLock)
        {
            var to = Other(from);
            if (from.State != DeckState.Playing || to.State != DeckState.Ready) return false;
            double secs = Math.Max(0.1, Math.Min(CrossfadeLength(from, to), Math.Max(0.1, from.Remaining)));
            from.FadeOut(secs);
            to.FadeIn(secs);
            if (to.Track != null) TrackStarted?.Invoke(to, to.Track);
            return true;
        }
    }

    /// <summary>
    /// How long a crossfade between these two songs lasts: the setting, but never more than a third of either song, so a
    /// jingle or station ID of a few seconds is heard at full volume instead of fading in and out over its whole length.
    /// A setting of 0 still gives a tiny overlap, so the next song follows without a gap.
    /// </summary>
    internal double CrossfadeLength(DeckPlayer from, DeckPlayer to)
    {
        double shortest = Math.Min(from.Duration > 0 ? from.Duration : double.MaxValue, to.Duration > 0 ? to.Duration : double.MaxValue);
        return Math.Max(0.1, Math.Min(CrossfadeSeconds, shortest / 3));
    }

    public void PreviewOnCue(Track track)
    {
        if (CueOff) return;                                     // no headphones: a preview would decode into nothing
        var prepared = Cue.Prepare(track);
        lock (_previewLock) { _previewTicket++; Cue.Load(prepared); Cue.Play(); }
    }

    // every preview and every stop takes a number: a preview whose file was still opening only starts if it is the latest
    private readonly object _previewLock = new();
    private int _previewTicket;

    /// <summary>
    /// Preview from the screen: the file is opened on a background thread, so a slow share never freezes the window (K5).
    /// Stopping the preview, or choosing another song, while this one is still opening means it never starts.
    /// </summary>
    public async Task PreviewOnCueAsync(Track track)
    {
        if (CueOff) return;                                     // no headphones: a preview would decode into nothing
        int ticket;
        lock (_previewLock) ticket = ++_previewTicket;
        var prepared = await Task.Run(() => Cue.Prepare(track));
        lock (_previewLock)                                              // quick: the file is open already
        {
            if (_previewTicket != ticket) { prepared.Dispose(); return; }
            Cue.Load(prepared);
            Cue.Play();
        }
    }

    private long _starvedLoggedAt;

    /// <summary>A deck's buffer ran empty while playing (raised on every block of the gap): logged at most every ten seconds.</summary>
    private void OnDeckStarved(DeckPlayer d)
    {
        long now = Environment.TickCount64, last = Interlocked.Read(ref _starvedLoggedAt);
        if (now - last < 10_000 || Interlocked.CompareExchange(ref _starvedLoggedAt, now, last) != last) return;
        ThreadPool.QueueUserWorkItem(_ => Log.Warn(
            $"{d.Name}: the music file could not be read in time (slow disk or network share stalled for more than {DeckPlayer.BufferSeconds:0} s); a moment of silence"));
    }
    public void StopCue() { lock (_previewLock) { _previewTicket++; Cue.Eject(); } }

    private void OnDeckFailed(DeckPlayer d, Exception ex)
        => Error?.Invoke(Loc.T("PlaybackFailed", d.Name, ex.Message));

    private void OnDeckFinished(DeckPlayer d) => ThreadPool.QueueUserWorkItem(_ =>
    {
        if (AutoDj) d.Eject(); // free the deck so Auto DJ can preload the next track
        FillIdleDecks();
    });

    // ---------------------------------------------------------------- Linux: devices that vanish without a sound

    private int _pulseTicks;
    private volatile bool _pulseCheckRunning;

    /// <summary>
    /// On Windows an unplugged device stops its output with an error, and recovery starts from there. The sound server
    /// on Linux instead MOVES running streams to another device, so nothing fires - and the headphones could end up on
    /// the speakers, which would put a preview on the air. So every 3 seconds (off the timer thread, never two checks
    /// at once) each opened, NAMED device is compared against the server's list, and a vanished one is treated exactly
    /// like a loss on Windows. "" is the default device: moving along with that is what the DJ asked for.
    /// </summary>
    private void WatchPulseDevices()
    {
        if (!OperatingSystem.IsLinux() || ++_pulseTicks < 30) return;             // Tick runs every 100 ms
        _pulseTicks = 0;
        var main = _mainDevice; var cue = _cueDevice;
        var mic = _micCapture is { IsRunning: true } m ? m.OpenDevice : null;
        if (string.IsNullOrEmpty(main) && string.IsNullOrEmpty(cue) && string.IsNullOrEmpty(mic)) return;
        if (_pulseCheckRunning) return;
        _pulseCheckRunning = true;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { CheckPulseDevices(main, cue, mic); }
            catch (Exception ex) { Log.Warn("Checking the sound devices failed: " + ex.Message); }
            finally { _pulseCheckRunning = false; }
        });
    }

    /// <summary>This opened device is gone from the server's list. A list that could not be fetched says nothing.</summary>
    internal static bool Vanished(string? openedDevice, IReadOnlyList<PulseDevice>? current) =>
        !string.IsNullOrEmpty(openedDevice) && current != null && PulseDevices.Find(current, openedDevice) == null;

    private void CheckPulseDevices(string? main, string? cue, string? mic)
    {
        // null: the server gave no answer, which says nothing about the devices; the streams notice a dead server themselves
        var sinks = string.IsNullOrEmpty(main) && string.IsNullOrEmpty(cue) ? null : PulseDevices.OutputsOrNull();

        if (Vanished(main, sinks))
        {
            lock (_swapLock) { if (main == _mainDevice) _mainDevice = null; else main = null; }
            // like the watchdog: the music still plays (moved), recovery reopens it properly
            if (main != null)
            {
                Log.Error($"Speaker device '{main}' disappeared; the sound server moved the music elsewhere");
                try { OutputLost?.Invoke(true, "device removed"); } catch (Exception e) { Log.Error("OutputLost handler failed", e); }
            }
        }
        if (Vanished(cue, sinks))
        {
            // moved headphones are some OTHER output, maybe the mixing desk: closing is the only safe answer
            IWavePlayer? p = null; OutputGate? g = null;
            lock (_swapLock)
            {
                if (cue == _cueDevice)       // and not an output someone just replaced: that one is on a present device
                {
                    (p, g) = (_cueOut, _cueGate);
                    _cueOut = null; _cueGate = null; _cueDevice = null;
                }
            }
            if (p != null)
            {
                CloseQuietly(p, g, background: true);
                Log.Error($"Headphones device '{cue}' disappeared; previewing stops until it is back");
                try { OutputLost?.Invoke(false, "device removed"); } catch (Exception e) { Log.Error("OutputLost handler failed", e); }
            }
        }
        if (!string.IsNullOrEmpty(mic) && _micCapture is { } capture && Vanished(mic, PulseDevices.InputsOrNull())
            && capture.StopIfOpenOn(mic))    // atomic inside MicCapture: never stops a capture someone just restarted
        {
            Mic.CaptureStopped();            // no voice any more: the music must not stay turned down
            Log.Error($"Microphone '{mic}' disappeared");
            try { MicLost?.Invoke("device removed"); } catch (Exception e) { Log.Error("MicLost handler failed", e); }
        }
    }

    private void Tick()
    {
        WatchPulseDevices();
        bool stalled;
        lock (_swapLock)
        {
            stalled = _mainOut != null && _tap.Watchdog.Stalled(Environment.TickCount64, limitMs: 2000);
            if (stalled) _mainDevice = null;             // it may look open, but it is not playing: reopen it
        }
        if (stalled)
        {
            Log.Error("Speaker output asked for no audio for 2 seconds");
            try { OutputLost?.Invoke(true, "no sound for 2 seconds"); } catch (Exception e) { Log.Error("OutputLost handler failed", e); }
        }
        try
        {
            if (AutoCrossfade)
            {
                foreach (var d in new[] { DeckA, DeckB })
                {
                    var next = Other(d);
                    if (d.State == DeckState.Playing && !d.IsFading && next.State == DeckState.Ready && !next.HasPlayed
                        && d.Duration > 0 && d.Remaining <= CrossfadeLength(d, next))
                        CrossfadeFrom(d);
                }
            }
            RescueStalledDeck();
            FillIdleDecks();
        }
        catch (Exception ex) { Error?.Invoke(ex.Message); }
    }

    /// <summary>After this long without audio from its file, a playing deck hands over to the one that is ready.</summary>
    internal const int StallRescueMs = 3000;

    /// <summary>
    /// A deck whose file has delivered nothing for a while - its buffer of <see cref="DeckPlayer.BufferSeconds"/> already
    /// played out - would keep the station silent until the read finally fails, on a share that stopped answering maybe
    /// a minute later. With Auto DJ running, the deck that is ready takes over instead.
    /// </summary>
    internal void RescueStalledDeck()
    {
        if (!AutoDj || _autoHold) return;
        foreach (var d in new[] { DeckA, DeckB })
        {
            var next = Other(d);
            if (d.State != DeckState.Playing || d.IsFading || d.StarvedMilliseconds < StallRescueMs) continue;
            if (next.State != DeckState.Ready || next.HasPlayed) continue;
            if (!CrossfadeFrom(d)) continue;
            Log.Warn($"{d.Name}: its file delivered nothing for {StallRescueMs / 1000} s (disk or share not answering); {next.Name} took over");
            Error?.Invoke(Loc.T("DeckStalled", d.Name, next.Name));
            return;
        }
    }

    /// <summary>Auto DJ: keep an empty deck loaded with the next queued track, start on air if silent.</summary>
    // Tracks that failed to load (deleted file, USB stick or share not connected) are not retried for a while.
    private const int MaxSkipsPerPass = 10;
    private static readonly TimeSpan BadTrackMemory = TimeSpan.FromMinutes(2);
    private readonly Dictionary<string, DateTime> _unavailable = new(StringComparer.OrdinalIgnoreCase);
    private int _filling;
    private int _skippedSinceReport;
    private long _skippedReportedAt = -30_001;

    /// <summary>This file failed to load a short while ago (deleted, USB stick or share not connected); it is not tried again yet.</summary>
    public bool IsKnownUnavailable(string path)
    {
        lock (_unavailable)
            return _unavailable.TryGetValue(path, out var until) && until > DateTime.UtcNow;
    }

    private void MarkUnavailable(string path)
    {
        lock (_unavailable)
        {
            var now = DateTime.UtcNow;
            foreach (var old in _unavailable.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) _unavailable.Remove(old);
            _unavailable[path] = now + BadTrackMemory;
        }
    }

    /// <summary>
    /// Auto DJ: keep an empty deck loaded with the next track and start on air if silent. Tracks that cannot be
    /// loaded are skipped silently (one summary line for the DJ, nothing on air) and the next one is tried at once.
    /// Loading happens outside the crossfade lock so a slow or dead network share cannot delay a crossfade.
    /// </summary>
    internal void FillIdleDecks()
    {
        if (!AutoDj || NextTrackProvider == null) return;
        if (Interlocked.Exchange(ref _filling, 1) == 1) return;     // a pass is already running (maybe waiting on a slow drive)
        try
        {
            // a deck whose song has played (Auto DJ was off then, or the DJ stopped it) makes room for a new song;
            // not while the DJ holds the radio: then the decks stay as the DJ left them
            if (!_autoHold)
                foreach (var d in new[] { DeckA, DeckB })
                    if (d.State == DeckState.Ready && d.HasPlayed) d.Eject();

            // a deck that is already prepared goes on air first: no waiting for the next load, and songs stay in order
            StartPreparedIfSilent();

            long now = Environment.TickCount64;
            if (now < _fillPausedUntil) return;
            var skipped = new List<string>();
            int tried = 0, loaded = 0;
            foreach (var d in new[] { DeckA, DeckB })
            {
                if (d.State != DeckState.Empty) continue;            // loaded, playing or paused: leave alone
                for (int attempt = 0; attempt < MaxSkipsPerPass && d.State == DeckState.Empty; attempt++)
                {
                    var next = NextTrackProvider();
                    if (next == null) break;
                    if (IsKnownUnavailable(next.Path)) { skipped.Add(next.Display); continue; }
                    tried++;
                    bool ok = false;
                    try { d.Load(next); ok = true; }
                    catch (Exception) { MarkUnavailable(next.Path); skipped.Add(next.Display); }
                    if (!ok) continue;
                    loaded++;
                    try { TrackPrepared?.Invoke(d, next); } catch (Exception ex) { Log.Error("TrackPrepared handler failed", ex); }
                }
            }
            // several songs in a row could not be loaded (the music is on a USB stick or share that is offline): try
            // again in a few seconds instead of every 100 ms
            if (tried >= 3 && loaded == 0) _fillPausedUntil = now + FillPauseMs;
            if (skipped.Count > 0)
            {
                _skippedSinceReport += skipped.Count;
                if (now - _skippedReportedAt > 30_000)
                {
                    Error?.Invoke(Loc.T("SkippedTracks", _skippedSinceReport, skipped[^1]));
                    _skippedReportedAt = now; _skippedSinceReport = 0;
                }
            }

            StartPreparedIfSilent();
        }
        finally { Volatile.Write(ref _filling, 0); }
    }

    /// <summary>Pause after a pass in which nothing could be loaded.</summary>
    internal const long FillPauseMs = 5000;
    private long _fillPausedUntil;

    /// <summary>Nothing on air and not held: start the deck that was prepared first (never one that has already played).</summary>
    private void StartPreparedIfSilent()
    {
        lock (_xfLock)
        {
            if (PlayingDeck != null || _autoHold) return;
            var d = new[] { DeckA, DeckB }
                .Where(x => x.State == DeckState.Ready && !x.HasPlayed)
                .OrderBy(x => x.LoadSequence)
                .FirstOrDefault();
            if (d != null) PlayDeck(d);
        }
    }

    public void Dispose()
    {
        Stop();
        _timer.Dispose();
        _micCapture?.Dispose();
        DeckA.Eject(); DeckB.Eject(); Cue.Eject();
        Jingles.Dispose();
    }
}

