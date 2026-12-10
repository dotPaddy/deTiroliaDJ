using NAudio.Wave;

namespace TiroliaDJ.Core.Audio;

public enum DeckState { Empty, Ready, Playing, Paused }

/// <summary>
/// One playback deck. Acts as an ISampleProvider so it can be mixed; supports sample-accurate equal-power fades. Safe to
/// control from the UI thread while the audio thread reads.
/// <para>
/// The audio thread never touches the file. Every loaded track gets a <see cref="DecodeSession"/>: a
/// thread of its own that keeps a few seconds of decoded audio ready in a ring buffer, and the audio thread only copies
/// from it. A slow hard disk, a busy USB stick, a network share that hesitates or a virus scanner then costs nothing as
/// long as it recovers within that time, and the screen never waits for the disk either: the deck's lock is only ever
/// held for arithmetic. The price: right after a jump (seek, rewind) the first block can be silent, about 75 ms.
/// </para>
/// </summary>
public sealed class DeckPlayer : ISampleProvider
{
    private const int Fs = 44100;

    /// <summary>How much decoded audio each deck keeps ready.</summary>
    internal const double BufferSeconds = 4;
    /// <summary>How much is decoded right away when a track is loaded (on the loading thread), so it can start at once.</summary>
    internal const double PrimeSeconds = 1;

    /// <summary>
    /// How long the audio thread may wait for the decode thread when the buffer is short. Zero in the app: it plays
    /// silence instead of holding up the sound card. Tests read far faster than real time and wait instead, so they see
    /// every sample through the same decode thread and buffer the app uses.
    /// </summary>
    internal static TimeSpan DefaultStarveWait = TimeSpan.Zero;
    internal TimeSpan? StarveWait { get; set; }

    /// <summary>Tests move time; milliseconds.</summary>
    internal Func<long> Clock { get; set; } = () => Environment.TickCount64;

    private readonly object _lock = new();               // deck state: never held while the file is read
    private DecodeSession? _session;
    private readonly Func<string, ITrackReader> _readerFactory;
    private DeckState _state = DeckState.Empty;

    // fade state (audio thread reads, control thread writes under _lock)
    private double _fadeFramesTotal, _fadeFramesDone;
    private bool _fadingIn, _fadingOut;
    private float _baseGain = 1f;
    // loudness normalisation gain (linear); the current value glides to the target so a late measurement does not make a jump
    private float _normCurrent = 1f, _normTarget = 1f;
    private static readonly float NormStep = (float)(1 - Math.Exp(-1.0 / (0.4 * Fs)));

    private volatile float _peakL, _peakR;
    // what the listeners have heard so far (frames from the start of the track), and the track length: read without the lock
    private long _positionFrames;
    private double _duration;
    // since when the buffer has been empty while playing (0 = it is not), and until when that is expected (just after a jump)
    private long _starvedSince, _quietUntil;

    public string Name { get; }

    private static long _loadCounter;
    /// <summary>Order in which tracks were loaded: Auto DJ starts the deck that was ready first.</summary>
    public long LoadSequence { get; private set; }

    private volatile bool _hasPlayed;
    /// <summary>
    /// The track played to its end or faded out (cleared by Load and Play). Such a deck still holds its song, rewound,
    /// but it must not be started again automatically (with Auto DJ off that used to replay the previous song).
    /// </summary>
    public bool HasPlayed => _hasPlayed;

    /// <summary>The DJ stopped this song on purpose: it must not come back on air by itself either.</summary>
    public void MarkPlayed() => _hasPlayed = true;
    public WaveFormat WaveFormat => TrackReader.MasterFormat;
    public Track? Track { get; private set; }

    /// <summary>Per-deck volume (0..1), independent of fades.</summary>
    public float Volume { get; set; } = 1f;

    /// <summary>Raised (on the loading thread) after a track has been loaded into the deck.</summary>
    public event Action<DeckPlayer>? TrackLoaded;

    /// <summary>Gain applied for loudness normalisation (1 = none).</summary>
    public float NormalizationGain { get { lock (_lock) return _normTarget; } }

    /// <summary>Sets the normalisation gain; immediately (before playing) or gliding (when a measurement arrives mid-song).</summary>
    public void SetNormalization(float gain, bool immediate)
    {
        lock (_lock) { _normTarget = gain; if (immediate) _normCurrent = gain; }
    }

    /// <summary>Raised from the audio thread when the track played to its end.</summary>
    public event Action<DeckPlayer>? Ended;
    /// <summary>Raised from the audio thread when a fade-out reached silence (deck is stopped).</summary>
    public event Action<DeckPlayer>? FadedOut;
    /// <summary>Raised from the audio thread when reading failed mid-track (file removed, drive unplugged).</summary>
    public event Action<DeckPlayer, Exception>? Failed;
    /// <summary>
    /// Raised from the audio thread when the buffer ran empty while playing: the file could not be read in time (a disk or
    /// share that stalled for longer than <see cref="BufferSeconds"/>), so there was a moment of silence. Not raised for
    /// the short, expected gap right after a jump.
    /// </summary>
    public event Action<DeckPlayer>? Starved;

    public DeckPlayer(string name, Func<string, ITrackReader>? readerFactory = null)
    {
        Name = name;
        _readerFactory = readerFactory ?? (path => new TrackReader(path));
    }

    public DeckState State { get { lock (_lock) return _state; } }
    public bool IsFading { get { lock (_lock) return _fadingIn || _fadingOut; } }
    /// <summary>On its way out in a crossfade: still playing, but no longer the song that is "now playing".</summary>
    public bool IsFadingOut { get { lock (_lock) return _fadingOut; } }

    /// <summary>How loud the fade has it right now: 1 = no fade going on, 0 = silent (or not playing).</summary>
    internal float FadeLevel
    {
        get
        {
            lock (_lock)
            {
                if (_state != DeckState.Playing) return 0f;
                if (!_fadingIn && !_fadingOut) return 1f;
                double p = Math.Min(1.0, _fadeFramesDone / _fadeFramesTotal);
                return (float)(_fadingIn ? Math.Sin(p * Math.PI / 2) : Math.Cos(p * Math.PI / 2));
            }
        }
    }

    private long _readSequence;
    /// <summary>
    /// Audio thread: which load (<see cref="LoadSequence"/>) the last block from <see cref="Read"/> came from; 0 when that
    /// block was silence because nothing played. The jingle player sees by it that a voice was given another file.
    /// </summary>
    internal long ReadSequence => Volatile.Read(ref _readSequence);
    public double Duration => Volatile.Read(ref _duration);
    public double Position => Volatile.Read(ref _positionFrames) / (double)Fs;
    public double Remaining => Math.Max(0, Duration - Position);
    public (float L, float R) Peak => (_peakL, _peakR);

    /// <summary>How long this deck has been playing silence because its file could not be read in time (0 = it is not).</summary>
    internal long StarvedMilliseconds { get { long since = Volatile.Read(ref _starvedSince); return since == 0 ? 0 : Math.Max(1, Clock() - since); } }

    /// <summary>For tests: seconds of decoded audio waiting in the buffer.</summary>
    internal double BufferedSeconds { get { lock (_lock) return _session?.BufferedFrames / (double)Fs ?? 0; } }

    // ---------------------------------------------------------------- loading

    /// <summary>
    /// A track opened and partly decoded, not yet in the deck. Opening a file on a slow share can take seconds, so the
    /// screen does this on a background thread (<see cref="Prepare"/>) and then hands it over with <see cref="Load(Prepared)"/>.
    /// Dispose it if it is not loaded after all.
    /// </summary>
    public sealed class Prepared : IDisposable
    {
        internal DecodeSession? Session;
        public Track Track { get; }
        internal Prepared(Track track, DecodeSession session) { Track = track; Session = session; }
        public void Dispose() { Session?.Dispose(); Session = null; }
    }

    /// <summary>Opens the track and decodes its first second. Slow on a slow disk; does not change the deck.</summary>
    public Prepared Prepare(Track track) => new(track, new DecodeSession(_readerFactory(track.Path), Name));

    /// <summary>Like <see cref="Prepare(Track)"/>, with a reader that is already open (a jingle in memory: quick).</summary>
    internal Prepared Prepare(Track track, ITrackReader reader) => new(track, new DecodeSession(reader, Name));

    public void Load(Track track) => Load(Prepare(track));

    /// <summary>Puts a prepared track in the deck. Quick: the file is already open.</summary>
    public void Load(Prepared prepared)
    {
        var session = prepared.Session ?? throw new ObjectDisposedException(nameof(Prepared));
        prepared.Session = null;                                         // the deck owns it now
        DecodeSession? old;
        lock (_lock)
        {
            old = _session;
            _session = session;
            Track = prepared.Track;
            LoadSequence = Interlocked.Increment(ref _loadCounter);
            _hasPlayed = false;
            _normCurrent = _normTarget = 1f;
            _state = DeckState.Ready;
            _fadingIn = _fadingOut = false;
            _baseGain = 1f;
            Volatile.Write(ref _positionFrames, 0);
            Volatile.Write(ref _duration, session.Duration);
            Volatile.Write(ref _starvedSince, 0);
        }
        old?.Dispose();                                                  // never waits: its thread lets go of the file by itself
        TrackLoaded?.Invoke(this);
    }

    public void Eject()
    {
        DecodeSession? old;
        lock (_lock)
        {
            old = _session;
            _session = null;
            Track = null;
            _state = DeckState.Empty;
            _fadingIn = _fadingOut = false;
            _baseGain = 1f;
            Volatile.Write(ref _positionFrames, 0);
            Volatile.Write(ref _duration, 0);
            Volatile.Write(ref _starvedSince, 0);
        }
        old?.Dispose();
        _peakL = _peakR = 0;
    }

    // ---------------------------------------------------------------- control (never waits for the file)

    /// <summary>Jumps: the decode thread does the actual seek; this only asks for it. Under _lock.</summary>
    private void JumpTo(double seconds)
    {
        _session?.RequestSeek(seconds);
        Volatile.Write(ref _positionFrames, (long)(seconds * Fs));
        Volatile.Write(ref _quietUntil, Clock() + 500);                  // the buffer refills: a short gap is expected, not a disk problem
        Volatile.Write(ref _starvedSince, 0);
    }

    private void Rewind() => JumpTo(0);

    public void Play()
    {
        lock (_lock)
        {
            if (_session == null) return;
            if (_state == DeckState.Ready && Position >= Duration - 0.05) Rewind();
            _state = DeckState.Playing;
            _hasPlayed = false;                         // the DJ starts it on purpose
        }
    }

    public void Pause()
    {
        lock (_lock) { if (_state == DeckState.Playing) { _state = DeckState.Paused; Volatile.Write(ref _starvedSince, 0); } }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (_session == null) return;
            Rewind();
            _state = DeckState.Ready;
            _fadingIn = _fadingOut = false;
            _baseGain = 1f;
        }
        _peakL = _peakR = 0;
    }

    public void Seek(double seconds)
    {
        lock (_lock)
        {
            if (_session == null) return;
            JumpTo(Math.Clamp(seconds, 0, Math.Max(0, Duration)));
        }
    }

    /// <summary>Start playing with an equal-power fade-in.</summary>
    public void FadeIn(double seconds)
    {
        lock (_lock)
        {
            if (_session == null) return;
            _fadeFramesTotal = Math.Max(1, seconds * WaveFormat.SampleRate);
            _fadeFramesDone = 0;
            _fadingIn = true; _fadingOut = false;
            _state = DeckState.Playing;
            _hasPlayed = false;
        }
    }

    /// <summary>Equal-power fade-out; the deck stops and rewinds when silent.</summary>
    public void FadeOut(double seconds)
    {
        lock (_lock)
        {
            if (_session == null || _state != DeckState.Playing) return;
            _fadeFramesTotal = Math.Max(1, seconds * WaveFormat.SampleRate);
            _fadeFramesDone = 0;
            _fadingOut = true; _fadingIn = false;
        }
    }

    // ---------------------------------------------------------------- the audio thread

    public int Read(float[] buffer, int offset, int count)
    {
        DecodeSession? session;
        lock (_lock)
        {
            session = _session;
            if (session == null || _state != DeckState.Playing)
            {
                AudioBuf.Clear(buffer, offset, count);
                _peakL = _peakR = 0;
                Volatile.Write(ref _readSequence, 0);
                return count;
            }
        }

        // outside the lock, and only copying (or, in tests, waiting for the decode thread): nobody is held up by this
        var (n, endOfFile, failure, generation) = session.Take(buffer, offset, count, StarveWait ?? DefaultStarveWait);
        if (n < count) AudioBuf.Clear(buffer, offset + n, count - n);
        bool starved = n < count && !endOfFile, reportStarved = false;

        bool ended = false, fadedOut = false;
        lock (_lock)
        {
            // The deck changed while this block was fetched (a matter of microseconds):
            // - paused: the block goes back into the buffer, so the song resumes exactly where it was;
            // - jumped: the block is from before the jump - not played, and the position stays where the jump put it;
            // - stopped, ejected or replaced: it belongs to nothing any more.
            bool sameSession = ReferenceEquals(_session, session);
            if (!sameSession || _state != DeckState.Playing || session.Generation != generation)
            {
                if (sameSession && _state == DeckState.Paused) session.PutBack(buffer, offset, n, generation);
                AudioBuf.Clear(buffer, offset, count);
                _peakL = _peakR = 0;
                Volatile.Write(ref _readSequence, 0);
                return count;
            }
            Volatile.Write(ref _readSequence, LoadSequence);

            // The whole block counts for fades, also a stretch of silence when the file could not be read in time: a
            // crossfade then still ends on schedule, together with the other deck.
            float vol = Volume;
            float pl = 0, pr = 0;
            for (int i = 0; i + 1 < count; i += 2)
            {
                float g = 1f;
                if (_fadingIn || _fadingOut)
                {
                    double p = Math.Min(1.0, _fadeFramesDone / _fadeFramesTotal);
                    g = _fadingIn ? (float)Math.Sin(p * Math.PI / 2) : (float)Math.Cos(p * Math.PI / 2);
                    _fadeFramesDone++;
                    if (_fadeFramesDone >= _fadeFramesTotal)
                    {
                        if (_fadingIn) { _fadingIn = false; }
                        else
                        {
                            // silence the rest of this block, stop and rewind
                            for (int j = i; j < count; j++) buffer[offset + j] = 0;
                            _fadingOut = false;
                            Rewind();
                            _state = DeckState.Ready;
                            fadedOut = true;
                            break;
                        }
                    }
                }
                if (_normCurrent != _normTarget) _normCurrent += (_normTarget - _normCurrent) * NormStep;
                g *= vol * _baseGain * _normCurrent;
                float l = buffer[offset + i] * g, r = buffer[offset + i + 1] * g;
                buffer[offset + i] = l; buffer[offset + i + 1] = r;
                pl = Math.Max(pl, Math.Abs(l)); pr = Math.Max(pr, Math.Abs(r));
            }
            _peakL = pl; _peakR = pr;
            if (!fadedOut) Volatile.Write(ref _positionFrames, Volatile.Read(ref _positionFrames) + n / 2);

            // the file ended: only now, after the last block got its fade, stop and rewind (it used to end the fade
            // first, so the last bit of a crossfaded song played at full volume: a short blip)
            if (endOfFile && !fadedOut)
            {
                bool wasFadingOut = _fadingOut;
                Rewind();
                _state = DeckState.Ready;
                _fadingIn = _fadingOut = false;
                if (wasFadingOut) fadedOut = true; else ended = true;
            }
            if (ended || fadedOut) _hasPlayed = true;

            if (!starved || ended || fadedOut) Volatile.Write(ref _starvedSince, 0);
            else if (Clock() >= Volatile.Read(ref _quietUntil))
            {
                if (Volatile.Read(ref _starvedSince) == 0) Volatile.Write(ref _starvedSince, Clock());
                reportStarved = true;
            }
        }

        if (failure != null) Failed?.Invoke(this, failure);
        if (fadedOut) FadedOut?.Invoke(this);
        else if (ended) Ended?.Invoke(this);
        else if (reportStarved) Starved?.Invoke(this);
        return count;
    }

    // ---------------------------------------------------------------- one track's decoding

    /// <summary>
    /// One loaded track: its reader, a ring buffer of decoded audio, and a thread that keeps the buffer full. Only that
    /// thread uses the reader (after the first second, decoded by whoever created the session). The audio thread only
    /// takes from the buffer.
    /// </summary>
    internal sealed class DecodeSession : IDisposable
    {
        private const int Chunk = 8192;                                   // samples per decode step (~93 ms)
        private readonly ITrackReader _reader;
        private readonly object _ringLock = new();
        private readonly float[] _ring = new float[(int)(BufferSeconds * Fs) * 2];
        private int _readAt, _count;                                      // under _ringLock
        private long _generation;                                         // every jump starts a new one; audio of an older one is stale
        private double? _pendingSeek;                                     // done by the decode thread
        private bool _endOfFile;
        private Exception? _failure;
        private readonly AutoResetEvent _wake = new(false);
        private volatile bool _disposed;

        public double Duration { get; }
        public int BufferedFrames { get { lock (_ringLock) return _count / 2; } }

        public DecodeSession(ITrackReader reader, string deckName)
        {
            _reader = reader;
            Duration = Math.Max(0, reader.DurationSeconds);
            // decode the first second here, on the loading thread, so the track can start at once
            var first = new float[Chunk];
            for (int primed = 0; primed < PrimeSeconds * Fs * 2 && DecodeStep(first); primed += Chunk) { }
            // Normal priority: it must keep up, but never outrank the sound card's own thread (also Normal in NAudio)
            new Thread(Run) { IsBackground = true, Name = $"{deckName} decoder" }.Start();
        }

        /// <summary>Asks for a jump: the buffer is emptied now, the decode thread does the seek.</summary>
        public void RequestSeek(double seconds)
        {
            lock (_ringLock)
            {
                _readAt = 0; _count = 0; _generation++;
                _pendingSeek = seconds;
                _endOfFile = false; _failure = null;
            }
            Wake();
        }

        private void Run()
        {
            var chunk = new float[Chunk];
            while (!_disposed)
            {
                bool work;
                lock (_ringLock) work = _pendingSeek != null || (_ring.Length - _count >= Chunk && !_endOfFile && _failure == null);
                if (!work) { _wake.WaitOne(250); continue; }
                DecodeStep(chunk);
            }
            try { _reader.Dispose(); } catch { }
        }

        /// <summary>
        /// Does a pending seek, then decodes one chunk into the ring. Everything happens under one generation, taken
        /// together with the seek: a jump that arrives at any moment in between makes the chunk stale, and it is thrown
        /// away. False when nothing more can be decoded now (end of file, a failure, or the ring is full).
        /// </summary>
        private bool DecodeStep(float[] chunk)
        {
            long generation = ApplyPendingSeek();
            lock (_ringLock)
            {
                if (generation != _generation) return true;              // another jump came in: start over
                if (_endOfFile || _failure != null || _ring.Length - _count < Chunk) return false;
            }
            int n = 0; Exception? failure = null;
            try { n = _reader.Read(chunk, 0, Chunk); }                   // the slow part: done without the ring lock
            catch (Exception ex) { failure = ex; }
            lock (_ringLock)
            {
                if (generation != _generation) return true;              // a jump came in meanwhile: this audio is stale
                Store(chunk, Math.Max(0, n));
                if (failure != null) _failure = failure;
                else if (n < Chunk) _endOfFile = true;
                Monitor.PulseAll(_ringLock);                             // a waiting reader (tests) may go on
                return failure == null && n == Chunk;
            }
        }

        /// <summary>Does the pending seek, if any; returns the generation the reader's position now belongs to.</summary>
        private long ApplyPendingSeek()
        {
            double? target;
            long generation;
            lock (_ringLock) { target = _pendingSeek; _pendingSeek = null; generation = _generation; }
            if (target is not { } seconds) return generation;
            try { _reader.Seek(seconds); }
            catch (Exception ex)                                         // a source that is gone: no rewind
            {
                lock (_ringLock) if (generation == _generation) { _failure = ex; Monitor.PulseAll(_ringLock); }
            }
            return generation;
        }

        private void Store(float[] src, int n)                           // under _ringLock; there is room
        {
            int writeAt = (_readAt + _count) % _ring.Length;
            int first = Math.Min(n, _ring.Length - writeAt);
            Array.Copy(src, 0, _ring, writeAt, first);
            Array.Copy(src, first, _ring, 0, n - first);
            _count += n;
        }

        private int TakeFromRing(float[] dst, int offset, int count)      // under _ringLock
        {
            int n = Math.Min(count, _count);
            int first = Math.Min(n, _ring.Length - _readAt);
            for (int i = 0; i < first; i++) dst[offset + i] = _ring[_readAt + i];          // a loop, never Array.Copy: dst may be
            for (int i = first; i < n; i++) dst[offset + i] = _ring[i - first];            // NAudio's byte-backed buffer (AudioBuf)
            _readAt = (_readAt + n) % _ring.Length;
            _count -= n;
            return n;
        }

        /// <summary>
        /// The audio thread takes up to <paramref name="count"/> samples from the buffer. When it is short, it returns
        /// fewer (the caller plays silence) - or, with a <paramref name="wait"/> (tests only), waits that long for the
        /// decode thread. EndOfFile: the track is over and everything of it has been taken. Generation: the jump the block
        /// belongs to (see <see cref="Generation"/>).
        /// </summary>
        public (int Taken, bool EndOfFile, Exception? Failure, long Generation) Take(float[] dst, int offset, int count, TimeSpan wait)
        {
            long deadline = wait > TimeSpan.Zero ? Environment.TickCount64 + (long)wait.TotalMilliseconds : 0;
            int got = 0;
            lock (_ringLock)
            {
                long generation = _generation;
                while (true)
                {
                    got += TakeFromRing(dst, offset + got, count - got);
                    if (got == count) break;
                    if (_pendingSeek == null && (_endOfFile || _failure != null))
                    {
                        var failure = _failure; _failure = null;
                        if (failure != null) _endOfFile = true;           // reported once
                        Wake();
                        return (got, true, failure, generation);
                    }
                    long left = deadline - Environment.TickCount64;
                    if (left <= 0) break;
                    Wake();                                              // the decode thread may be waiting for room
                    Monitor.Wait(_ringLock, (int)Math.Min(left, 1000));
                    if (_generation != generation) { got = 0; generation = _generation; }   // a jump while waiting: start over
                }
                Wake();
                return (got, false, null, generation);
            }
        }

        /// <summary>Goes up with every jump; a block taken under an older one is from before the jump.</summary>
        public long Generation { get { lock (_ringLock) return _generation; } }

        /// <summary>
        /// The audio thread hands back a block it took but could not play, because the deck was paused that very moment:
        /// in front again, so the song resumes exactly there. Nothing happens after a jump, or when there is no room.
        /// </summary>
        public void PutBack(float[] src, int offset, int n, long generation)
        {
            lock (_ringLock)
            {
                if (generation != _generation || n <= 0 || _ring.Length - _count < n) return;
                _readAt = (_readAt - n + _ring.Length) % _ring.Length;
                for (int i = 0; i < n; i++) _ring[(_readAt + i) % _ring.Length] = src[offset + i];   // src may be NAudio's buffer: a loop
                _count += n;
            }
        }

        private void Wake() { if (!_disposed) try { _wake.Set(); } catch (ObjectDisposedException) { } }

        /// <summary>Stops decoding. Never waits: the thread finishes its current read and then closes the file itself.</summary>
        public void Dispose()
        {
            _disposed = true;
            try { _wake.Set(); } catch (ObjectDisposedException) { }
            lock (_ringLock) Monitor.PulseAll(_ringLock);
        }
    }
}
