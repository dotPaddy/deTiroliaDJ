namespace TiroliaDJ.Core.Streaming;

public enum ServerKind { Icecast, Shoutcast1, Shoutcast2 }

/// <summary>
/// Which characters the "now playing" text may hold (USER 24 nov). <see cref="AllCharacters"/>: the text goes out as it
/// is, in UTF-8, so "Dvořák" stays "Dvořák". <see cref="SimpleCharacters"/>: kept within Latin-1 for an older server
/// that cannot show more ("Dvořák" becomes "Dvorák", "Don’t" becomes "Don't"). The website gets the same text as the
/// stream server either way.
/// </summary>
public enum TitleCharacters { AllCharacters, SimpleCharacters }

public sealed class StreamSettings
{
    public ServerKind Kind { get; set; } = ServerKind.Icecast;
    public string Host { get; set; } = "localhost";
    /// <summary>Icecast: server port. Shoutcast: the listener port (the source port used is Port + 1).</summary>
    public int Port { get; set; } = 8000;
    public string Mount { get; set; } = "/stream";
    public string User { get; set; } = "source";
    public string Password { get; set; } = "";
    public int Bitrate { get; set; } = 128;
    public string Name { get; set; } = "TiroliaDJ Radio";
    public string Genre { get; set; } = "Various";
    public string Description { get; set; } = "";
    /// <summary>Text shown as "now playing"; see <see cref="CaptionTemplate"/>.</summary>
    public string CaptionTemplate { get; set; } = Streaming.CaptionTemplate.Default;
    /// <summary>All characters (UTF-8) or only simple ones (Latin-1); see <see cref="TitleCharacters"/>.</summary>
    public TitleCharacters TitleCharacters { get; set; } = TitleCharacters.AllCharacters;
    public string Url { get; set; } = "";
    public bool Public { get; set; }
    /// <summary>Shoutcast v2 stream id (sid).</summary>
    public int StreamId { get; set; } = 1;
}
