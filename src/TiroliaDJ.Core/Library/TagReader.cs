namespace TiroliaDJ.Core.Library;

public static class TagReader
{
    public static Track Read(string path)
    {
        var t = new Track { Path = path };
        try
        {
            using var f = TagLib.File.Create(path);
            var tag = f.Tag;
            t.Artist = tag.FirstPerformer ?? "";
            t.Title = tag.Title ?? "";
            t.Album = tag.Album ?? "";
            t.Genre = tag.FirstGenre ?? "";
            t.Bpm = tag.BeatsPerMinute;
            t.Year = (int)tag.Year;
            t.DurationSeconds = f.Properties.Duration.TotalSeconds;
        }
        catch { /* unreadable tags: keep filename as title */ }
        return t;
    }

    /// <summary>Embedded cover art bytes, or null.</summary>
    public static byte[]? ReadCover(string path)
    {
        try
        {
            using var f = TagLib.File.Create(path);
            var pic = f.Tag.Pictures.FirstOrDefault();
            return pic?.Data.Data;
        }
        catch { return null; }
    }
}
