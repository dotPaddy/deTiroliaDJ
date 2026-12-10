using System.Globalization;

namespace TiroliaDJ.Core.Library;

/// <summary>A tag change. A null field is left as it is; an empty string clears the field (year/bpm 0 clears).</summary>
public sealed record TagEdit(string? Artist = null, string? Title = null, string? Album = null, string? Genre = null,
                             int? Year = null, double? Bpm = null)
{
    public bool IsEmpty => Artist == null && Title == null && Album == null && Genre == null && Year == null && Bpm == null;

    /// <summary>Applies the change to an in-memory track so lists and decks show it without a reload.</summary>
    public void ApplyTo(Track t)
    {
        if (Artist != null) t.Artist = Artist;
        if (Title != null) t.Title = Title;
        if (Album != null) t.Album = Album;
        if (Genre != null) t.Genre = Genre;
        if (Year != null) t.Year = Year.Value;
        if (Bpm != null) t.Bpm = Bpm.Value;
    }
}

/// <summary>Helpers around a tag edit.</summary>
public static class TagEdits
{
    /// <summary>
    /// Tells whether another object is one of the edited songs: by its number in the library, or, for a song that is
    /// not in the library (number 0: dropped in from a folder), by its file. Before 25 nov such a song matched every
    /// other song without a number, and all of them got the new tags on the screen (review 2.4).
    /// </summary>
    public static Func<Track, bool> SameSong(IReadOnlyList<Track> edited)
    {
        var ids = edited.Where(t => t.Id > 0).Select(t => t.Id).ToHashSet();
        var paths = new HashSet<string>(edited.Select(t => t.Path), Audio.JingleCache.PathComparer);
        return t => t.Id > 0 ? ids.Contains(t.Id) || paths.Contains(t.Path) : paths.Contains(t.Path);
    }
}

/// <summary>
/// The values shown in the tag editor for a selection: a value when all selected tracks share it, otherwise null
/// (shown empty with a "different" hint). <see cref="ToEdit"/> turns what the user typed into the change to apply.
/// </summary>
public sealed record TagForm(string? Artist, string? Title, string? Album, string? Genre, int? Year, double? Bpm)
{
    public static TagForm Of(IReadOnlyList<Track> tracks)
    {
        if (tracks.Count == 0) return new TagForm(null, null, null, null, null, null);
        string? Common(Func<Track, string> get) { var first = get(tracks[0]); return tracks.All(t => get(t) == first) ? first : null; }
        int? year = tracks.All(t => t.Year == tracks[0].Year) ? tracks[0].Year : null;
        double? bpm = tracks.All(t => t.Bpm == tracks[0].Bpm) ? tracks[0].Bpm : null;
        return new TagForm(Common(t => t.Artist), Common(t => t.Title), Common(t => t.Album), Common(t => t.Genre), year, bpm);
    }

    /// <summary>
    /// A field changes only when the typed text differs from what the form showed. Leaving a "different" field
    /// empty keeps every track's own value; typing a value sets it for all selected tracks.
    /// </summary>
    public TagEdit ToEdit(string artist, string title, string album, string genre, string year, string bpm, out bool invalid)
    {
        invalid = false;
        string? Text(string typed, string? initial) { typed = typed.Trim(); return typed == (initial ?? "") ? null : typed; }

        int? newYear = null;
        year = year.Trim();
        if (year.Length == 0) { if (Year is > 0) newYear = 0; }                       // had a value, now blank: clear
        else if (int.TryParse(year, NumberStyles.None, CultureInfo.InvariantCulture, out var y) && y is >= 1 and <= 9999)
        { if (y != Year) newYear = y; }
        else invalid = true;

        double? newBpm = null;
        bpm = bpm.Trim();
        if (bpm.Length == 0) { if (Bpm is > 0) newBpm = 0; }
        // "124,5" and "124.5" both mean the same, whatever the language of Windows is (review 25 nov, 2.4): with English
        // settings the comma was refused. A BPM never has a thousands separator.
        else if (double.TryParse(bpm.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var b) && b is > 0 and <= 999)
        { if (Math.Abs(b - (Bpm ?? -1)) > 0.0001) newBpm = b; }
        else invalid = true;

        return new TagEdit(Text(artist, Artist), Text(title, Title), Text(album, Album), Text(genre, Genre), newYear, newBpm);
    }
}

/// <summary>
/// Writes tag changes into the audio file itself (ID3 for mp3 and the equivalent for other formats).
/// <para>Never in the file itself (review 25 nov, 2.4): the tags go into a copy next to it, and the copy takes the
/// place of the song in one rename. A power cut or a full disk half-way leaves the song as it was. Only where no file
/// may be made in that folder (rights on a network share) is the file itself written, as before.</para>
/// </summary>
public static class TagWriter
{
    /// <summary>Behind the name of the copy that is written: not a music file, so a scan never takes it for a song.</summary>
    internal const string TempSuffix = ".tiroliadj-tmp";

    public static void Write(string path, TagEdit edit)
    {
        var tmp = path + TempSuffix;
        // the kind of file comes from the song's own name: the copy has another ending
        var kind = "taglib/" + Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        RemoveCopy(tmp);                                           // left behind by a power cut
        // first: may this song be changed at all? Read-only, or held by another program (being measured, pre-listened):
        // that is known here, with its real cause, before a copy is made for nothing
        Briefly(() => { using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) { } });
        try { File.Copy(path, tmp, overwrite: true); }
        catch (UnauthorizedAccessException) when (File.Exists(path))
        {
            Apply(path, kind, edit);                               // no file may be made here: in the file itself
            return;
        }
        try
        {
            Apply(tmp, kind, edit);
            using (var fs = new FileStream(tmp, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) fs.Flush(flushToDisk: true);
            try { Briefly(() => File.Move(tmp, path, overwrite: true)); }
            // Windows says "access denied" when another program opened the song in the meantime: it is in use
            catch (UnauthorizedAccessException ex) when (File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
            {
                throw new IOException(ex.Message, SharingViolation);
            }
        }
        catch (Exception)
        {
            RemoveCopy(tmp);
            throw;
        }
    }

    /// <summary>
    /// A virus scanner, a backup or a sync program may hold a file for a moment (it looks at every new or changed
    /// file): three tries, 150 ms apart, before the DJ is told the song is in use. A file that is not there is not
    /// tried again.
    /// </summary>
    private static void Briefly(Action action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { action(); return; }
            catch (Exception ex) when (attempt < 3 && ex is IOException or UnauthorizedAccessException
                                       && ex is not FileNotFoundException and not DirectoryNotFoundException)
            {
                Thread.Sleep(150);
            }
        }
    }

    /// <summary>The Windows error "the file is in use by another process", as an HRESULT.</summary>
    private const int SharingViolation = unchecked((int)0x80070020);

    private static void Apply(string path, string kind, TagEdit edit)
    {
        using var f = TagLib.File.Create(path, kind, TagLib.ReadStyle.Average);
        var tag = f.Tag;
        if (edit.Artist != null) tag.Performers = edit.Artist.Length == 0 ? Array.Empty<string>() : new[] { edit.Artist };
        if (edit.Title != null) tag.Title = edit.Title.Length == 0 ? null : edit.Title;
        if (edit.Album != null) tag.Album = edit.Album.Length == 0 ? null : edit.Album;
        if (edit.Genre != null) tag.Genres = edit.Genre.Length == 0 ? Array.Empty<string>() : new[] { edit.Genre };
        if (edit.Year != null) tag.Year = (uint)Math.Max(0, edit.Year.Value);
        if (edit.Bpm != null) tag.BeatsPerMinute = (uint)Math.Max(0, Math.Round(edit.Bpm.Value));
        f.Save();
    }

    /// <summary>Removes the copy, also the copy of a read-only song (it took that mark along); never throws.</summary>
    private static void RemoveCopy(string tmp)
    {
        try
        {
            if (!File.Exists(tmp)) return;
            File.SetAttributes(tmp, FileAttributes.Normal);
            File.Delete(tmp);
        }
        catch (Exception) { }
    }
}

/// <summary>
/// What an edit did. <see cref="InDeck"/>: songs that sit in a deck, where the file was left alone on purpose (the deck
/// holds it open); the library has the new tags.
/// </summary>
public sealed record TagEditResult(int Updated, int FilesWritten, IReadOnlyList<(string Path, string Error)> Failures)
{
    public IReadOnlyList<string> InDeck { get; init; } = Array.Empty<string>();
}

public static class TagEditor
{
    /// <summary>
    /// Updates the library and, if asked, the files too. The library is always updated first; a file that cannot be
    /// written (read-only, in use, drive gone) is reported but never undoes the library edit and never stops the rest.
    /// A song in a deck (<paramref name="inDeck"/>, by path) is not written into: the deck holds its file open, on
    /// Windows the write would fail anyway, and nothing may pull a file from under a deck that plays.
    /// Slow on network drives, so call it off the UI thread.
    /// </summary>
    public static TagEditResult Apply(LibraryDb db, IReadOnlyList<Track> tracks, TagEdit edit, bool writeFiles,
                                      IReadOnlyCollection<string>? inDeck = null)
    {
        var ids = tracks.Where(t => t.Id > 0).Select(t => t.Id).Distinct().ToList();
        int updated = db.UpdateTags(ids, edit);

        int written = 0;
        var failures = new List<(string, string)>();
        var skipped = new List<string>();
        if (writeFiles)
        {
            var busy = new HashSet<string>(inDeck ?? Array.Empty<string>(), Audio.JingleCache.PathComparer);
            foreach (var t in tracks.DistinctBy(t => t.Path))
            {
                if (busy.Contains(t.Path)) { skipped.Add(t.Path); continue; }
                try
                {
                    TagWriter.Write(t.Path, edit);
                    TrackFileInfoReader.Forget(t.Path);               // the info card reads the file again
                    var fi = new FileInfo(t.Path);
                    db.SetFileStamp(t.Id, fi.Length, fi.LastWriteTimeUtc.Ticks);   // our own change must not look like an outside edit
                    written++;
                }
                catch (Exception ex) { failures.Add((t.Path, Reason(ex))); }
            }
        }
        return new TagEditResult(updated, written, failures) { InDeck = skipped };
    }

    /// <summary>Why a file could not be written, in the DJ's language where the cause is a known one.</summary>
    internal static string Reason(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException => Loc.T("TagFileGone"),
        UnauthorizedAccessException => Loc.T("TagFileReadOnly"),
        IOException when IsInUse(ex) => Loc.T("TagFileBusy"),
        _ => ex.Message,
    };

    /// <summary>
    /// "In use by another program". Windows reports a sharing or a lock violation (32, 33). On Linux and macOS .NET locks
    /// with flock and puts its error number in the exception: EWOULDBLOCK, 11 on Linux and 35 on macOS. Before, only the
    /// Windows numbers were known here and a DJ on Linux got the English text of the system (second look by the reviewer).
    /// </summary>
    internal static bool IsInUse(Exception ex) =>
        OperatingSystem.IsWindows() ? (ex.HResult & 0xFFFF) is 32 or 33
        : OperatingSystem.IsMacOS() ? ex.HResult == 35
        : ex.HResult == 11;
}
