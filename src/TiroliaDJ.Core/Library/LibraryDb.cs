using System.IO.Enumeration;
using Microsoft.Data.Sqlite;
using TiroliaDJ.Core.Audio;

namespace TiroliaDJ.Core.Library;

/// <summary>Outcome of scanning one music folder.</summary>
/// <param name="Seen">Audio files found.</param>
/// <param name="Missing">Tracks whose file is no longer there. They are hidden (not deleted: tags, edits and loudness
/// stay) and come back when the file does; after <see cref="LibraryDb.KeepMissingDays"/> days they are cleared away.</param>
/// <param name="Offline">The folder was not reachable (unplugged USB stick, disconnected share); nothing was changed.</param>
/// <param name="KeptBecauseEmpty">The folder was reachable but held no audio files; existing entries were kept (likely an unmounted drive).</param>
/// <param name="Unchanged">Files skipped because size and modification time matched the library (their tags were not read again).</param>
/// <param name="Incomplete">Not every sub-folder could be read, or the folder vanished during the scan (a stick pulled
/// out, a share that dropped). Found files were added; tracks in what could not be read were not hidden.</param>
/// <param name="Purged">Tracks cleared away for good because they had been missing for longer than <see cref="LibraryDb.KeepMissingDays"/> days.</param>
public readonly record struct ScanResult(int Seen, int Missing, bool Offline, bool KeptBecauseEmpty, int Unchanged = 0,
                                         bool Incomplete = false, int Purged = 0);

/// <summary>One scanned file waiting to be written to the library.</summary>
public readonly record struct ScanItem(Track Track, string? Category, long Size = 0, long Mtime = 0);

/// <summary>
/// SQLite-backed music library with categories and instant search. Tracks remember which music folder
/// ("source") they came from, so folders can be rescanned or removed individually. Thread-safe.
/// Designed for very large collections (hundreds of thousands of tracks).
/// </summary>
public sealed class LibraryDb : IDisposable
{
    public static readonly string[] Extensions = { ".mp3", ".ogg", ".wav", ".flac", ".m4a", ".aac", ".wma" };
    private const int BatchSize = 100;
    private readonly SqliteConnection _db;
    private readonly object _gate = new();
    private readonly Random _rng = new();

    /// <summary>The database file this library lives in (":memory:" for a temporary one).</summary>
    public string FilePath { get; }

    /// <summary>
    /// How many days a track whose file is gone stays hidden before a scan clears it away. A setting
    /// (Settings > Music library), kept between <see cref="MinKeepMissingDays"/> and <see cref="MaxKeepMissingDays"/>.
    /// </summary>
    public int KeepMissingDays { get => _keepMissingDays; set => _keepMissingDays = Math.Clamp(value, MinKeepMissingDays, MaxKeepMissingDays); }
    private int _keepMissingDays = DefaultKeepMissingDays;
    public const int DefaultKeepMissingDays = 30, MinKeepMissingDays = 1, MaxKeepMissingDays = 365;
    /// <summary>Tests move time forward.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;
    /// <summary>Deeper than this a scan does not look (protects against folder loops); reaching it counts as incomplete.</summary>
    private const int MaxScanDepth = 32;

    /// <summary>
    /// File names: Windows ignores case, Linux does not. There "Track.mp3" and "track.mp3" are two songs; compared
    /// without case, removing one of them left it in the library for good (review 25 nov, 2.7).
    /// </summary>
    internal static readonly StringComparer PathComparer = Audio.JingleCache.PathComparer;
    private static readonly StringComparison PathCompare = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Opens (or creates) the library. A file that is damaged or locked by another program throws a
    /// <see cref="SqliteException"/>; <see cref="LibraryFile.Classify"/> says which, and the file is released again.
    /// </summary>
    public LibraryDb(string path) : this(path, busySeconds: 5) { }

    /// <param name="busySeconds">How long to wait for a file another program has locked (tests use less).</param>
    internal LibraryDb(string path, int busySeconds)
    {
        FilePath = path;
        if (path != ":memory:") Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        // No pooling: there is one long-lived connection anyway, and closing must really close the file, so SQLite folds
        // its write-ahead log back into library.db (a helper copying just that file then has everything) and a damaged
        // file can be set aside.
        _db = new SqliteConnection($"Data Source={path};Default Timeout={busySeconds};Pooling=False");
        try { Prepare(path); }
        catch
        {
            _db.Dispose();
            throw;
        }
    }

    private void Prepare(string path)
    {
        _db.Open();
        // Write-ahead log: the daily backup reads the file while the app keeps writing. A network folder
        // cannot do this and a read-only file cannot be switched; SQLite then simply stays in its old mode.
        if (path != ":memory:") try { Exec("PRAGMA journal_mode=WAL"); } catch (SqliteException) { }
        Exec(@"CREATE TABLE IF NOT EXISTS tracks(
                 id INTEGER PRIMARY KEY, path TEXT UNIQUE NOT NULL, artist TEXT, title TEXT, album TEXT,
                 genre TEXT, duration REAL, bpm REAL, added TEXT, source TEXT, size INTEGER, mtime INTEGER,
                 year INTEGER, edited INTEGER NOT NULL DEFAULT 0, lufs REAL, peak REAL, missing TEXT);
               CREATE TABLE IF NOT EXISTS categories(id INTEGER PRIMARY KEY, name TEXT UNIQUE NOT NULL);
               CREATE TABLE IF NOT EXISTS track_categories(
                 track_id INTEGER NOT NULL, category_id INTEGER NOT NULL, PRIMARY KEY(track_id, category_id));");
        // older databases
        if (!HasColumn("tracks", "source")) Exec("ALTER TABLE tracks ADD COLUMN source TEXT");
        if (!HasColumn("tracks", "size")) Exec("ALTER TABLE tracks ADD COLUMN size INTEGER");
        if (!HasColumn("tracks", "mtime")) Exec("ALTER TABLE tracks ADD COLUMN mtime INTEGER");
        if (!HasColumn("tracks", "year")) Exec("ALTER TABLE tracks ADD COLUMN year INTEGER");
        if (!HasColumn("tracks", "edited")) Exec("ALTER TABLE tracks ADD COLUMN edited INTEGER NOT NULL DEFAULT 0");
        if (!HasColumn("tracks", "lufs")) Exec("ALTER TABLE tracks ADD COLUMN lufs REAL");
        if (!HasColumn("tracks", "peak")) Exec("ALTER TABLE tracks ADD COLUMN peak REAL");
        // since when the file has been gone (UTC, ISO text); NULL = present. Missing tracks are hidden everywhere.
        if (!HasColumn("tracks", "missing")) Exec("ALTER TABLE tracks ADD COLUMN missing TEXT");
        Exec("CREATE INDEX IF NOT EXISTS ix_tracks_source ON tracks(source)");
        Exec("CREATE INDEX IF NOT EXISTS ix_trackcat_cat ON track_categories(category_id)");
        Exec("CREATE INDEX IF NOT EXISTS ix_tracks_present ON tracks(id) WHERE missing IS NULL");   // counting and random picks
        // v2: titles of untagged files used to be stored as the file name. Force one re-read of unedited tracks so the
        // real (empty) tag is stored and such tracks can be flagged.
        using (var v = _db.CreateCommand())
        {
            v.CommandText = "PRAGMA user_version";
            if ((long)v.ExecuteScalar()! < 2) { Exec("UPDATE tracks SET size=NULL, mtime=NULL WHERE edited=0"); Exec("PRAGMA user_version=2"); }
        }
    }

    /// <summary>Canonical form of a music folder path (absolute, no trailing separator except for a drive root).</summary>
    public static string NormalizeRoot(string path)
    {
        var full = System.IO.Path.GetFullPath(path.Trim());
        var root = System.IO.Path.GetPathRoot(full) ?? "";
        if (full.Length > root.Length)
            full = full.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        return full;
    }

    /// <summary>True when two folder texts point at the same music folder (case-insensitive, trailing separators ignored).</summary>
    public static bool SameRoot(string a, string b)
    {
        try { return string.Equals(NormalizeRoot(a), NormalizeRoot(b), StringComparison.OrdinalIgnoreCase); }
        catch (ArgumentException) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }   // invalid path text
    }

    private bool HasColumn(string table, string column)
    {
        using var c = _db.CreateCommand(); c.CommandText = $"PRAGMA table_info({table})";
        using var r = c.ExecuteReader();
        while (r.Read()) if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void Exec(string sql)
    {
        using var c = _db.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery();
    }

    public long AddCategory(string name)
    {
        lock (_gate) return AddCategoryCore(name);
    }

    private long AddCategoryCore(string name)
    {
        using var c = _db.CreateCommand();
        c.CommandText = "INSERT OR IGNORE INTO categories(name) VALUES($n); SELECT id FROM categories WHERE name=$n;";
        c.Parameters.AddWithValue("$n", name);
        return (long)c.ExecuteScalar()!;
    }

    public List<Category> Categories()
    {
        lock (_gate)
        {
            using var c = _db.CreateCommand();
            // only categories with at least one track shown: one whose tracks are all missing would look empty
            c.CommandText = @"SELECT c.id, c.name FROM categories c
                              WHERE EXISTS (SELECT 1 FROM track_categories tc JOIN tracks t ON t.id = tc.track_id
                                            WHERE tc.category_id = c.id AND t.missing IS NULL)
                              ORDER BY c.name COLLATE NOCASE";
            using var r = c.ExecuteReader();
            var list = new List<Category>();
            while (r.Read()) list.Add(new Category { Id = r.GetInt64(0), Name = r.GetString(1) });
            return list;
        }
    }

    public void Assign(long trackId, long categoryId)
    {
        lock (_gate) AssignCore(trackId, categoryId);
    }

    private void AssignCore(long trackId, long categoryId)
    {
        using var c = _db.CreateCommand();
        c.CommandText = "INSERT OR IGNORE INTO track_categories VALUES($t,$c)";
        c.Parameters.AddWithValue("$t", trackId); c.Parameters.AddWithValue("$c", categoryId);
        c.ExecuteNonQuery();
    }

    public long Upsert(Track t, string? source = null, long? size = null, long? mtime = null)
    {
        lock (_gate) return UpsertCore(t, source, size, mtime);
    }

    private long UpsertCore(Track t, string? source, long? size, long? mtime)
    {
        if (source != null) _jingleRoots = null;                       // maybe a new music folder (called Jingles?)
        using var c = _db.CreateCommand();
        // Tags the user edited in the library ("edited" = 1) are protected: a rescan only refreshes the file facts
        // (duration, size, time stamps), never the tags - they may deliberately differ from what the file says.
        c.CommandText = @"INSERT INTO tracks(path,artist,title,album,genre,duration,bpm,added,source,size,mtime,year)
                          VALUES($p,$a,$t,$al,$g,$d,$b,$now,$s,$sz,$mt,$y)
                          ON CONFLICT(path) DO UPDATE SET
                              artist=CASE WHEN edited=1 THEN artist ELSE $a END,
                              title=CASE WHEN edited=1 THEN title ELSE $t END,
                              album=CASE WHEN edited=1 THEN album ELSE $al END,
                              genre=CASE WHEN edited=1 THEN genre ELSE $g END,
                              bpm=CASE WHEN edited=1 THEN bpm ELSE $b END,
                              year=CASE WHEN edited=1 THEN year ELSE $y END,
                              duration=$d,
                              lufs=CASE WHEN $sz IS NULL OR ($sz IS size AND $mt IS mtime) THEN lufs ELSE NULL END,
                              peak=CASE WHEN $sz IS NULL OR ($sz IS size AND $mt IS mtime) THEN peak ELSE NULL END,
                              source=COALESCE($s, source), size=COALESCE($sz, size), mtime=COALESCE($mt, mtime),
                              missing=NULL;
                          SELECT id FROM tracks WHERE path=$p;";
        c.Parameters.AddWithValue("$y", t.Year);
        c.Parameters.AddWithValue("$p", t.Path); c.Parameters.AddWithValue("$a", t.Artist);
        c.Parameters.AddWithValue("$t", t.Title); c.Parameters.AddWithValue("$al", t.Album);
        c.Parameters.AddWithValue("$g", t.Genre); c.Parameters.AddWithValue("$d", t.DurationSeconds);
        c.Parameters.AddWithValue("$b", t.Bpm); c.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
        c.Parameters.AddWithValue("$s", (object?)source ?? DBNull.Value);
        c.Parameters.AddWithValue("$sz", (object?)size ?? DBNull.Value);
        c.Parameters.AddWithValue("$mt", (object?)mtime ?? DBNull.Value);
        t.Id = (long)c.ExecuteScalar()!;
        return t.Id;
    }

    public int Count()
    {
        lock (_gate)
        {
            using var c = _db.CreateCommand(); c.CommandText = "SELECT COUNT(*) FROM tracks WHERE missing IS NULL";
            return (int)(long)c.ExecuteScalar()!;
        }
    }

    // The music folders that are themselves called Jingles (under _gate; null = look again). Sources only appear through
    // Upsert (scans) and AdoptUnassigned, which forget this list; one that disappears may stay in it, matching nothing.
    private List<string>? _jingleRoots;

    private List<string> JingleRoots()                                // under _gate
    {
        if (_jingleRoots != null) return _jingleRoots;
        var roots = new List<string>();
        using var c = _db.CreateCommand();
        c.CommandText = "SELECT DISTINCT source FROM tracks WHERE source IS NOT NULL";
        using var r = c.ExecuteReader();
        while (r.Read())
        {
            var s = r.GetString(0).TrimEnd('/', '\\');
            var name = s[(s.LastIndexOfAny(new[] { '/', '\\' }) + 1)..];
            if (string.Equals(name, "jingles", StringComparison.OrdinalIgnoreCase)) roots.Add(r.GetString(0));
        }
        return _jingleRoots = roots;
    }

    /// <summary>
    /// The ids of the jingles, as a subquery for <paramref name="c"/>: songs in a category named "Jingles" (the first
    /// folder level inside a music folder; any case, so "jingles" and "JINGLES" count too), and every song of a music
    /// folder that is itself called Jingles (its sub-folders become categories of their own, "Intro", "Welkom", which
    /// would otherwise slip through). Both parts go through an index, so Auto DJ's random pick stays as fast as it was
    /// on a quarter of a million songs. Under _gate.
    /// </summary>
    private string JingleIds(SqliteCommand c)
    {
        var sql = "SELECT tc.track_id FROM track_categories tc WHERE tc.category_id IN (SELECT jc.id FROM categories jc WHERE jc.name = 'jingles' COLLATE NOCASE)";
        var roots = JingleRoots();
        if (roots.Count == 0) return sql;
        for (int i = 0; i < roots.Count; i++)
            if (!c.Parameters.Contains($"$jr{i}")) c.Parameters.AddWithValue($"$jr{i}", roots[i]);
        return sql + " UNION SELECT js.id FROM tracks js WHERE js.source IN (" + string.Join(",", roots.Select((_, i) => $"$jr{i}")) + ")";
    }

    /// <summary>The columns every track query reads, in the order <see cref="ReadTrack"/> expects them. Under _gate.</summary>
    private string TrackColumns(SqliteCommand c) => $"id,path,artist,title,album,genre,duration,bpm,year,lufs,peak,(id IN ({JingleIds(c)})) AS jingle";

    /// <summary>True when the library has at least one jingle (the picker explains how to make the folder otherwise).</summary>
    public bool HasJingles()
    {
        lock (_gate)
        {
            using var c = _db.CreateCommand();
            c.CommandText = $"SELECT EXISTS(SELECT 1 FROM tracks WHERE missing IS NULL AND id IN ({JingleIds(c)}))";
            return (long)c.ExecuteScalar()! != 0;
        }
    }

    /// <summary>Appends the search conditions (every word must match artist, title or album) to <paramref name="sql"/>.</summary>
    private string AddFilter(SqliteCommand c, string sql, string? query, long? categoryId, bool onlyIncomplete = false, bool onlyJingles = false)
    {
        int i = 0;
        foreach (var w in (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            // Tracks without a title tag are still found by their file name (only those rows are checked against the path).
            sql += $" AND (artist LIKE $w{i} ESCAPE '\\' OR title LIKE $w{i} ESCAPE '\\' OR album LIKE $w{i} ESCAPE '\\'" +
                   $" OR (title='' AND path LIKE $w{i} ESCAPE '\\'))";
            var esc = w.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            c.Parameters.AddWithValue($"$w{i}", $"%{esc}%");
            i++;
        }
        if (categoryId != null)
        {
            sql += " AND id IN (SELECT track_id FROM track_categories WHERE category_id=$cat)";
            c.Parameters.AddWithValue("$cat", categoryId);
        }
        if (onlyIncomplete) sql += " AND (artist='' OR title='')";     // tracks that still need their tags filled in
        if (onlyJingles) sql += $" AND id IN ({JingleIds(c)})";
        return sql;
    }

    /// <summary>Every whitespace-separated word must match artist, title or album.</summary>
    public List<Track> Search(string? query, long? categoryId = null, int limit = 5000, bool onlyIncomplete = false, bool onlyJingles = false)
    {
        lock (_gate)
        {
            using var c = _db.CreateCommand();
            var sql = AddFilter(c, $"SELECT {TrackColumns(c)} FROM tracks t WHERE missing IS NULL", query, categoryId, onlyIncomplete, onlyJingles);
            c.CommandText = sql + " ORDER BY artist COLLATE NOCASE, title COLLATE NOCASE LIMIT $lim";
            c.Parameters.AddWithValue("$lim", limit);
            using var r = c.ExecuteReader();
            var list = new List<Track>();
            while (r.Read()) list.Add(ReadTrack(r));
            return list;
        }
    }

    /// <summary>
    /// Applies a tag edit to tracks in the library and marks them as edited (protecting the values from rescans).
    /// Only the fields that are set in <paramref name="edit"/> change. Returns the number of tracks updated.
    /// </summary>
    public int UpdateTags(IReadOnlyCollection<long> ids, TagEdit edit)
    {
        if (edit.IsEmpty || ids.Count == 0) return 0;
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            int updated = 0;
            foreach (var chunk in ids.Chunk(500))               // stay far below SQLite's variable limit
            {
                using var c = _db.CreateCommand();
                var sets = new List<string>();
                if (edit.Artist != null) { sets.Add("artist=$artist"); c.Parameters.AddWithValue("$artist", edit.Artist); }
                if (edit.Title != null) { sets.Add("title=$title"); c.Parameters.AddWithValue("$title", edit.Title); }
                if (edit.Album != null) { sets.Add("album=$album"); c.Parameters.AddWithValue("$album", edit.Album); }
                if (edit.Genre != null) { sets.Add("genre=$genre"); c.Parameters.AddWithValue("$genre", edit.Genre); }
                if (edit.Year != null) { sets.Add("year=$year"); c.Parameters.AddWithValue("$year", edit.Year.Value); }
                if (edit.Bpm != null) { sets.Add("bpm=$bpm"); c.Parameters.AddWithValue("$bpm", edit.Bpm.Value); }
                var names = chunk.Select((id, i) => { c.Parameters.AddWithValue($"$id{i}", id); return $"$id{i}"; });
                c.CommandText = $"UPDATE tracks SET {string.Join(",", sets)}, edited=1 WHERE id IN ({string.Join(",", names)})";
                updated += c.ExecuteNonQuery();
            }
            tx.Commit();
            return updated;
        }
    }

    // ---------------------------------------------------------------- loudness (volume levelling)

    public const double LoudnessUnmeasurable = 999;

    public void SetLoudness(long id, double lufs, double peakDb)
    {
        lock (_gate)
        {
            using var c = _db.CreateCommand();
            c.CommandText = "UPDATE tracks SET lufs=$l, peak=$p WHERE id=$i";
            c.Parameters.AddWithValue("$l", lufs); c.Parameters.AddWithValue("$p", peakDb); c.Parameters.AddWithValue("$i", id);
            c.ExecuteNonQuery();
        }
    }

    /// <summary>Remembers that a file could not be measured (corrupt?), so it is not tried again and again.</summary>
    public void MarkLoudnessFailed(long id) => SetLoudness(id, LoudnessUnmeasurable, 0);

    public LoudnessResult? GetLoudness(long id)
    {
        lock (_gate)
        {
            using var c = _db.CreateCommand();
            c.CommandText = "SELECT lufs, peak FROM tracks WHERE id=$i";
            c.Parameters.AddWithValue("$i", id);
            using var r = c.ExecuteReader();
            if (!r.Read() || r.IsDBNull(0)) return null;
            return new LoudnessResult(r.GetDouble(0), r.IsDBNull(1) ? 0 : r.GetDouble(1));
        }
    }

    /// <summary>How many tracks are measured / still to do, and how much audio the remaining ones hold.</summary>
    public (int Measured, int Unmeasured, int Failed, double UnmeasuredSeconds) LoudnessStats()
    {
        lock (_gate)
        {
            using var c = _db.CreateCommand();
            c.CommandText = @"SELECT
                SUM(CASE WHEN lufs IS NOT NULL AND lufs < 900 THEN 1 ELSE 0 END),
                SUM(CASE WHEN lufs IS NULL THEN 1 ELSE 0 END),
                SUM(CASE WHEN lufs >= 900 THEN 1 ELSE 0 END),
                COALESCE(SUM(CASE WHEN lufs IS NULL THEN duration ELSE 0 END), 0) FROM tracks WHERE missing IS NULL";
            using var r = c.ExecuteReader();
            r.Read();
            return (r.IsDBNull(0) ? 0 : (int)r.GetInt64(0), r.IsDBNull(1) ? 0 : (int)r.GetInt64(1),
                    r.IsDBNull(2) ? 0 : (int)r.GetInt64(2), r.GetDouble(3));
        }
    }

    /// <summary>The next tracks without a loudness value, after the given id (a cursor, so skipped ones are not returned again).</summary>
    public List<Track> NextUnmeasured(long afterId, int limit)
    {
        lock (_gate)
        {
            using var c = _db.CreateCommand();
            c.CommandText = $"SELECT {TrackColumns(c)} FROM tracks WHERE lufs IS NULL AND missing IS NULL AND id > $a ORDER BY id LIMIT $l";
            c.Parameters.AddWithValue("$a", afterId); c.Parameters.AddWithValue("$l", limit);
            using var r = c.ExecuteReader();
            var list = new List<Track>();
            while (r.Read()) list.Add(ReadTrack(r));
            return list;
        }
    }

    /// <summary>Records the current size and modification time of a track's file (after writing tags into it).</summary>
    public void SetFileStamp(long id, long size, long mtime)
    {
        lock (_gate)
        {
            using var c = _db.CreateCommand();
            c.CommandText = "UPDATE tracks SET size=$s, mtime=$m WHERE id=$i";
            c.Parameters.AddWithValue("$s", size); c.Parameters.AddWithValue("$m", mtime); c.Parameters.AddWithValue("$i", id);
            c.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Looks tracks up by file path (exact match, as stored). Paths that are no longer in the library are simply missing
    /// from the result. Used to restore the play queue.
    /// </summary>
    public Dictionary<string, Track> TracksByPath(IEnumerable<string> paths)
    {
        var result = new Dictionary<string, Track>(PathComparer);
        lock (_gate)
        {
            foreach (var chunk in paths.Distinct(PathComparer).Chunk(500))
            {
                using var c = _db.CreateCommand();
                var names = chunk.Select((p, i) => { c.Parameters.AddWithValue($"$p{i}", p); return $"$p{i}"; });
                c.CommandText = $"SELECT {TrackColumns(c)} FROM tracks WHERE path IN ({string.Join(",", names)})";
                using var r = c.ExecuteReader();
                while (r.Read()) { var t = ReadTrack(r); result[t.Path] = t; }
            }
        }
        return result;
    }

    /// <summary>Total number of tracks matching the search (the list itself is limited).</summary>
    public int CountMatches(string? query, long? categoryId = null, bool onlyIncomplete = false, bool onlyJingles = false)
    {
        lock (_gate)
        {
            using var c = _db.CreateCommand();
            c.CommandText = AddFilter(c, "SELECT COUNT(*) FROM tracks t WHERE missing IS NULL", query, categoryId, onlyIncomplete, onlyJingles);
            return (int)(long)c.ExecuteScalar()!;
        }
    }

    private static Track ReadTrack(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0), Path = r.GetString(1), Artist = r.GetString(2), Title = r.GetString(3),
        Album = r.GetString(4), Genre = r.GetString(5), DurationSeconds = r.GetDouble(6), Bpm = r.GetDouble(7),
        Year = r.IsDBNull(8) ? 0 : (int)r.GetInt64(8),
        Lufs = r.IsDBNull(9) ? null : r.GetDouble(9),
        PeakDb = r.IsDBNull(10) ? null : r.GetDouble(10),
        IsJingle = r.FieldCount > 11 && !r.IsDBNull(11) && r.GetInt64(11) != 0,
    };

    /// <summary>
    /// A random track for Auto DJ. Every track has the same chance: it picks a position in the table, not an id (ids
    /// have gaps after a folder was removed, and the track after a gap used to get the whole gap's chance). Tracks in
    /// <paramref name="avoid"/> (recently played) are skipped when possible. Jingles are never picked: a "welkom" or a
    /// round of applause between two songs is the DJ's own act (they can still be queued by hand). Fast for any library size.
    /// </summary>
    public Track? RandomTrack(IReadOnlyCollection<long>? avoid = null)
    {
        lock (_gate)
        {
            // choose among the songs that were not played recently; if that leaves nothing, among all of them
            var avoided = avoid?.Distinct().Take(500).ToList() ?? new List<long>();
            return PickSong(avoided) ?? (avoided.Count > 0 ? PickSong(new List<long>()) : null);
        }
    }

    /// <summary>
    /// A random song that is not a jingle. Jingles are few, so a plain random pick (as fast as before jingles existed) is
    /// tried a few times and a jingle is simply drawn again - every song keeps the same chance. Only a library of mostly
    /// jingles falls back to the exact (slower) query that leaves them out.
    /// </summary>
    private Track? PickSong(List<long> except)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            var t = PickAt(except, leaveOutJingles: false);
            if (t == null) return null;
            if (!t.IsJingle) return t;
        }
        return PickAt(except, leaveOutJingles: true);
    }

    /// <summary>A song at a random position among all songs except <paramref name="except"/>; null when there are none.</summary>
    private Track? PickAt(List<long> except, bool leaveOutJingles)
    {
        string Filter(SqliteCommand c) => "WHERE missing IS NULL" + (leaveOutJingles ? $" AND id NOT IN ({JingleIds(c)})" : "") +
                        (except.Count == 0 ? "" : " AND id NOT IN (" + string.Join(",", except.Select((_, i) => $"$x{i}")) + ")");
        void Bind(SqliteCommand c) { for (int i = 0; i < except.Count; i++) c.Parameters.AddWithValue($"$x{i}", except[i]); }

        long count;
        using (var c = _db.CreateCommand())
        {
            c.CommandText = $"SELECT COUNT(*) FROM tracks {Filter(c)}";
            Bind(c);
            count = (long)c.ExecuteScalar()!;
        }
        if (count == 0) return null;
        using var q = _db.CreateCommand();
        q.CommandText = $"SELECT {TrackColumns(q)} FROM tracks {Filter(q)} ORDER BY id LIMIT 1 OFFSET $k";
        Bind(q);
        q.Parameters.AddWithValue("$k", _rng.NextInt64(count));
        using var r = q.ExecuteReader();
        return r.Read() ? ReadTrack(r) : null;
    }

    /// <summary>The music folders present in the library with their track counts.</summary>
    public List<(string Path, int Count)> Sources()
    {
        lock (_gate)
        {
            using var c = _db.CreateCommand();
            c.CommandText = "SELECT source, COUNT(*) FROM tracks WHERE source IS NOT NULL GROUP BY source ORDER BY source";
            using var r = c.ExecuteReader();
            var list = new List<(string, int)>();
            while (r.Read()) list.Add((r.GetString(0), (int)r.GetInt64(1)));
            return list;
        }
    }

    /// <summary>Adopts tracks without a source (library from before multi-folder support) that live under <paramref name="root"/>.</summary>
    public int AdoptUnassigned(string root)
    {
        root = NormalizeRoot(root);
        var prefix = root.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
        var esc = prefix.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_");
        lock (_gate)
        {
            using var c = _db.CreateCommand();
            _jingleRoots = null;
            c.CommandText = "UPDATE tracks SET source=$s WHERE source IS NULL AND path LIKE $p ESCAPE '!'";
            c.Parameters.AddWithValue("$s", root); c.Parameters.AddWithValue("$p", esc + "%");
            return c.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Scans a music folder tree and synchronises the library with it. Sub-folders become categories; files
    /// directly in the folder go into a category named after the folder itself. Files whose size and modification
    /// time are unchanged are not read again, so rescanning a huge collection is fast.
    /// <para>
    /// Tracks whose files vanished are not deleted but hidden ("missing"), and only when that is certain:
    /// the music folder is still there at the end, and the folder each track lived in can be read and does not hold it.
    /// A USB stick pulled out halfway, a share that drops, a folder without read permission, a link to a stick that is
    /// not plugged in, or another stick under the same drive letter therefore cost nothing: plug the right one in, scan
    /// again, and the tracks are back with their edited tags and loudness. Tracks missing for
    /// <see cref="KeepMissingDays"/> days, and still gone, are cleared away. Nothing changes when the folder is offline
    /// or unexpectedly empty.
    /// </para>
    /// </summary>
    public ScanResult Scan(string root, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        root = NormalizeRoot(root);
        if (!Directory.Exists(root)) return new ScanResult(0, 0, Offline: true, KeptBecauseEmpty: false);

        var rootName = System.IO.Path.GetFileName(root);          // "" for a drive root such as E:\
        var known = KnownFiles(root);                              // path -> (size, mtime) already in the library
        var seen = new HashSet<string>(PathComparer);
        var batch = new List<ScanItem>();
        int unchanged = 0;

        using var walker = new ScanWalker(root);
        while (walker.MoveNext())
        {
            ct.ThrowIfCancellationRequested();
            var fi = walker.Current;
            var file = fi.FullName;
            seen.Add(file);
            long size = fi.Length, mtime = fi.LastWriteTimeUtc.Ticks;
            if (known.TryGetValue(file, out var old) && old.Size == size && old.Mtime == mtime) { unchanged++; continue; }

            var parts = System.IO.Path.GetRelativePath(root, file).Split(System.IO.Path.DirectorySeparatorChar);
            string? category = parts.Length > 1 ? parts[0] : (rootName.Length > 0 ? rootName : null);
            batch.Add(new ScanItem(TagReader.Read(file), category, size, mtime));   // tag reading is slow: done outside the database lock
            if (batch.Count >= BatchSize) { Flush(batch, root); progress?.Report($"{seen.Count}"); }
        }
        Flush(batch, root);
        progress?.Report($"{seen.Count}");

        // A stick pulled out halfway makes the music folder vanish: then nothing at all can be told apart from "deleted".
        bool stillThere = Directory.Exists(root);

        var (present, absent) = SourceTracks(root);
        Unhide(absent.Where(t => seen.Contains(t.Path)).Select(t => t.Id).ToList());   // found again: show again

        bool keptEmpty = seen.Count == 0 && present.Count > 0;
        int missing = 0, purged = 0;
        if (stillThere && seen.Count > 0)
        {
            // Each track the walk did not see is checked on its own: hidden only when the folder it lived in can be read
            // and it is not there. A folder without permission (lost+found on a Linux drive), a link to a stick that is
            // not plugged in, or a device that failed halfway keeps its tracks, without blocking the rest of the scan.
            var gone = new GoneCheck(root);
            missing = Hide(present.Where(t => !seen.Contains(t.Path) && gone.IsGone(t.Path)).Select(t => t.Id).ToList());
            purged = Purge(root, gone);
        }
        return new ScanResult(seen.Count, missing, Offline: false, KeptBecauseEmpty: keptEmpty, Unchanged: unchanged,
                              Incomplete: walker.Problems > 0 || !stillThere, Purged: purged);
    }

    /// <summary>Tells whether a file is provably gone: the folder it lived in (or the nearest one above it) can be read and does not hold it.</summary>
    private sealed class GoneCheck
    {
        private readonly string _root;
        private readonly Dictionary<string, bool> _readable = new(PathComparer);
        public GoneCheck(string root) => _root = root;

        public bool IsGone(string file)
        {
            if (File.Exists(file)) return false;
            var dir = System.IO.Path.GetDirectoryName(file);
            while (dir != null && dir.StartsWith(_root, PathCompare))
            {
                if (_readable.TryGetValue(dir, out var known)) return known;
                bool? verdict = Look(dir);
                if (verdict is { } v) { _readable[dir] = v; return v; }
                dir = System.IO.Path.GetDirectoryName(dir);              // this folder is gone too: look one level up
            }
            return false;                                                // not even the music folder: cannot tell
        }

        /// <summary>true = readable (so the file is really not in it), false = cannot tell, null = the folder is gone.</summary>
        private static bool? Look(string dir)
        {
            var info = new DirectoryInfo(dir);
            if (info.Exists)
            {
                try { using var e = Directory.EnumerateFileSystemEntries(dir).GetEnumerator(); e.MoveNext(); return true; }
                catch (Exception) { return false; }                      // no permission, device trouble
            }
            try { if (info.LinkTarget != null) return false; } catch (Exception) { return false; }   // a link to something not there
            return null;
        }
    }

    /// <summary>The tracks of one music folder: the ones shown, and the ones hidden because their file was gone.</summary>
    private (List<(long Id, string Path)> Present, List<(long Id, string Path)> Absent) SourceTracks(string root)
    {
        var present = new List<(long, string)>(); var absent = new List<(long, string)>();
        lock (_gate)
        {
            using var q = _db.CreateCommand();
            q.CommandText = "SELECT id, path, missing IS NOT NULL FROM tracks WHERE source=$s"; q.Parameters.AddWithValue("$s", root);
            using var r = q.ExecuteReader();
            while (r.Read()) (r.GetBoolean(2) ? absent : present).Add((r.GetInt64(0), r.GetString(1)));
        }
        return (present, absent);
    }

    private int Hide(List<long> ids) => SetMissing(ids, UtcNow().ToString("o"));
    private int Unhide(List<long> ids) => SetMissing(ids, null);

    private int SetMissing(List<long> ids, string? since)
    {
        if (ids.Count == 0) return 0;
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            foreach (var id in ids)
            {
                using var c = _db.CreateCommand();
                c.CommandText = "UPDATE tracks SET missing=$m WHERE id=$i";
                c.Parameters.AddWithValue("$m", (object?)since ?? DBNull.Value); c.Parameters.AddWithValue("$i", id);
                c.ExecuteNonQuery();
            }
            tx.Commit();
        }
        return ids.Count;
    }

    /// <summary>
    /// Clears away the tracks of a folder that have been missing for longer than <see cref="KeepMissingDays"/> days and
    /// are still provably gone now.
    /// </summary>
    private int Purge(string root, GoneCheck gone)
    {
        var cutoff = UtcNow().AddDays(-KeepMissingDays).ToString("o");     // same text format as 'missing', so text order = time order
        var candidates = new List<(long Id, string Path)>();
        lock (_gate)
        {
            using var q = _db.CreateCommand();
            q.CommandText = "SELECT id, path FROM tracks WHERE source=$s AND missing IS NOT NULL AND missing < $c";
            q.Parameters.AddWithValue("$s", root); q.Parameters.AddWithValue("$c", cutoff);
            using var r = q.ExecuteReader();
            while (r.Read()) candidates.Add((r.GetInt64(0), r.GetString(1)));
        }
        var old = candidates.Where(t => gone.IsGone(t.Path)).Select(t => t.Id).ToList();   // looked at outside the lock
        if (old.Count == 0) return 0;
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            foreach (var id in old) DeleteTrack(id);
            DeleteOrphanCategories();
            tx.Commit();
            return old.Count;
        }
    }

    /// <summary>
    /// Walks a music folder for audio files, like <see cref="DirectoryInfo.EnumerateFiles(string, EnumerationOptions)"/>
    /// (hidden and system folders skipped), but counts every folder it could not read instead of skipping it silently.
    /// </summary>
    private sealed class ScanWalker : FileSystemEnumerator<FileInfo>
    {
        private readonly int _rootDepth;
        public int Problems { get; private set; }
        /// <summary>Links (symbolic links, junctions) that were not followed because they lead back to a folder the walk is in.</summary>
        public int Loops { get; private set; }
        /// <summary>The linked folders that were entered: the path they have here, and where they really are.</summary>
        private readonly Dictionary<string, string> _linked = new(PathComparer);

        public ScanWalker(string root) : base(root, new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false })
        {
            _rootDepth = Depth(root);
            if (Target(root) is { } real) _linked[Trim(root)] = Trim(real);      // the music folder itself is a link
        }

        private static int Depth(ReadOnlySpan<char> path)
        {
            int n = 0;
            foreach (var c in path.TrimEnd(System.IO.Path.DirectorySeparatorChar)) if (c == System.IO.Path.DirectorySeparatorChar || c == System.IO.Path.AltDirectorySeparatorChar) n++;
            return n;
        }

        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
            => !entry.IsDirectory && Extensions.Contains(System.IO.Path.GetExtension(entry.FileName).ToString().ToLowerInvariant());

        protected override bool ShouldRecurseIntoEntry(ref FileSystemEntry entry)
        {
            if (Depth(entry.Directory) - _rootDepth >= MaxScanDepth)
            {
                Problems++;                                            // too deep: not everything was seen
                return false;
            }
            if ((entry.Attributes & FileAttributes.ReparsePoint) == 0) return true;

            // A link to a folder. A DJ may keep his music on another disk behind a link, so links are followed. Not one
            // that leads back to a folder the walk is in right now (review 25 nov, 3.3): one such link gave every song
            // 32 times, and two of them in one folder made the scan run for ever. The depth limit above stays as a net.
            var here = entry.ToFullPath();
            if (Target(here) is not { } target) return true;           // not a link after all, or it cannot be told
            if (IsSameOrInside(Real(entry.Directory.ToString()), target)) { Loops++; return false; }
            _linked[Trim(here)] = Trim(target);
            return true;
        }

        /// <summary>Where a link leads in the end; null when the folder is no link or that cannot be read.</summary>
        private static string? Target(string folder)
        {
            try { return new DirectoryInfo(folder).ResolveLinkTarget(returnFinalTarget: true)?.FullName; }
            catch (Exception) { return null; }
        }

        /// <summary>Where a folder of the walk really is: the deepest linked folder on the way to it tells.</summary>
        private string Real(string folder)
        {
            folder = Trim(folder);
            string? via = null;
            foreach (var link in _linked.Keys)
                if (IsSameOrInside(folder, link) && (via == null || link.Length > via.Length)) via = link;
            return via == null ? folder : _linked[via] + folder[via.Length..];
        }

        private static string Trim(string path) => path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);

        /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or lies somewhere inside it.</summary>
        private static bool IsSameOrInside(string path, string folder)
        {
            path = Trim(path); folder = Trim(folder);
            if (path.Length == folder.Length) return string.Equals(path, folder, PathCompare);
            return path.Length > folder.Length && path.StartsWith(folder, PathCompare)
                && path[folder.Length] is var c && (c == System.IO.Path.DirectorySeparatorChar || c == System.IO.Path.AltDirectorySeparatorChar);
        }

        protected override FileInfo TransformEntry(ref FileSystemEntry entry) => (FileInfo)entry.ToFileSystemInfo();

        /// <summary>A folder that could not be read (no permission, device gone, network error): note it, carry on.</summary>
        protected override bool ContinueOnError(int error) { Problems++; return true; }
    }

    private Dictionary<string, (long Size, long Mtime)> KnownFiles(string root)
    {
        var map = new Dictionary<string, (long, long)>(PathComparer);
        lock (_gate)
        {
            using var c = _db.CreateCommand();
            c.CommandText = "SELECT path, size, mtime FROM tracks WHERE source=$s AND size IS NOT NULL AND mtime IS NOT NULL";
            c.Parameters.AddWithValue("$s", root);
            using var r = c.ExecuteReader();
            while (r.Read()) map[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2));
        }
        return map;
    }

    internal void Flush(List<ScanItem> batch, string source)
    {
        if (batch.Count == 0) return;
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            foreach (var item in batch)
            {
                var id = UpsertCore(item.Track, source, item.Size, item.Mtime);
                if (!string.IsNullOrWhiteSpace(item.Category)) AssignCore(id, AddCategoryCore(item.Category));
            }
            tx.Commit();
        }
        batch.Clear();
    }

    /// <summary>Removes a music folder and all its tracks from the library (files on disk are untouched).</summary>
    public int RemoveSource(string root)
    {
        root = NormalizeRoot(root);
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            using (var c = _db.CreateCommand())
            {
                c.CommandText = "DELETE FROM track_categories WHERE track_id IN (SELECT id FROM tracks WHERE source=$s)";
                c.Parameters.AddWithValue("$s", root); c.ExecuteNonQuery();
            }
            int n;
            using (var c = _db.CreateCommand())
            {
                c.CommandText = "DELETE FROM tracks WHERE source=$s"; c.Parameters.AddWithValue("$s", root);
                n = c.ExecuteNonQuery();
            }
            DeleteOrphanCategories();
            tx.Commit();
            return n;
        }
    }

    /// <summary>
    /// Undoes a scan of a folder the DJ did not keep (settings dialog cancelled, or the folder removed again before OK).
    /// Only tracks that first entered the library at or after <paramref name="sinceUtc"/> are removed. Tracks that were
    /// already there are kept: a scan of a parent or sub-folder takes over their source, so they are released
    /// (source = NULL) and the folder that really holds them adopts them again with <see cref="AdoptUnassigned"/>.
    /// Returns the number of tracks removed.
    /// </summary>
    public int UndoScan(string source, DateTime sinceUtc)
    {
        var since = sinceUtc.ToUniversalTime().ToString("o");      // same format as the 'added' column, so text order = time order
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            var fresh = new List<long>();
            using (var q = _db.CreateCommand())
            {
                q.CommandText = "SELECT id FROM tracks WHERE source=$s AND added >= $t";
                q.Parameters.AddWithValue("$s", source); q.Parameters.AddWithValue("$t", since);
                using var r = q.ExecuteReader();
                while (r.Read()) fresh.Add(r.GetInt64(0));
            }
            foreach (var id in fresh) DeleteTrack(id);
            using (var u = _db.CreateCommand())
            {
                u.CommandText = "UPDATE tracks SET source=NULL WHERE source=$s";
                u.Parameters.AddWithValue("$s", source); u.ExecuteNonQuery();
            }
            DeleteOrphanCategories();
            tx.Commit();
            return fresh.Count;
        }
    }

    private void DeleteTrack(long id)
    {
        using var c = _db.CreateCommand();
        c.CommandText = "DELETE FROM track_categories WHERE track_id=$i; DELETE FROM tracks WHERE id=$i;";
        c.Parameters.AddWithValue("$i", id); c.ExecuteNonQuery();
    }

    private void DeleteOrphanCategories()
        => Exec("DELETE FROM categories WHERE id NOT IN (SELECT DISTINCT category_id FROM track_categories)");

    public void Dispose()
    {
        lock (_gate) _db.Dispose();
    }
}
