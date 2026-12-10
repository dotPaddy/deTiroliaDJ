namespace TiroliaDJ.Core.Audio;

/// <summary>What the jingle board shows of the player right now.</summary>
/// <param name="Playing">The jingle that is on (null: none; one that is fading out after a stop no longer counts).</param>
/// <param name="Opening">A jingle that was clicked but is still being opened from disk (a long file).</param>
public readonly record struct JingleNow(Track? Playing, double Position, double Duration, Track? Opening)
{
    public double Remaining => Math.Max(0, Duration - Position);
}

/// <summary>
/// The jingle player (SAM: "Sound FX"): a button on the board plays its sound file AT ONCE, on this player and not on
/// a deck, mixed into what the listeners hear - the speakers and the stream - right through a song or between two.
/// <list type="bullet">
/// <item>One at a time: a new jingle takes over and the previous one fades out in <see cref="TakeoverFadeSeconds"/>;
/// <see cref="Stop"/> (the second click on the playing button) fades it out in <see cref="StopFadeSeconds"/>. Four
/// voices (decks of their own), so a few quick clicks never cut a fade short. Only when a DJ starts more jingles within
/// one fade than there are voices does a fading voice get the new jingle: the one that is furthest faded, and the audio
/// thread then lets what was left of it die away in a few milliseconds (<see cref="DeclickSeconds"/>) instead of
/// stopping it dead, so even that never clicks.</item>
/// <item>Instant: a jingle in memory (<see cref="JingleCache"/>) starts from memory on the caller's thread; a longer
/// one is opened on a background task, as a preview is. The audio thread never touches a file, takes no lock of this
/// class and allocates nothing (<see cref="Render"/>).</item>
/// <item>The music goes a little softer while a jingle plays (<see cref="SetDucking"/>), with the same envelope as for
/// the microphone; where both duck, the deeper one wins (see <see cref="MicChannel.Mix"/>).</item>
/// <item>Levelled like the music: the song's measured loudness gain (<see cref="GainFor"/>), then the jingle volume and
/// the master volume, the same tone control (EQ) as the music, and a limiter of its own.</item>
/// </list>
/// </summary>
public sealed class JinglePlayer : IDisposable
{
    public const double TakeoverFadeSeconds = 0.3, StopFadeSeconds = 0.6;
    /// <summary>A few milliseconds of fade-in: a file that starts with a jump never clicks.</summary>
    internal const double StartFadeSeconds = 0.005;
    internal const int VoiceCount = 4;
    /// <summary>A voice that stops dead (it gets another jingle while still fading) dies away over this time instead.</summary>
    internal const double DeclickSeconds = 0.005;
    /// <summary>The ducking envelope: down like the microphone's (80 ms), held a moment, back in 800 ms.</summary>
    internal const int DuckAttackMs = 80, DuckHoldMs = 250, DuckReleaseMs = 800;
    private const int Fs = 44100;
    /// <summary>After the last jingle stopped the EQ and limiter run a little longer on silence, so their tails leave cleanly.</summary>
    private const int TailFrames = 4096;
    private static readonly float GainGlide = (float)(1 - Math.Exp(-1.0 / (0.02 * Fs)));   // volume changes glide over ~20 ms
    private static readonly float DeclickDecay = (float)Math.Exp(-1.0 / (DeclickSeconds * Fs));
    /// <summary>Below this a jingle cannot be heard: the music is not turned down for it.</summary>
    private const float Inaudible = 0.001f;

    private readonly DeckPlayer[] _voices;
    private readonly object _lock = new();                 // the screen's side only; the audio thread never takes it
    private int _current = -1;                             // voice of the jingle that is on
    private Track? _currentTrack, _opening;
    private int _ticket;                                   // every play and stop takes a number: a late-opening file only starts if it is the latest

    // set from the screen, read by the audio thread
    private volatile float _volume = 1f;
    private volatile bool _duckOn = true;
    private volatile float _duckLin, _attackStep, _releaseStep;
    private readonly MasterEq _eq = new();
    private readonly Limiter _limiter = new();

    // the audio thread's own
    private float _gain = 1f, _duck = 1f;
    private int _hold, _tail;
    private float[] _voiceBuf = new float[16384];
    // per voice: the load its last block came from, that block's last frame, and what is left of a voice that stopped dead
    private readonly long[] _voiceSeq = new long[VoiceCount];
    private readonly float[] _lastL = new float[VoiceCount], _lastR = new float[VoiceCount];
    private readonly float[] _restL = new float[VoiceCount], _restR = new float[VoiceCount];

    public JingleCache Cache { get; }

    /// <summary>The loudness gain for a jingle; null = not measured yet (it is then measured, see <see cref="Measure"/>).</summary>
    public Func<Track, float?>? GainFor { get; set; }
    /// <summary>Measures a jingle in the background and hands over its gain (the engine's loudness normaliser).</summary>
    public Action<Track, Action<float>>? Measure { get; set; }

    /// <summary>A jingle went on air. Raised on the thread that started it (the screen's, or a background task for a long file).</summary>
    public event Action<Track>? Started;
    /// <summary>A jingle could not be played (file missing or broken). Never shown loudly: the board greys the button, the log has the line.</summary>
    public event Action<Track, Exception>? Failed;

    internal IReadOnlyList<DeckPlayer> Voices => _voices;

    public JinglePlayer(Func<string, ITrackReader>? readerFactory = null, JingleCache? cache = null)
    {
        _voices = Enumerable.Range(1, VoiceCount).Select(i => new DeckPlayer($"Jingle {i}", readerFactory)).ToArray();
        Cache = cache ?? new JingleCache(readerFactory);
        SetDucking(true, Jingles.JingleSettings.DefaultDuckDb);
    }

    // ------------------------------------------------------------------ settings

    /// <summary>The jingle volume, 0..1 (on top of the loudness levelling and the master volume).</summary>
    public float Volume
    {
        get => _volume;
        set => _volume = float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 1f;
    }

    /// <summary>Music softer while a jingle plays (on/off and how many dB). Applies at once, also to a jingle that plays.</summary>
    public void SetDucking(bool on, float db)
    {
        float lin = Ducking.Linear(float.IsFinite(db) ? Math.Clamp(db, 0f, Jingles.JingleSettings.MaxDuckDb) : Jingles.JingleSettings.DefaultDuckDb);
        float depth = Math.Max(1f - lin, 0.1f);            // never zero: music that is down must always be able to come back
        _attackStep = depth / (DuckAttackMs / 1000f * Fs);
        _releaseStep = depth / (DuckReleaseMs / 1000f * Fs);
        _duckLin = lin;
        _duckOn = on;
    }

    public bool DuckingOn => _duckOn;

    /// <summary>The same tone control as the music (the engine passes the DJ's EQ on).</summary>
    internal void SetEq(EqSettings eq) => _eq.SetGains(eq.LowDb, eq.MidDb, eq.HighDb);

    // ------------------------------------------------------------------ the screen's side

    /// <summary>
    /// Plays this jingle now. From memory it starts at once (never waits for the disk); a file that is not in memory is
    /// opened on a background task and starts as soon as it is open - unless another click came in meanwhile.
    /// </summary>
    public void Play(Track track)
    {
        if (track == null || string.IsNullOrWhiteSpace(track.Path)) return;
        int ticket;
        lock (_lock) { ticket = ++_ticket; _opening = null; }
        if (Cache.TryGet(track.Path, out var clip))
        {
            DeckPlayer.Prepared prepared;
            try { prepared = _voices[0].Prepare(track, clip.Open()); }   // memory only: quick on the screen's thread
            catch (Exception ex) { Fail(track, ex); return; }
            Start(track, prepared, ticket);
            return;
        }
        lock (_lock) if (ticket == _ticket) _opening = track;
        _ = Task.Run(() =>
        {
            DeckPlayer.Prepared prepared;
            try { prepared = _voices[0].Prepare(track); }
            catch (Exception ex)
            {
                lock (_lock) if (ticket == _ticket) _opening = null;
                Fail(track, ex);
                Cache.Recheck(track.Path);                              // the board learns it is missing
                return;
            }
            Start(track, prepared, ticket);
            if (Cache.StateOf(track.Path) is JingleFileState.Missing or JingleFileState.Unreadable) Cache.Recheck(track.Path);   // it is back
        });
    }

    /// <summary>The second click on the playing button: it fades out (also one that is still opening never starts).</summary>
    public void Stop()
    {
        lock (_lock)
        {
            _ticket++;
            _opening = null;
            if (_current >= 0) _voices[_current].FadeOut(StopFadeSeconds);
            _current = -1; _currentTrack = null;
        }
    }

    /// <summary>What is on right now (the board asks a dozen times a second).</summary>
    public JingleNow Now
    {
        get
        {
            lock (_lock)
            {
                Track? playing = null; double pos = 0, dur = 0;
                if (_current >= 0)
                {
                    var v = _voices[_current];
                    if (v.State == DeckState.Playing && ReferenceEquals(v.Track, _currentTrack)) { playing = _currentTrack; pos = v.Position; dur = v.Duration; }
                    else { _current = -1; _currentTrack = null; }           // it played to its end
                }
                return new JingleNow(playing, pos, dur, _opening);
            }
        }
    }

    private void Start(Track track, DeckPlayer.Prepared prepared, int ticket)
    {
        DeckPlayer v;
        float? gain;
        lock (_lock)
        {
            if (ticket != _ticket) { prepared.Dispose(); return; }       // a later click, or a stop, came first
            _opening = null;
            var old = _current >= 0 ? _voices[_current] : null;
            v = _voices[PickVoice(old)];
            v.Load(prepared);
            gain = GainFor?.Invoke(track);
            v.SetNormalization(gain ?? 1f, immediate: true);
            v.FadeIn(StartFadeSeconds);
            if (old != null && !ReferenceEquals(old, v)) old.FadeOut(TakeoverFadeSeconds);   // one at a time
            _current = Array.IndexOf(_voices, v); _currentTrack = track;
        }
        if (gain == null && Measure is { } measure)
        {
            var voice = v;
            try { measure(track, g => { if (ReferenceEquals(voice.Track, track)) voice.SetNormalization(g, immediate: false); }); }
            catch (Exception ex) { Log.Warn("Measuring a jingle failed: " + ex.Message); }
        }
        try { Started?.Invoke(track); } catch (Exception ex) { Log.Error("Jingle Started handler failed", ex); }
    }

    /// <summary>
    /// A voice that is free; when all are busy (more clicks within one fade than there are voices), the one that has
    /// faded furthest - the audio thread lets the rest of it die away (see <see cref="Render"/>).
    /// </summary>
    private int PickVoice(DeckPlayer? current)
    {
        int best = -1;
        float bestLevel = float.MaxValue;
        for (int i = 0; i < _voices.Length; i++)
        {
            if (ReferenceEquals(_voices[i], current)) continue;
            if (_voices[i].State != DeckState.Playing) return i;
            float level = _voices[i].FadeLevel;
            if (level < bestLevel) { bestLevel = level; best = i; }
        }
        return best >= 0 ? best : 0;
    }

    private void Fail(Track track, Exception ex)
    {
        Log.Warn($"Jingle '{track.Path}' could not be played: {ex.Message}");
        try { Failed?.Invoke(track, ex); } catch (Exception e) { Log.Error("Jingle Failed handler failed", e); }
    }

    // ------------------------------------------------------------------ the audio thread

    /// <summary>
    /// The jingles for one block: their sound in <paramref name="output"/> (interleaved stereo, from index 0, already
    /// with volume, master volume, EQ and limiter) and, per frame, how far the music should go down in
    /// <paramref name="duck"/> (1 = not at all). False when there is nothing to mix (no jingle, music at full volume):
    /// the caller then leaves its buffers alone. Audio thread only: no file, no lock of this class, no allocation
    /// (the buffers are pre-sized; only a block larger than any sound card asks for would grow them).
    /// </summary>
    internal bool Render(float[] output, float[] duck, int count, float master)
    {
        if (_voiceBuf.Length < count) _voiceBuf = new float[count];
        count &= ~1;                                                        // whole frames
        bool active = false, sounding = false;
        for (int k = 0; k < _voices.Length; k++)
        {
            var v = _voices[k];
            bool live = count > 0 && v.State == DeckState.Playing;
            long seq = 0;
            if (live) { v.Read(_voiceBuf, 0, count); seq = v.ReadSequence; live = seq != 0; }

            // The voice stopped dead since its last block (it got another jingle while still fading, or it was
            // reloaded): what it last played dies away over a few milliseconds instead of jumping to zero.
            if (!(live && seq == _voiceSeq[k]))
            {
                _restL[k] += _lastL[k]; _restR[k] += _lastR[k];
                _lastL[k] = _lastR[k] = 0f;
            }
            _voiceSeq[k] = seq;
            bool rest = Math.Abs(_restL[k]) > 1e-6f || Math.Abs(_restR[k]) > 1e-6f;
            if (!rest) _restL[k] = _restR[k] = 0f;
            if (!live && !rest) continue;

            if (live) { _lastL[k] = _voiceBuf[count - 2]; _lastR[k] = _voiceBuf[count - 1]; active = true; }
            else AudioBuf.Clear(_voiceBuf, 0, count);
            if (rest)
            {
                float rl = _restL[k], rr = _restR[k];
                for (int i = 0; i + 1 < count; i += 2) { _voiceBuf[i] += rl; _voiceBuf[i + 1] += rr; rl *= DeclickDecay; rr *= DeclickDecay; }
                _restL[k] = rl; _restR[k] = rr;
            }
            if (!sounding) { AudioBuf.Copy(_voiceBuf, 0, output, 0, count); sounding = true; }
            else for (int i = 0; i < count; i++) output[i] += _voiceBuf[i];
        }
        float want = _volume * master;
        if (sounding) _tail = TailFrames;
        else if (_tail <= 0 && _hold <= 0 && _duck >= 1f) { _gain = want; return false; }
        else { AudioBuf.Clear(output, 0, count); _tail -= count / 2; }

        // a jingle turned all the way down (its own volume or the master) is not heard: the music stays as it is
        bool duckOn = _duckOn && want > Inaudible;
        float duckLin = _duckLin, attack = _attackStep, release = _releaseStep;
        int holdFrames = DuckHoldMs * Fs / 1000;
        for (int i = 0, f = 0; i + 1 < count; i += 2, f++)
        {
            _gain += (want - _gain) * GainGlide;
            output[i] *= _gain; output[i + 1] *= _gain;
            if (active) _hold = holdFrames; else if (_hold > 0) _hold--;
            float target = duckOn && (active || _hold > 0) ? duckLin : 1f;
            _duck = Ducking.Step(_duck, target, attack, release);
            duck[f] = _duck;
        }
        _eq.Process(output, 0, count);
        _limiter.Process(output, 0, count);
        return true;
    }

    public void Dispose()
    {
        lock (_lock) { _ticket++; _opening = null; _current = -1; _currentTrack = null; }
        foreach (var v in _voices) v.Eject();
        Cache.Dispose();
    }
}
