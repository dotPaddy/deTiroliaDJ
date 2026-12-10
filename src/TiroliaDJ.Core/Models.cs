namespace TiroliaDJ.Core;

public sealed class Track
{
    public long Id { get; set; }
    public string Path { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Title { get; set; } = "";
    public string Album { get; set; } = "";
    public string Genre { get; set; } = "";
    public double DurationSeconds { get; set; }
    public double Bpm { get; set; }
    public int Year { get; set; }
    /// <summary>Integrated loudness in LUFS once measured (null = not measured yet, 999 = could not be measured).</summary>
    public double? Lufs { get; set; }
    public double? PeakDb { get; set; }
    /// <summary>
    /// The song is a jingle: it lives in the library's category "Jingles" (or in a music folder of that name). Auto DJ never
    /// picks it, it never changes the stream title, and the history marks it (so a "now playing" push can skip it).
    /// </summary>
    public bool IsJingle { get; set; }

    /// <summary>The library keeps the title empty when the file has no title tag; for display the file name stands in.</summary>
    public string TitleShown => !string.IsNullOrWhiteSpace(Title) ? Title : System.IO.Path.GetFileNameWithoutExtension(Path);
    /// <summary>Artist and/or title tag missing: the track still needs to be filled in.</summary>
    public bool IsIncomplete => string.IsNullOrWhiteSpace(Artist) || string.IsNullOrWhiteSpace(Title);

    public string Display => string.IsNullOrWhiteSpace(Artist) ? TitleShown : $"{Artist} - {TitleShown}";
    public string DurationText => TimeFormat.Mmss(DurationSeconds);
    public override string ToString() => Display;
}

public sealed class Category
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public override string ToString() => Name;
}

public static class TimeFormat
{
    public static string Mmss(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0) seconds = 0;
        var t = TimeSpan.FromSeconds(seconds);
        return $"{(int)t.TotalMinutes}:{t.Seconds:00}";
    }
}
