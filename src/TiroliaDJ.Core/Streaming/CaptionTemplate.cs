namespace TiroliaDJ.Core.Streaming;

/// <summary>
/// Builds the "now playing" text sent to the stream server, e.g.
/// <c>DJ Hupeldupup draait nu live : $combine$</c>. Tokens are case-insensitive:
/// $combine$ (artist - title), $artist$, $title$, $album$, $genre$.
/// </summary>
public static class CaptionTemplate
{
    public const string Default = "$combine$";

    public static string Render(string? template, Track track)
    {
        if (string.IsNullOrWhiteSpace(template)) template = Default;
        var s = template;
        s = Replace(s, "$combine$", track.Display);
        s = Replace(s, "$artist$", track.Artist);
        s = Replace(s, "$title$", track.TitleShown);
        s = Replace(s, "$album$", track.Album);
        s = Replace(s, "$genre$", track.Genre);
        return s.Trim();
    }

    private static string Replace(string text, string token, string value)
        => text.Replace(token, value, StringComparison.OrdinalIgnoreCase);
}
