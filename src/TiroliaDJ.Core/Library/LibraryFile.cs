using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace TiroliaDJ.Core.Library;

/// <summary>Why the library file could not be opened.</summary>
public enum LibraryProblem
{
    /// <summary>Another program holds the file (another TiroliaDJ, a database viewer, a backup tool).</summary>
    Locked,
    /// <summary>The file is not a readable library any more (a crash or power cut while writing, a bad disk sector).</summary>
    Damaged,
    /// <summary>Anything else: no permission, disk full, path not reachable. Trying again may help.</summary>
    Unreadable,
}

/// <summary>What <see cref="LibraryFile.BackupIfDue"/> did.</summary>
public enum BackupOutcome { NotDue, Made, Damaged, Failed }

/// <summary>
/// The library file itself. The developer cannot look at the DJs' PCs, so a damaged or locked
/// <c>library.db</c> must lead to a clear choice instead of an app that does not start:
/// <list type="bullet">
/// <item>why it failed (<see cref="Classify"/>);</item>
/// <item>a damaged file is never deleted, only set aside (<see cref="SetAside"/>);</item>
/// <item>a verified backup is made once a day (<see cref="BackupIfDue"/>), so there is something to go back to.</item>
/// </list>
/// </summary>
public static class LibraryFile
{
    /// <summary>The library of this PC (or of <c>TIROLIADJ_DATA</c>).</summary>
    public static string DefaultPath => Path.Combine(AppSettings.Dir, "library.db");

    /// <summary>How often a new backup is made (checked at start-up and every hour while running).</summary>
    public static readonly TimeSpan BackupEvery = TimeSpan.FromHours(20);

    public static string BackupPath(string db) => db + ".bak";
    /// <summary>The backup before the newest one: a fault that slipped into the newest still leaves this one.</summary>
    public static string OlderBackupPath(string db) => db + ".bak.old";

    /// <summary>
    /// Only "locked" is told apart for what to do (wait for the other program); damaged and unreadable both offer the way
    /// out (backup, or start empty), so an odd error (a bad sector, a read-only file, no permission) never leaves the DJ
    /// with nothing but "try again".
    /// </summary>
    public static LibraryProblem Classify(Exception error) => error switch
    {
        SqliteException { SqliteErrorCode: 5 or 6 } => LibraryProblem.Locked,          // SQLITE_BUSY, SQLITE_LOCKED
        SqliteException { SqliteErrorCode: 11 or 26 } => LibraryProblem.Damaged,       // SQLITE_CORRUPT, SQLITE_NOTADB
        _ => LibraryProblem.Unreadable,
    };

    /// <summary>The backups there are, newest first, with the time each was made.</summary>
    public static List<(string Path, DateTime Made)> Backups(string db)
        => new[] { BackupPath(db), OlderBackupPath(db) }.Where(File.Exists).Select(p => (p, File.GetLastWriteTime(p))).ToList();

    /// <summary>The newest backup there is; null when there is none.</summary>
    public static (string Path, DateTime Made)? NewestBackup(string db) => Backups(db) is { Count: > 0 } list ? list[0] : null;

    /// <summary>
    /// Moves a damaged library out of the way (with the log files SQLite keeps next to it), so a backup can be put back
    /// or an empty library started. Nothing is deleted: the file stays next to it as
    /// <c>library.db.broken-20261115-2130</c>. Returns that name, or "" when there was nothing to set aside.
    /// <para>May be asked twice (review 25 nov, 2.7): after "Back-up terugzetten" the backup can turn out to be damaged
    /// too, within the same second, or there is no library file at all any more. Neither is an error: a second file
    /// gets a number behind its name, and a library that is not there is simply not moved. Before, both threw, and
    /// "Back-up terugzetten" and "Leeg beginnen" kept failing.</para>
    /// </summary>
    public static string SetAside(string db, DateTime now)
    {
        SqliteConnection.ClearAllPools();                                  // a pooled connection would keep the file open
        string[] extras = { "-wal", "-shm", "-journal" };
        if (!File.Exists(db) && !extras.Any(e => File.Exists(db + e))) return "";
        var name = $"{db}.broken-{now:yyyyMMdd-HHmmss}";
        var aside = name;
        for (int n = 2; File.Exists(aside) || extras.Any(e => File.Exists(aside + e)); n++) aside = $"{name}-{n}";
        if (File.Exists(db)) File.Move(db, aside);
        foreach (var extra in extras)
            if (File.Exists(db + extra)) File.Move(db + extra, aside + extra, overwrite: true);
        return aside;
    }

    /// <summary>Puts a backup in place of a library that was set aside first (<see cref="SetAside"/>).</summary>
    public static void Restore(string db, string backup) => File.Copy(backup, db, overwrite: false);

    /// <summary>
    /// Makes a new backup when the last one is older than <paramref name="every"/>. The library is checked first
    /// (<c>PRAGMA quick_check</c>): a damaged library never replaces a good backup. The copy is written next to the
    /// backups and only renamed into place when it is complete, so a PC switched off halfway costs nothing. The previous
    /// backup is kept as <see cref="OlderBackupPath"/>. Runs on a background thread at low disk priority, so the music
    /// keeps priority; thanks to the write-ahead log the app goes on reading and writing meanwhile.
    /// </summary>
    public static BackupOutcome BackupIfDue(string db, TimeSpan every)
    {
        var bak = BackupPath(db);
        if (!File.Exists(db)) return BackupOutcome.NotDue;
        if (File.Exists(bak) && DateTime.UtcNow - File.GetLastWriteTimeUtc(bak) < every) return BackupOutcome.NotDue;

        var tmp = bak + ".tmp";
        using var lowPriority = BackgroundDiskPriority.Begin();
        try
        {
            // only reads; not opened read-only, because SQLite may need to create the write-ahead log's index file
            using (var src = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
            {
                src.Open();
                using (var mode = src.CreateCommand())
                {
                    // Without the write-ahead log (a network folder) this long read would block the app's writes for its
                    // whole length: then rather no daily backup.
                    mode.CommandText = "PRAGMA journal_mode";
                    if (!string.Equals(mode.ExecuteScalar() as string, "wal", StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Info($"No daily backup of {db}: the library cannot use a write-ahead log there");
                        return BackupOutcome.NotDue;
                    }
                }
                using (var check = src.CreateCommand())
                {
                    check.CommandText = "PRAGMA quick_check";
                    if (check.ExecuteScalar() as string != "ok")
                    {
                        Log.Error($"The library {db} is damaged; the existing backups are kept as they are");
                        return BackupOutcome.Damaged;
                    }
                }
                if (File.Exists(tmp)) File.Delete(tmp);
                using var dst = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = tmp, Pooling = false }.ToString());
                dst.Open();
                src.BackupDatabase(dst);
            }
            if (File.Exists(bak)) File.Move(bak, OlderBackupPath(db), overwrite: true);
            File.Move(tmp, bak);
            Log.Info($"Library backup made: {bak}");
            return BackupOutcome.Made;
        }
        catch (Exception ex)
        {
            Log.Warn($"Library backup failed ({db})", ex);
            try { File.Delete(tmp); } catch { }
            return BackupOutcome.Failed;
        }
    }

    /// <summary>Windows: lowers the disk (and CPU) priority of the current thread for a while. Elsewhere it does nothing.</summary>
    private sealed class BackgroundDiskPriority : IDisposable
    {
        private const int ModeBackgroundBegin = 0x00010000, ModeBackgroundEnd = 0x00020000;
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")] private static extern bool SetThreadPriority(IntPtr thread, int priority);

        private readonly bool _active;
        private BackgroundDiskPriority(bool active) => _active = active;

        public static BackgroundDiskPriority Begin()
        {
            if (!OperatingSystem.IsWindows()) return new(false);
            try { return new(SetThreadPriority(GetCurrentThread(), ModeBackgroundBegin)); } catch { return new(false); }
        }

        public void Dispose()
        {
            if (_active) try { SetThreadPriority(GetCurrentThread(), ModeBackgroundEnd); } catch { }
        }
    }
}
