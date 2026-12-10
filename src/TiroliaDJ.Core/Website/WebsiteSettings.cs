using System.Net;
using TiroliaDJ.Core.Streaming;

namespace TiroliaDJ.Core.Website;

/// <summary>
/// The link with the station's website (<c>AppSettings.Website</c>). Off by default. Deliberately not part of
/// <see cref="StreamSettings"/>: everything there belongs to the connection, so changing it would reconnect the stream
/// on OK (<see cref="SettingsChanges"/>). The login token is never in here (and so never in <c>settings.json</c>, its
/// backup or a copy): it lives in <see cref="WebsiteTokenStore"/>. The password is never stored anywhere.
/// </summary>
public sealed class WebsiteSettings
{
    public const string DefaultBaseUrl = "https://www.tirolia-express.nl";

    /// <summary>Use the link: the "Website" menu, the request tile in the on-air bar and the window "Verzoekjes".</summary>
    public bool Enabled { get; set; }

    /// <summary>The website's address (https; only http://localhost for tests). Changing it discards the login.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    /// <summary>
    /// Send what is playing to the website's list of played songs while live to the station (USER 24 nov; on by
    /// default). Off: the title goes only to the stream server, and the website reads it from there itself every
    /// minute, as before the app could tell it (its cron takes over within 3 minutes of the last report).
    /// </summary>
    public bool SendNowPlaying { get; set; } = true;

    /// <summary>The user name of the last login (only to show and to fill in the login box again).</summary>
    public string AccountName { get; set; } = "";

    /// <summary>The DJ name the website gave at the last login or status (only to show).</summary>
    public string DjName { get; set; } = "";

    /// <summary>The website's number for the account of the last login (only to show and to log).</summary>
    public int Uid { get; set; }

    /// <summary>
    /// The station's own stream servers, as the website said in its last status (<c>stream.hosts</c>). Only a stream to
    /// one of these counts as "live for the station" (<see cref="StationHosts"/>), and only then is the website's address
    /// for the listener count used.
    /// </summary>
    public List<string> StreamHosts { get; set; } = new();

    /// <summary>Where the window "Verzoekjes" was, and whether it was open when the app closed.</summary>
    public WindowSpot? RequestsWindow { get; set; }

    /// <summary>Repairs a hand-edited or older section (called from <see cref="AppSettings.MigrateLegacy"/>).</summary>
    internal void Repair()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl)) BaseUrl = DefaultBaseUrl;
        AccountName ??= "";
        DjName ??= "";
        StreamHosts ??= new();
        StreamHosts.RemoveAll(string.IsNullOrWhiteSpace);
    }
}

/// <summary>The website address as the app uses it: https only (plain http only for this PC, for tests), no redirects.</summary>
public static class WebsiteAddress
{
    /// <summary>
    /// "www.tirolia-express.nl" or "https://www.tirolia-express.nl/" become "https://www.tirolia-express.nl"; a path is
    /// kept (a site in a subfolder). Null for anything that is not a usable address: another scheme, plain http to another
    /// PC, a user name or password in it, a query or a fragment.
    /// </summary>
    public static string? Normalize(string? typed)
    {
        var t = typed?.Trim() ?? "";
        if (t.Length == 0) return null;
        if (!t.Contains("://", StringComparison.Ordinal)) t = "https://" + t;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var u) || u.Host.Length == 0) return null;
        if (u.UserInfo.Length > 0 || u.Query.Length > 0 || u.Fragment.Length > 0) return null;
        if (u.Scheme == Uri.UriSchemeHttp) { if (!IsThisPc(u.Host)) return null; }
        else if (u.Scheme != Uri.UriSchemeHttps) return null;
        var path = u.AbsolutePath.TrimEnd('/');
        return $"{u.Scheme}://{u.Authority}{path}";
    }

    /// <summary>The address of one API script, e.g. <c>https://www.tirolia-express.nl/api/v1/status.php</c>.</summary>
    public static Uri Endpoint(string baseUrl, string script) => new(baseUrl.TrimEnd('/') + "/api/v1/" + script);

    /// <summary>Two addresses are the same website (after <see cref="Normalize"/>, case of the host ignored).</summary>
    public static bool Same(string? a, string? b)
    {
        var x = Normalize(a); var y = Normalize(b);
        return x != null && y != null && string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsThisPc(string host)
    {
        var h = host.Trim('[', ']');
        if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(h, out var ip) && IPAddress.IsLoopback(ip);
    }
}

/// <summary>
/// Which stream servers are the station's own. The website names them (<c>status.stream.hosts</c>); a server on this PC
/// or the home network never counts, also when the website were to list it. Used for the <c>live=1</c> report (the
/// website then shows "live via TiroliaDJ") and for the listener address the website gives.
/// </summary>
public static class StationHosts
{
    /// <summary>"Server-28.Stream-Server.nl." and "server-28.stream-server.nl" are the same; brackets of an IPv6 address are dropped.</summary>
    public static string Normalize(string? host)
    {
        var h = host?.Trim().TrimEnd('.').ToLowerInvariant() ?? "";
        if (h.Length > 1 && h[0] == '[' && h[^1] == ']') h = h[1..^1];
        return h;
    }

    /// <summary>The stream goes to one of the station's servers, and that server is not on this PC or the home network.</summary>
    public static bool IsStation(string? streamHost, IEnumerable<string>? hosts)
    {
        var h = Normalize(streamHost);
        if (h.Length == 0 || hosts == null || ListenerSource.IsLocalHost(h)) return false;
        return hosts.Any(x => Normalize(x) == h);
    }

    /// <summary>
    /// Tell the website "live" only while the stream is really on the air (<see cref="EncoderState.Live"/>, not while
    /// connecting or reconnecting) to one of the station's servers. Private listening at home, a test with LocalIcecast or
    /// a stream to another station is never reported.
    /// </summary>
    public static bool ReportLive(EncoderState state, string? streamHost, IEnumerable<string>? hosts) =>
        state == EncoderState.Live && IsStation(streamHost, hosts);
}
