namespace TiroliaDJ.Core.Audio;

/// <summary>What the jingle board knows about a button's file.</summary>
public enum JingleFileState
{
    /// <summary>Not looked at yet (or not on the board).</summary>
    Unknown,
    /// <summary>Being read into memory right now.</summary>
    Loading,
    /// <summary>Decoded and in memory: a click starts it at once, without touching the disk.</summary>
    InMemory,
    /// <summary>Longer than <see cref="JingleCache.MaxClipSeconds"/>, or no room left: opened from disk at the click (off the audio thread).</summary>
    Streamed,
    /// <summary>The file is not there (deleted, USB stick or share not connected).</summary>
    Missing,
    /// <summary>The file is there but cannot be played (damaged, unknown format).</summary>
    Unreadable,
}

/// <summary>
/// A jingle decoded into memory: interleaved 16-bit stereo at 44.1 kHz (half the room of floats; a jingle's own
/// precision is 16 bits anyway). Immutable, so any number of players may read it at the same time.
/// </summary>
public sealed class JingleClip
{
    internal readonly short[] Samples;
    internal readonly int Length;                                      // samples (both channels)

    internal JingleClip(short[] samples, int length) { Samples = samples; Length = length; }

    public double DurationSeconds => Length / 2 / 44100.0;
    /// <summary>Bytes of memory it holds.</summary>
    public long Bytes => (long)Length * sizeof(short);

    /// <summary>A reader over the memory: never touches the disk, so a deck's decode session can be built on the UI thread.</summary>
    public ITrackReader Open() => new ClipReader(this);

    private sealed class ClipReader : ITrackReader
    {
        private readonly JingleClip _clip;
        private int _pos;
        public ClipReader(JingleClip clip) => _clip = clip;
        public double DurationSeconds => _clip.DurationSeconds;
        public double PositionSeconds => _pos / 2 / 44100.0;

        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Max(0, Math.Min(count & ~1, _clip.Length - _pos));
            var s = _clip.Samples;
            for (int i = 0; i < n; i++) buffer[offset + i] = s[_pos + i] * (1f / 32768f);   // a loop: buffer may be NAudio's (AudioBuf)
            _pos += n;
            return n;
        }

        public void Seek(double seconds)
        {
            long frame = (long)(Math.Clamp(seconds, 0, DurationSeconds) * 44100);
            _pos = (int)Math.Min(_clip.Length, frame * 2);
        }

        public void Dispose() { }
    }
}

/// <summary>
/// Keeps the jingles of the board ready in memory, so a click plays at once and the audio thread never waits for a
/// disk. One low-priority thread of its own reads the files the board asks for (<see cref="Want"/>,
/// button order = priority), at most <see cref="MaxClipSeconds"/> per file and <c>budgetBytes</c> in total; longer
/// files, and what no longer fits, are opened from disk at the click instead (on a background task, like a preview).
/// A file that is missing is looked at again every so often, so a USB stick that comes back works without a restart.
/// Nothing here ever blocks the caller: <see cref="Want"/> only swaps a list.
/// </summary>
public sealed class JingleCache : IDisposable
{
    /// <summary>Longer than this a jingle is not kept in memory (about 5 MB at 16-bit stereo).</summary>
    public const double MaxClipSeconds = 30;
    /// <summary>All clips together: 64 MB, about six minutes of jingles - comfortable on a 2 GB PC.</summary>
    public const long DefaultBudgetBytes = 64L << 20;
    private const int Fs = 44100;

    /// <summary>Windows paths ignore case, Linux paths do not.</summary>
    public static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>How often a missing file is looked for again (tests make it short).</summary>
    internal TimeSpan MissingRecheck { get; set; } = TimeSpan.FromSeconds(15);

    private readonly Func<string, ITrackReader> _open;
    private readonly long _budget;                                    // in samples
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(PathComparer);
    private HashSet<string> _wantedSet = new(PathComparer);
    private List<string> _wanted = new();
    private long _used;                                               // samples held by clips
    private readonly AutoResetEvent _wake = new(false);
    private readonly ManualResetEventSlim _idle = new(true);
    private volatile bool _disposed;

    private sealed class Entry
    {
        public JingleFileState State;
        public JingleClip? Clip;
        public long CheckedAt;
        public bool Rechecking;                                      // a missing file being looked at again: still shown as missing
    }

    /// <summary>A button's file changed state (read, found missing, back again). Raised on the cache's own thread.</summary>
    public event Action? Changed;

    public JingleCache(Func<string, ITrackReader>? open = null, long budgetBytes = DefaultBudgetBytes)
    {
        _open = open ?? (path => new TrackReader(path));
        _budget = Math.Max(0, budgetBytes / sizeof(short));
        new Thread(Run) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Jingle reader" }.Start();
    }

    /// <summary>Memory the clips hold right now, in bytes.</summary>
    public long BytesInUse { get { lock (_lock) return _used * sizeof(short); } }

    /// <summary>
    /// The files the board shows now, most important first. Clips of files no longer on it are let go; files that were
    /// missing, unreadable or did not fit are tried again. Quick: the reading happens on the cache's own thread.
    /// </summary>
    public void Want(IEnumerable<string> paths)
    {
        var list = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(PathComparer).ToList();
        lock (_lock)
        {
            _wanted = list;
            _wantedSet = new HashSet<string>(list, PathComparer);
            foreach (var (path, e) in _entries.ToList())
            {
                if (e.State == JingleFileState.Loading) continue;               // the reader decides when it is done
                if (!_wantedSet.Contains(path)) Forget(path, e);
                else if (e.State == JingleFileState.Missing) e.CheckedAt = long.MinValue / 2;   // soon, and it stays grey meanwhile
                else if (e.State != JingleFileState.InMemory) Forget(path, e);
            }
            _idle.Reset();
        }
        Wake();
    }

    /// <summary>The clip of this file, when it is in memory.</summary>
    public bool TryGet(string path, out JingleClip clip)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(path, out var e) && e.State == JingleFileState.InMemory && e.Clip != null) { clip = e.Clip; return true; }
        }
        clip = null!;
        return false;
    }

    public JingleFileState StateOf(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return JingleFileState.Unknown;
        lock (_lock) return _entries.TryGetValue(path, out var e) ? e.State : JingleFileState.Unknown;
    }

    /// <summary>
    /// A click on a button whose file was missing found it after all (or the other way round): the cache takes over
    /// what the click learned, and reads it into memory again if it is back.
    /// </summary>
    public void Recheck(string path)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(path, out var e))
            {
                if (e.State == JingleFileState.Missing) e.CheckedAt = long.MinValue / 2;
                else if (e.State is not (JingleFileState.Loading or JingleFileState.InMemory)) Forget(path, e);
            }
            _idle.Reset();
        }
        Wake();
    }

    /// <summary>For tests: waits until everything wanted has been looked at.</summary>
    internal bool WaitIdle(TimeSpan timeout) => _idle.Wait(timeout);

    private void Forget(string path, Entry e)                           // under _lock
    {
        if (e.Clip != null) _used -= e.Clip.Length;
        _entries.Remove(path);
    }

    private void Wake() { try { _wake.Set(); } catch (ObjectDisposedException) { } }

    private void Run()
    {
        while (!_disposed)
        {
            // whatever goes wrong with one file, the reader carries on (a click then plays from disk meanwhile)
            try { Step(); }
            catch (Exception ex) { Log.Warn("Jingle reader: " + ex.Message); Thread.Sleep(500); }
        }
    }

    private void Step()
    {
        string? path = null;
        long now = Environment.TickCount64;
        lock (_lock)
        {
            foreach (var p in _wanted)
            {
                if (!_entries.TryGetValue(p, out var e)) { _entries[p] = new Entry { State = JingleFileState.Loading }; path = p; break; }
                if (e.State == JingleFileState.Missing && !e.Rechecking && now - e.CheckedAt >= MissingRecheck.TotalMilliseconds)
                {
                    e.Rechecking = true; path = p; break;
                }
            }
            if (path == null) _idle.Set();
        }
        if (path == null)
        {
            _wake.WaitOne(TimeSpan.FromMilliseconds(Math.Clamp(MissingRecheck.TotalMilliseconds, 50, 15_000)));
            return;
        }

        var (state, clip) = Read(path);
        bool changed = false;
        lock (_lock)
        {
            if (_entries.TryGetValue(path, out var e))
            {
                if (!_wantedSet.Contains(path)) Forget(path, e);              // no longer on the board meanwhile
                else
                {
                    if (clip != null && _used + clip.Length > _budget) { clip = null; state = JingleFileState.Streamed; }
                    changed = e.State != state;
                    e.State = state; e.Clip = clip; e.CheckedAt = Environment.TickCount64; e.Rechecking = false;
                    if (clip != null) _used += clip.Length;
                }
            }
        }
        if (changed) try { Changed?.Invoke(); } catch (Exception ex) { Log.Warn("Jingle board refresh failed: " + ex.Message); }
    }

    /// <summary>Reads one file into memory, or says why not. Runs on the cache's thread only.</summary>
    private (JingleFileState, JingleClip?) Read(string path)
    {
        ITrackReader reader;
        try { reader = _open(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return (JingleFileState.Missing, null); }
        catch (Exception ex)
        {
            if (!Exists(path)) return (JingleFileState.Missing, null);
            Log.Warn($"Jingle '{path}' cannot be played: {ex.Message}");
            return (JingleFileState.Unreadable, null);
        }
        using (reader)
        {
            try
            {
                if (reader.DurationSeconds > MaxClipSeconds) return (JingleFileState.Streamed, null);
                int max = (int)((MaxClipSeconds + 1) * Fs * 2);
                int guess = (int)Math.Clamp(reader.DurationSeconds * Fs * 2 + 8192, 8192, max);
                var data = new short[guess];
                var chunk = new float[8192];
                int len = 0;
                while (!_disposed)
                {
                    int n = reader.Read(chunk, 0, chunk.Length);
                    if (n <= 0) break;
                    if (len + n > max) return (JingleFileState.Streamed, null);    // longer than it said: play it from disk
                    if (len + n > data.Length) Array.Resize(ref data, Math.Min(max, Math.Max(len + n, data.Length * 2)));
                    for (int i = 0; i < n; i++)
                    {
                        float x = chunk[i];
                        data[len + i] = !float.IsFinite(x) ? (short)0 : (short)Math.Round(Math.Clamp(x, -1f, 1f) * 32767f);
                    }
                    len += n;
                }
                if (len == 0) { Log.Warn($"Jingle '{path}' holds no sound"); return (JingleFileState.Unreadable, null); }
                if (len != data.Length) Array.Resize(ref data, len);
                return (JingleFileState.InMemory, new JingleClip(data, len));
            }
            catch (Exception ex)
            {
                if (!Exists(path)) return (JingleFileState.Missing, null);
                Log.Warn($"Jingle '{path}' could not be read: {ex.Message}");
                return (JingleFileState.Unreadable, null);
            }
        }
    }

    private static bool Exists(string path) { try { return File.Exists(path); } catch (Exception) { return false; } }

    public void Dispose()
    {
        _disposed = true;
        Wake();
    }
}
