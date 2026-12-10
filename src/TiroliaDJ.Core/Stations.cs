using System.Text.Json;
using TiroliaDJ.Core.Streaming;
using TiroliaDJ.Core.Website;

namespace TiroliaDJ.Core;

/// <summary>
/// One radio station the DJ streams to (USER 24 nov: a DJ may stream for two or three stations, of which one or none is
/// Tirolia-Express). A station holds everything that differs per station: the stream server (with the DJ's own user
/// name and password), the station details, the "now playing" title, the listener count and, for a Tirolia-Express
/// station, the link with the website. What belongs to the DJ and the PC (library, sound cards, microphone, sound,
/// jingles, look) is the same for every station. One station is in use at a time: <see cref="AppSettings.ActiveStation"/>.
/// </summary>
public sealed class StationProfile
{
    /// <summary>Never shown; tells the stations apart (also two with the same name).</summary>
    public string Id { get; set; } = NewId();

    /// <summary>The name on the tab in Settings and in the station list of the main window; "" = "Zender 1", "Zender 2" ...</summary>
    public string Name { get; set; } = "";

    public StreamSettings Stream { get; set; } = new();

    /// <summary>The listener count in the on-air bar. Not inside <see cref="Stream"/>: changing it must never reconnect.</summary>
    public ListenerSettings Listeners { get; set; } = new();

    /// <summary>
    /// The link with the Tirolia-Express website. <see cref="WebsiteSettings.Enabled"/> is "Dit is een
    /// Tirolia-Express-zender": only then is there a Website menu, a request tile, anything sent to the website, and the
    /// button that fetches the station's settings. Not inside <see cref="Stream"/> either: never a reason to reconnect.
    /// </summary>
    public WebsiteSettings Website { get; set; } = new();

    /// <summary>"Dit is een Tirolia-Express-zender".</summary>
    public bool IsTirolia => Website?.Enabled == true;

    public static string NewId() => Guid.NewGuid().ToString("N")[..12];

    /// <summary>The name to show; <paramref name="index"/> (0-based) numbers a station without a name.</summary>
    public string Label(int index) => string.IsNullOrWhiteSpace(Name) ? DefaultLabel(index) : Name.Trim();

    /// <summary>The name of a station that has none of its own: its station name (Settings > Zender), else "Zender 2".</summary>
    public string DefaultLabel(int index)
    {
        var n = Stream?.Name?.Trim() ?? "";
        return n.Length > 0 && n != new StreamSettings().Name ? n : Loc.T("StationN", index + 1);
    }

    /// <summary>An independent copy with the same id (the Settings window edits copies until OK).</summary>
    public StationProfile Copy()
    {
        var c = JsonSerializer.Deserialize<StationProfile>(JsonSerializer.Serialize(this))!;
        c.Repair();
        return c;
    }

    /// <summary>A copy that is a station of its own ("Kopie maken"): a new id, "(kopie)" behind the name.</summary>
    public StationProfile Duplicate(int index)
    {
        var c = Copy();
        c.Id = NewId();
        c.Name = Loc.T("StationCopyName", Label(index));
        c.Website.RequestsWindow = null;
        return c;
    }

    /// <summary>
    /// The station made from the settings of before the stations (one stream server, listener count and website
    /// link): nothing has to be filled in again. Its name is the stream's station name, unless that is still the
    /// default; a station with the website link on is called Tirolia-Express.
    /// </summary>
    internal static StationProfile FromOld(StreamSettings? stream, ListenerSettings? listeners, WebsiteSettings? website)
    {
        var p = new StationProfile { Stream = stream ?? new(), Listeners = listeners ?? new(), Website = website ?? new() };
        p.Repair();
        var name = p.Stream.Name?.Trim() ?? "";
        p.Name = name.Length > 0 && name != new StreamSettings().Name ? name : p.IsTirolia ? "Tirolia-Express" : "";
        return p;
    }

    /// <summary>Repairs a hand-edited or older station (called from <see cref="AppSettings.MigrateLegacy"/>).</summary>
    internal void Repair()
    {
        if (string.IsNullOrWhiteSpace(Id)) Id = NewId();
        Name ??= "";
        Stream ??= new();
        Listeners ??= new();
        Listeners.StatsUrl ??= "";
        Listeners.Mount ??= "";
        Website ??= new();
        Website.Repair();
    }
}

/// <summary>One line of "this changes": the field (a <see cref="Loc"/> key), what it is now and what it becomes.</summary>
public sealed record StationChange(string Field, string Now, string Becomes);

/// <summary>
/// "Instellingen ophalen van Tirolia-Express" (USER 24 nov): the defaults of the website overwrite what the station has,
/// after the DJ saw what changes. The user name and password of the stream server are never touched (each DJ has an
/// Icecast account of his own), and neither is anything outside the station. A value the website does not give stays.
/// </summary>
public static class StationDefaults
{
    /// <summary>What <see cref="Apply"/> would change, in the order of the Settings window; empty = nothing differs.</summary>
    public static IReadOnlyList<StationChange> Changes(StationProfile p, WebsiteStation w)
    {
        var list = new List<StationChange>();
        var s = p.Stream;
        void Add(string field, string now, string becomes) { if (now != becomes) list.Add(new StationChange(field, now, becomes)); }
        static string Shown(string? v) => string.IsNullOrWhiteSpace(v) ? Loc.T("StationEmpty") : v.Trim();
        static string Num(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (w.Kind is { } kind) Add("ServerType", KindName(s.Kind), KindName(kind));
        if (w.Host is { } host && !string.Equals(host, s.Host?.Trim(), StringComparison.OrdinalIgnoreCase)) list.Add(new("Host", Shown(s.Host), host));
        if (w.Port is { } port) Add("Port", Num(s.Port), Num(port));
        if (w.Mount is { } mount) Add("Mount", Shown(s.Mount), mount);
        if (w.StreamId is { } sid) Add("Sid", Num(s.StreamId), Num(sid));
        if (w.Bitrate is { } bitrate) Add("Bitrate", Num(s.Bitrate), Num(bitrate));
        if (w.Name is { } name) Add("StationName", Shown(s.Name), name);
        if (w.Description is { } description) Add("Description", Shown(s.Description), description);
        if (w.Genre is { } genre) Add("Genre", Shown(s.Genre), genre);
        if (w.Url is { } url) Add("Website", Shown(s.Url), url);
        if (w.Public is { } pub) Add("PublicList", Loc.T(s.Public ? "StationYes" : "StationNo"), Loc.T(pub ? "StationYes" : "StationNo"));
        if (w.Caption is { } caption) Add("Caption", Shown(s.CaptionTemplate), caption);
        if (w.TitleCharacters is { } chars) Add("TitleChars", CharsName(s.TitleCharacters), CharsName(chars));
        // the listener count: an address the DJ typed makes way for the website's (status.php brings it)
        if (!string.IsNullOrWhiteSpace(p.Listeners.StatsUrl) && !p.Listeners.StatsUrlFromWebsite)
            list.Add(new("StationListeners", p.Listeners.StatsUrl.Trim(), Loc.T("StationFromWebsite")));
        return list;
    }

    /// <summary>Writes the website's values into the station (only those it gives); never the user name or password.</summary>
    public static void Apply(StationProfile p, WebsiteStation w)
    {
        var s = p.Stream;
        if (w.Kind is { } kind) s.Kind = kind;
        if (w.Host is { } host) s.Host = host;
        if (w.Port is { } port) s.Port = port;
        if (w.Mount is { } mount) s.Mount = mount;
        if (w.StreamId is { } sid) s.StreamId = sid;
        if (w.Bitrate is { } bitrate) s.Bitrate = bitrate;
        if (w.Name is { } name) s.Name = name;
        if (w.Description is { } description) s.Description = description;
        if (w.Genre is { } genre) s.Genre = genre;
        if (w.Url is { } url) s.Url = url;
        if (w.Public is { } pub) s.Public = pub;
        if (w.Caption is { } caption) s.CaptionTemplate = caption;
        if (w.TitleCharacters is { } chars) s.TitleCharacters = chars;
        if (!string.IsNullOrWhiteSpace(p.Listeners.StatsUrl) && !p.Listeners.StatsUrlFromWebsite)
        {
            p.Listeners.StatsUrl = ""; p.Listeners.Mount = "";       // "" = from the website again, at the next status
        }
    }

    private static string KindName(ServerKind k) => k switch { ServerKind.Shoutcast1 => "Shoutcast v1", ServerKind.Shoutcast2 => "Shoutcast v2", _ => "Icecast 2" };

    private static string CharsName(TitleCharacters c) => Loc.T(c == TitleCharacters.SimpleCharacters ? "TitleCharsSimple" : "TitleCharsAll");
}
