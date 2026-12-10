using System.Globalization;
using TiroliaDJ.Core.Streaming;

namespace TiroliaDJ.Core.Website;

/// <summary>The request tile in the on-air bar: accent (the box is open) or grey, never amber or red.</summary>
public sealed record WebsiteTileLook(bool Accent, string Text, string? Sub);

/// <summary>
/// The texts the screens show about the website, in plain words (the website itself sends only codes). Kept out of
/// the windows so the rules can be tested; every method has a variant with the language as a parameter for the tests.
/// Website trouble is never a warning colour: the stream does not depend on the website.
/// </summary>
public static class WebsiteTexts
{
    public static WebsiteTileLook Tile(WebsiteSnapshot s) => Tile(s, Loc.I.Language);
    public static string StatusLine(WebsiteSnapshot s) => StatusLine(s, Loc.I.Language);
    public static string Error(WebsiteError e, TimeSpan? retryAfter = null) => Error(e, retryAfter, Loc.I.Language);
    public static string? Notice(WebsiteNotice? n) => Notice(n, Loc.I.Language);
    public static string When(long unixTime) => When(unixTime, DateTime.Now, Loc.I.Language);

    internal static WebsiteTileLook Tile(WebsiteSnapshot s, string lang)
    {
        string L(string key) => Loc.Lookup(lang, key);
        string F(string key, object arg) => string.Format(CultureInfo.CurrentCulture, L(key), arg);
        int n = s.NewCount;
        return s.State switch
        {
            WebsiteState.Connected when s.BoxOpen == true => new(true, n > 0 ? F("WebTileNew", n) : L("WebTileNone"), null),
            WebsiteState.Connected when s.BoxOpen == false => new(false, n > 0 ? F("WebTileClosedNew", n) : L("WebTileClosed"), null),
            WebsiteState.Connected or WebsiteState.Checking => new(false, L("WebTile"), L("WebTileSubChecking")),
            WebsiteState.NoRights => new(false, L("WebTile"), L("WebTileSubNoRights")),
            WebsiteState.NotLoggedIn => new(false, L("WebTile"), L("WebTileSubNotLoggedIn")),
            WebsiteState.Blocked => new(false, L("WebTile"), L(s.Problem switch
            {
                WebsiteError.EmailUnverified => "WebTileSubEmail",
                WebsiteError.IpBanned => "WebTileSubIpBanned",           // the internet address, not the account
                _ => "WebTileSubBlocked",
            })),
            WebsiteState.Disabled => new(false, L("WebTile"), L("WebTileSubDisabled")),
            WebsiteState.Unreachable => new(false, L("WebTile"), L(s.Problem == WebsiteError.WrongAddress ? "WebTileSubWrongAddress" : "WebTileSubUnreachable")),
            _ => new(false, L("WebTile"), L("WebTileSubOff")),
        };
    }

    /// <summary>One or two sentences on where the link stands (Settings > Website, and the window "Verzoekjes").</summary>
    internal static string StatusLine(WebsiteSnapshot s, string lang)
    {
        string L(string key) => Loc.Lookup(lang, key);
        string who = s.User?.Display is { Length: > 0 } d ? d : "?";
        return s.State switch
        {
            WebsiteState.Off => L(s.HasLogin ? "WebStateOffLoggedIn" : "WebStateOff"),
            WebsiteState.NotLoggedIn => L(s.Problem == WebsiteError.NotLoggedIn ? "WebStateLoggedOut" : "WebStateNotLoggedIn"),
            WebsiteState.Checking => L("WebStateChecking"),
            WebsiteState.Connected => string.Format(CultureInfo.CurrentCulture, L("WebStateConnected"), who),
            WebsiteState.NoRights => string.Format(CultureInfo.CurrentCulture, L("WebStateNoRights"), who),
            WebsiteState.Blocked => L(s.Problem switch
            {
                WebsiteError.EmailUnverified => "WebStateEmail",
                WebsiteError.IpBanned => "WebStateIpBanned",
                _ => "WebStateBlocked",
            }),
            WebsiteState.Disabled => L("WebStateDisabled"),
            _ => L(s.Problem == WebsiteError.WrongAddress ? "WebStateWrongAddress" : "WebStateUnreachable"),
        };
    }

    /// <summary>One sentence per error code of the website (and per kind of missing answer).</summary>
    internal static string Error(WebsiteError e, TimeSpan? retryAfter, string lang)
    {
        if (e == WebsiteError.TooManyAttempts)
        {
            // a login while another one from this connection is still running gets a few seconds: that is no
            // "te vaak geprobeerd", the DJ typed nothing wrong
            if (retryAfter is { } wait && wait <= TimeSpan.FromSeconds(10)) return Loc.Lookup(lang, "WebErrLoginBusy");
            // never "1 minuten"
            int minutes = (int)Math.Ceiling((retryAfter ?? TimeSpan.FromMinutes(15)).TotalMinutes);
            if (minutes <= 1) return Loc.Lookup(lang, "WebErrTooManyAttemptsMinute");
            return string.Format(CultureInfo.CurrentCulture, Loc.Lookup(lang, "WebErrTooManyAttempts"), minutes);
        }
        return Loc.Lookup(lang, ErrorKey(e));
    }

    internal static string ErrorKey(WebsiteError e) => e switch
    {
        WebsiteError.BadRequest => "WebErrBadRequest",
        WebsiteError.InvalidCredentials => "WebErrInvalidCredentials",
        WebsiteError.AccountBlocked => "WebErrAccountBlocked",
        WebsiteError.EmailUnverified => "WebErrEmailUnverified",
        WebsiteError.IpBanned => "WebErrIpBanned",
        WebsiteError.TooManyAttempts => "WebErrTooManyAttempts",
        WebsiteError.NotLoggedIn => "WebErrNotLoggedIn",
        WebsiteError.NoRights => "WebErrNoRights",
        WebsiteError.NotFound => "WebErrNotFound",
        WebsiteError.AlreadyHandled => "WebErrAlreadyHandled",
        WebsiteError.MethodNotAllowed => "WebErrMethodNotAllowed",
        WebsiteError.ServerError => "WebErrServerError",
        WebsiteError.ApiDisabled => "WebErrApiDisabled",
        WebsiteError.WrongAddress => "WebErrWrongAddress",
        WebsiteError.BadAnswer => "WebErrBadAnswer",
        WebsiteError.Unreachable => "WebErrUnreachable",
        WebsiteError.Timeout => "WebErrTimeout",
        _ => "WebErrUnknown",
    };

    /// <summary>What happened after the last action, e.g. "Het verzoekje van Truus was al afgehandeld door DJ Ben."</summary>
    internal static string? Notice(WebsiteNotice? n, string lang)
    {
        if (n == null) return null;
        string L(string key) => Loc.Lookup(lang, key);
        string F(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, L(key), args);
        var name = string.IsNullOrWhiteSpace(n.Name) ? L("WebSomeone") : n.Name;
        return n.Kind switch
        {
            WebsiteNoticeKind.AlreadyHandled => n.By.Length > 0 ? F("WebAlreadyHandled", name, n.By) : F("WebAlreadyHandledNoName", name),
            WebsiteNoticeKind.Gone => F("WebRequestGone", name),
            WebsiteNoticeKind.BoxFailed => F("WebBoxFailed", Error(n.Error, null, lang)),
            _ => F("WebActionFailed", Error(n.Error, null, lang)),
        };
    }

    /// <summary>When a request came in: "21:03" today, "gisteren 21:03", else "19-11 21:03".</summary>
    internal static string When(long unixTime, DateTime now, string lang)
    {
        if (unixTime <= 0) return "";
        var t = DateTimeOffset.FromUnixTimeSeconds(unixTime).ToLocalTime().DateTime;
        if (t.Date == now.Date) return t.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (t.Date == now.Date.AddDays(-1)) return string.Format(CultureInfo.CurrentCulture, Loc.Lookup(lang, "WebYesterday"), t.ToString("HH:mm", CultureInfo.InvariantCulture));
        return t.ToString("dd-MM HH:mm", CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// What a fresh status of the website changes in the settings (on the window's thread): the station's stream servers,
/// the listener address while it came from the website (<see cref="ListenerSettings.StatsUrlFromWebsite"/>; an address
/// the DJ typed is never touched), and the account's names.
/// </summary>
public static class WebsiteSync
{
    /// <summary>Returns true when something changed (and the settings should be saved).</summary>
    public static bool Apply(AppSettings s, WebsiteSnapshot snap)
    {
        if (snap.State is not (WebsiteState.Connected or WebsiteState.NoRights) || snap.Stream == null) return false;
        var web = s.Website ??= new WebsiteSettings();
        var listeners = s.Listeners ??= new ListenerSettings();
        bool changed = false;

        var hosts = snap.Stream.Hosts.Select(StationHosts.Normalize).Where(h => h.Length > 0).Distinct().ToList();
        if (!hosts.SequenceEqual(web.StreamHosts ?? new List<string>())) { web.StreamHosts = hosts; changed = true; }

        if (string.IsNullOrWhiteSpace(listeners.StatsUrl) || listeners.StatsUrlFromWebsite)
        {
            if (ListenerSource.NormalizeUrl(snap.Stream.StatusUrl) is { } url)
            {
                var mount = snap.Stream.Mount?.Trim() ?? "";
                if (url != listeners.StatsUrl || mount != listeners.Mount || !listeners.StatsUrlFromWebsite)
                {
                    listeners.StatsUrl = url; listeners.Mount = mount; listeners.StatsUrlFromWebsite = true;
                    changed = true;
                }
            }
        }

        if (snap.User is { } u)
        {
            if (u.Name.Length > 0 && u.Name != web.AccountName) { web.AccountName = u.Name; changed = true; }
            if (u.DjName != web.DjName) { web.DjName = u.DjName; changed = true; }
            if (u.Uid > 0 && u.Uid != web.Uid) { web.Uid = u.Uid; changed = true; }
        }
        return changed;
    }
}
