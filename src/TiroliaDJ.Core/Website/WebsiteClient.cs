using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using TiroliaDJ.Core.Streaming;

namespace TiroliaDJ.Core.Website;

/// <summary>
/// What went wrong with a call to the website. The website sends only a code (<c>{"ok":false,"error":"…"}</c>); the
/// app has its own texts for each (<see cref="WebsiteTexts"/>). The last four mean the answer did not come from the
/// website's API at all.
/// </summary>
public enum WebsiteError
{
    None,
    /// <summary>400 <c>bad_request</c>: a field is missing or not allowed.</summary>
    BadRequest,
    /// <summary>401 <c>invalid_credentials</c>: user name or password wrong (login only).</summary>
    InvalidCredentials,
    /// <summary>403 <c>account_blocked</c>: the account is blocked (the login is kept; it works again after an unblock).</summary>
    AccountBlocked,
    /// <summary>403 <c>email_unverified</c>: the e-mail address of the account has not been confirmed yet.</summary>
    EmailUnverified,
    /// <summary>403 <c>ip_banned</c>: the website refuses this internet address.</summary>
    IpBanned,
    /// <summary>429 <c>too_many_attempts</c>: too many logins from here; wait <c>Retry-After</c> seconds.</summary>
    TooManyAttempts,
    /// <summary>401 <c>not_logged_in</c>: the login is no longer valid (logged out, new password, expired).</summary>
    NotLoggedIn,
    /// <summary>403 <c>no_rights</c>: this account may not use the request box.</summary>
    NoRights,
    /// <summary>404 <c>not_found</c>: the request does not exist.</summary>
    NotFound,
    /// <summary>409 <c>already_handled</c>: another DJ handled the request first (see <c>HandledBy</c>).</summary>
    AlreadyHandled,
    /// <summary>405 <c>method_not_allowed</c>.</summary>
    MethodNotAllowed,
    /// <summary>500 <c>server_error</c>.</summary>
    ServerError,
    /// <summary>503 <c>api_disabled</c>: the website switched the link off for now.</summary>
    ApiDisabled,
    /// <summary>An error code this version of TiroliaDJ does not know.</summary>
    UnknownCode,
    /// <summary>A redirect (3xx), or no API at this address (404 without the API's answer): the address is not right.</summary>
    WrongAddress,
    /// <summary>An answer that is not the API's JSON (an error page, a ban text, a cut-off answer).</summary>
    BadAnswer,
    /// <summary>No connection (no internet, unknown name, refused, a certificate problem) or the server failed (5xx).</summary>
    Unreachable,
    /// <summary>No answer in time.</summary>
    Timeout,
}

/// <summary>
/// The outcome of one call: the value on success, else the error with what the log needs. <see cref="Detail"/> never
/// contains the token or the password.
/// </summary>
public sealed record WebsiteResult<T>(T? Value, WebsiteError Error, int HttpStatus, string Code, string Detail)
{
    public bool Ok => Error == WebsiteError.None;
    /// <summary>How long to wait before trying again (429 and 503 with <c>Retry-After</c>).</summary>
    public TimeSpan? RetryAfter { get; init; }
    /// <summary>409 <c>already_handled</c>: the DJ who handled it (<c>by</c>) and how (<c>status</c>: ok or del).</summary>
    public string? HandledBy { get; init; }
    public string? HandledStatus { get; init; }

    internal static WebsiteResult<T> Success(T value, int http) => new(value, WebsiteError.None, http, "", "");
    internal static WebsiteResult<T> Fail(WebsiteError error, int http, string code, string detail) => new(default, error, http, code, detail);

    /// <summary>The same failure for another kind of value.</summary>
    public WebsiteResult<TOther> As<TOther>() =>
        new(default, Error, HttpStatus, Code, Detail) { RetryAfter = RetryAfter, HandledBy = HandledBy, HandledStatus = HandledStatus };
}

/// <summary>A login: the account number and the token for later calls. <see cref="ToString"/> hides the token.</summary>
public sealed record WebsiteLogin(int Uid, string Token, string Name, string DjName)
{
    public override string ToString() => $"WebsiteLogin {{ Uid = {Uid}, Name = {Name}, DjName = {DjName}, Token = (hidden) }}";
}

public sealed record WebsiteUser(int Uid, string Name, string DjName)
{
    /// <summary>The DJ name when there is one, else the user name.</summary>
    public string Display => string.IsNullOrWhiteSpace(DjName) ? Name : DjName;
}

/// <summary>Where the station's listener count is read, and which stream servers are the station's (<c>status.stream</c>).</summary>
public sealed record WebsiteStream(string StatusUrl, string Mount, IReadOnlyList<string> Hosts);

/// <summary>The answer of <c>status.php</c>.</summary>
public sealed record WebsiteStatus(
    int Api, long ServerTime, WebsiteUser User, bool MayUseRequests, bool MayNowPlaying,
    bool? BoxOpen, int OpenRequests, long NewestVid, WebsiteStream Stream);

/// <summary>One open request, as plain text (the website already removed markup and decoded entities). No IP address.</summary>
public sealed record WebsiteRequest(long Vid, long Time, string Name, string Song1, string Song2, string Message);

/// <summary>The answer of <c>requests.php</c>: the box status and the open requests, oldest first.</summary>
public sealed record WebsiteRequestList(bool? BoxOpen, IReadOnlyList<WebsiteRequest> Requests);

/// <summary>The answer of <c>verzoekbox.php</c>: whether the request box is open now.</summary>
public sealed record WebsiteBox(bool Open);

/// <summary>The answer of <c>nowplaying.php</c>: written to the website's list, or not and why (<c>duplicate</c>, <c>not_a_song</c>).</summary>
public sealed record WebsiteNowPlaying(bool Recorded, string Reason);

/// <summary>
/// The station defaults of Tirolia-Express (<c>GET station.php</c>, filled in by an admin at Beheer > TiroliaDJ). A value
/// is null when the website does not give it, or gives one the app cannot use: then the DJ's own value stays. There is
/// never a user name or password: each DJ has an Icecast account of his own and types it himself (USER 24 nov).
/// </summary>
public sealed record WebsiteStation(
    string DjName, ServerKind? Kind, string? Host, int? Port, string? Mount, int? StreamId, int? Bitrate,
    string? Name, string? Genre, string? Description, string? Url, bool? Public, string? Caption, TitleCharacters? TitleCharacters)
{
    /// <summary>The website gives nothing (nobody filled anything in yet).</summary>
    public bool IsEmpty => Kind == null && Host == null && Port == null && Mount == null && StreamId == null && Bitrate == null &&
                           Name == null && Genre == null && Description == null && Url == null && Public == null && Caption == null &&
                           TitleCharacters == null;
}

/// <summary>A call that only answers "done" (<c>logout.php</c>, <c>request.php</c>).</summary>
public sealed record WebsiteDone
{
    public static readonly WebsiteDone Instance = new();
}

/// <summary>
/// Talks to the website's API v1 (<c>/api/v1/</c>), exactly as the contract in the build spec says: GET, or POST with a
/// form; JSON back; the login token in the header <c>X-TiroliaDJ-Auth</c>. One shared <see cref="HttpClient"/> for
/// the whole app; redirects are never followed (a redirect means a wrong address, and must not carry the token or the
/// password elsewhere); 10 s per call, 20 s for the login (the website may slow down logins on purpose). Every call is
/// meant to run on a background task: nothing here may ever be awaited by the audio, the stream or the window.
/// </summary>
public sealed class WebsiteClient : IDisposable
{
    /// <summary>The list of up to 200 requests with messages stays far below this; it stops a wrong address early.</summary>
    private const int MaxAnswerBytes = 2 * 1024 * 1024;

    private static readonly Lazy<HttpClient> SharedClient = new(() => NewClient(CreateHandler(), disposeHandler: true));

    /// <summary>
    /// The connection settings of the real client (tests check them). Never follow a redirect: .NET would drop only the
    /// <c>Authorization</c> header and send <c>X-TiroliaDJ-Auth</c> on to the other address (after a 307 or 308 even a
    /// login's form with the password). No cookies: the app logs in with its own token, never with a browser session.
    /// </summary>
    internal static SocketsHttpHandler CreateHandler() => new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),      // a website that moves to another server is found again
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
    };

    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public WebsiteClient() : this(null) { }

    /// <summary>Tests pass a fake website.</summary>
    internal WebsiteClient(HttpMessageHandler? handler)
    {
        _ownsClient = handler != null;
        _http = handler == null ? SharedClient.Value : NewClient(handler, disposeHandler: false);
    }

    private static HttpClient NewClient(HttpMessageHandler handler, bool disposeHandler)
    {
        var http = new HttpClient(handler, disposeHandler) { Timeout = Timeout.InfiniteTimeSpan };   // each call has its own limit
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return http;
    }

    /// <summary>
    /// <c>TiroliaDJ/1.0.0 (Windows)</c> or <c>(Linux)</c>: the website shows the device as "TiroliaDJ · Windows". No
    /// browser names in it, so it is never taken for a browser.
    /// </summary>
    public static string UserAgent { get; } = $"TiroliaDJ/{AppVersion()} ({(OperatingSystem.IsWindows() ? "Windows" : "Linux")})";

    private static string AppVersion()
    {
        var v = typeof(WebsiteClient).Assembly.GetName().Version;
        return v == null ? "1.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    /// <summary>How long one call may take (tests use a short one).</summary>
    internal TimeSpan CallTimeout { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>How long the login may take: the website may delay a login on purpose (brute-force protection).</summary>
    internal TimeSpan LoginTimeout { get; set; } = TimeSpan.FromSeconds(20);

    // ------------------------------------------------------------------ the eight calls of API v1

    /// <summary><c>POST login.php</c> with <c>username</c> and <c>password</c>. The password goes only into this request.</summary>
    public Task<WebsiteResult<WebsiteLogin>> LoginAsync(string baseUrl, string username, string password, CancellationToken ct = default) =>
        SendAsync(baseUrl, "login.php", null, Form(("username", username ?? ""), ("password", password ?? "")), LoginTimeout, ParseLogin, ct);

    /// <summary><c>POST logout.php</c>: the website deletes this login (only this one).</summary>
    public Task<WebsiteResult<WebsiteDone>> LogoutAsync(WebsiteToken token, CancellationToken ct = default) =>
        SendAsync(token.BaseUrl, "logout.php", token, Form(), CallTimeout, _ => WebsiteDone.Instance, ct);

    /// <summary><c>GET status.php</c>, with <c>?live=1</c> only when the caller decided the stream is live for the station.</summary>
    public Task<WebsiteResult<WebsiteStatus>> StatusAsync(WebsiteToken token, bool live, CancellationToken ct = default) =>
        SendAsync(token.BaseUrl, live ? "status.php?live=1" : "status.php", token, null, CallTimeout, ParseStatus, ct);

    /// <summary><c>POST verzoekbox.php</c> with <c>status=open|closed</c>; the answer is the box status now.</summary>
    public Task<WebsiteResult<WebsiteBox>> SetBoxAsync(WebsiteToken token, bool open, CancellationToken ct = default) =>
        SendAsync(token.BaseUrl, "verzoekbox.php", token, Form(("status", open ? "open" : "closed")), CallTimeout,
                  j => new WebsiteBox(BoxStatus(Obj(j, "verzoekbox")) ?? open), ct);

    /// <summary><c>GET requests.php</c>: the open requests, oldest first.</summary>
    public Task<WebsiteResult<WebsiteRequestList>> RequestsAsync(WebsiteToken token, CancellationToken ct = default) =>
        SendAsync(token.BaseUrl, "requests.php", token, null, CallTimeout, ParseRequests, ct);

    /// <summary><c>POST request.php</c> with <c>vid</c> and <c>action=ok</c> (approve) or <c>action=del</c> (reject).</summary>
    public Task<WebsiteResult<WebsiteDone>> HandleRequestAsync(WebsiteToken token, long vid, bool approve, CancellationToken ct = default) =>
        SendAsync(token.BaseUrl, "request.php", token,
                  Form(("vid", vid.ToString(CultureInfo.InvariantCulture)), ("action", approve ? "ok" : "del")), CallTimeout, _ => WebsiteDone.Instance, ct);

    /// <summary>
    /// <c>POST nowplaying.php</c> with <c>title</c> (the stream title, exactly as the stream server gets it) and
    /// <c>listeners</c> (0 when the count is not known). The website writes it to its list of played songs; a repeat of
    /// the newest one is not written twice (<see cref="WebsiteNowPlaying.Recorded"/> false, reason <c>duplicate</c>).
    /// </summary>
    public Task<WebsiteResult<WebsiteNowPlaying>> NowPlayingAsync(WebsiteToken token, string title, int listeners, CancellationToken ct = default) =>
        SendAsync(token.BaseUrl, "nowplaying.php", token,
                  Form(("title", title ?? ""), ("listeners", Math.Max(0, listeners).ToString(CultureInfo.InvariantCulture))), CallTimeout,
                  j => new WebsiteNowPlaying(j.TryGetProperty("recorded", out var rec) && rec.ValueKind == JsonValueKind.True, Str(j, "reason")), ct);

    /// <summary><c>GET station.php</c>: the station defaults of Tirolia-Express, only when the DJ asks for them.</summary>
    public Task<WebsiteResult<WebsiteStation>> StationAsync(WebsiteToken token, CancellationToken ct = default) =>
        SendAsync(token.BaseUrl, "station.php", token, null, CallTimeout, ParseStation, ct);

    // ------------------------------------------------------------------ one call

    private static FormUrlEncodedContent Form(params (string Key, string Value)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));   // application/x-www-form-urlencoded

    private async Task<WebsiteResult<T>> SendAsync<T>(string baseUrl, string script, WebsiteToken? auth, HttpContent? form,
        TimeSpan timeout, Func<JsonElement, T?> parse, CancellationToken ct) where T : class
    {
        using (form)
        {
            if (WebsiteAddress.Normalize(baseUrl) is not { } root)
                return WebsiteResult<T>.Fail(WebsiteError.WrongAddress, 0, "", "not a usable website address (https only)");
            var url = WebsiteAddress.Endpoint(root, script);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                using var request = new HttpRequestMessage(form == null ? HttpMethod.Get : HttpMethod.Post, url) { Content = form };
                if (auth != null) request.Headers.TryAddWithoutValidation("X-TiroliaDJ-Auth", auth.Header);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                int http = (int)response.StatusCode;
                if (http is >= 300 and < 400)
                    return WebsiteResult<T>.Fail(WebsiteError.WrongAddress, http, "", $"HTTP {http}: redirect to {ForLog(response.Headers.Location, url)}");
                var body = await ReadAsync(response, limit.Token).ConfigureAwait(false);
                return Interpret(http, body, RetryAfterOf(response), parse);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return WebsiteResult<T>.Fail(WebsiteError.Timeout, 0, "", $"no answer within {timeout.TotalSeconds:0} s");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // refused, unknown name, no network, certificate not valid, connection reset ...
                return WebsiteResult<T>.Fail(WebsiteError.Unreachable, 0, "", ex.InnerException?.Message ?? ex.Message);
            }
        }
    }

    /// <summary>
    /// Turns an answer into a result. Only a JSON object with <c>"ok"</c> counts as the API's answer; anything else (an
    /// error page of the host, a text, a cut-off answer) is <see cref="WebsiteError.BadAnswer"/>, <see cref="WebsiteError.WrongAddress"/>
    /// (404: no API here) or <see cref="WebsiteError.Unreachable"/> (5xx: the host has trouble), and never changes the login.
    /// </summary>
    internal static WebsiteResult<T> Interpret<T>(int http, byte[]? body, TimeSpan? retryAfter, Func<JsonElement, T?> parse) where T : class
    {
        if (body == null) return WebsiteResult<T>.Fail(WebsiteError.BadAnswer, http, "", $"HTTP {http}: the answer is too large");
        JsonDocument? doc = null;
        try
        {
            try { doc = JsonDocument.Parse(SkipBom(body)); } catch (JsonException) { }
            var json = doc?.RootElement;
            if (json is not { ValueKind: JsonValueKind.Object } j || !j.TryGetProperty("ok", out var ok) || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                var error = http switch
                {
                    404 => WebsiteError.WrongAddress,
                    429 => WebsiteError.TooManyAttempts,
                    >= 500 => WebsiteError.Unreachable,
                    _ => WebsiteError.BadAnswer,
                };
                return WebsiteResult<T>.Fail(error, http, "", $"HTTP {http}: not an answer of the website's API") with { RetryAfter = retryAfter };
            }
            if (ok.ValueKind == JsonValueKind.True)
            {
                if (http is < 200 or >= 300) return WebsiteResult<T>.Fail(WebsiteError.BadAnswer, http, "", $"HTTP {http} with \"ok\":true");
                T? value;
                try { value = parse(j); } catch (Exception) { value = default; }
                return value == null ? WebsiteResult<T>.Fail(WebsiteError.BadAnswer, http, "", $"HTTP {http}: the answer is missing a part")
                                     : WebsiteResult<T>.Success(value, http);
            }
            var code = Str(j, "error");
            var mapped = FromCode(code, http);
            var by = Str(j, "by"); var status = Str(j, "status");
            return WebsiteResult<T>.Fail(mapped, http, code, $"HTTP {http} {(code.Length > 0 ? code : "(no error code)")}") with
            {
                RetryAfter = retryAfter,
                HandledBy = mapped == WebsiteError.AlreadyHandled && by.Length > 0 ? by : null,
                HandledStatus = mapped == WebsiteError.AlreadyHandled && status.Length > 0 ? status : null,
            };
        }
        finally { doc?.Dispose(); }
    }

    /// <summary>The website's error code; without one, the HTTP status decides only for 429 and 5xx.</summary>
    internal static WebsiteError FromCode(string? code, int http) => code switch
    {
        "bad_request" => WebsiteError.BadRequest,
        "invalid_credentials" => WebsiteError.InvalidCredentials,
        "account_blocked" => WebsiteError.AccountBlocked,
        "email_unverified" => WebsiteError.EmailUnverified,
        "ip_banned" => WebsiteError.IpBanned,
        "too_many_attempts" => WebsiteError.TooManyAttempts,
        // the one code that throws the login away: only with the 401 the contract pairs it with
        "not_logged_in" => http == 401 ? WebsiteError.NotLoggedIn : WebsiteError.BadAnswer,
        "no_rights" => WebsiteError.NoRights,
        "not_found" => WebsiteError.NotFound,
        "already_handled" => WebsiteError.AlreadyHandled,
        "method_not_allowed" => WebsiteError.MethodNotAllowed,
        "server_error" => WebsiteError.ServerError,
        "api_disabled" => WebsiteError.ApiDisabled,
        null or "" => http switch { 429 => WebsiteError.TooManyAttempts, >= 500 => WebsiteError.ServerError, _ => WebsiteError.BadAnswer },
        _ => WebsiteError.UnknownCode,
    };

    private static async Task<byte[]?> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var copy = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int n;
        while ((n = await body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            copy.Write(chunk, 0, n);
            if (copy.Length > MaxAnswerBytes) return null;
        }
        return copy.ToArray();
    }

    private static ReadOnlyMemory<byte> SkipBom(byte[] b) =>
        b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF ? b.AsMemory(3) : b;

    private static TimeSpan? RetryAfterOf(HttpResponseMessage r)
    {
        var ra = r.Headers.RetryAfter;
        if (ra?.Delta is { } d) return d;
        if (ra?.Date is { } date) { var left = date - DateTimeOffset.UtcNow; return left > TimeSpan.Zero ? left : TimeSpan.Zero; }
        return null;
    }

    /// <summary>For the log: where a redirect pointed, without a query (it could carry anything).</summary>
    private static string ForLog(Uri? location, Uri from)
    {
        if (location == null) return "(nowhere)";
        var abs = location.IsAbsoluteUri ? location : new Uri(from, location);
        return $"{abs.Scheme}://{abs.Authority}{abs.AbsolutePath}";
    }

    // ------------------------------------------------------------------ the answers (lenient: a number may come as text)

    private static WebsiteLogin? ParseLogin(JsonElement j)
    {
        var token = Str(j, "token");
        var login = new WebsiteLogin((int)Num(j, "uid"), token, Str(j, "name"), Str(j, "dj_name"));
        return new WebsiteToken("https://x", login.Uid, token).IsWellFormed ? login : null;    // the shape the header needs
    }

    private static WebsiteStatus? ParseStatus(JsonElement j)
    {
        var user = Obj(j, "user"); var rights = Obj(j, "rights"); var requests = Obj(j, "requests"); var stream = Obj(j, "stream");
        var hosts = new List<string>();
        if (stream.ValueKind == JsonValueKind.Object && stream.TryGetProperty("hosts", out var h) && h.ValueKind == JsonValueKind.Array)
            foreach (var e in h.EnumerateArray())
                if (e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString())) hosts.Add(e.GetString()!.Trim());
        return new WebsiteStatus(
            (int)Num(j, "api"), Num(j, "server_time"),
            new WebsiteUser((int)Num(user, "uid"), Str(user, "name"), Str(user, "dj_name")),
            Flag(rights, "verzoekbox"), Flag(rights, "nowplaying"),
            BoxStatus(Obj(j, "verzoekbox")),
            (int)Math.Clamp(Num(requests, "open"), 0, int.MaxValue), Num(requests, "newest_vid"),
            new WebsiteStream(Str(stream, "status_url"), Str(stream, "mount"), hosts));
    }

    private static WebsiteRequestList? ParseRequests(JsonElement j)
    {
        if (!j.TryGetProperty("requests", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        var requests = new List<WebsiteRequest>();
        foreach (var r in list.EnumerateArray())
        {
            long vid = Num(r, "vid");
            if (vid <= 0) continue;                                             // nothing to approve or reject
            requests.Add(new WebsiteRequest(vid, Num(r, "time"), Str(r, "name"), Str(r, "song1"), Str(r, "song2"), Str(r, "message")));
            if (requests.Count >= 500) break;
        }
        return new WebsiteRequestList(BoxStatus(Obj(j, "verzoekbox")), requests);
    }

    /// <summary>The bitrates the app offers (Settings > Server).</summary>
    internal static readonly int[] Bitrates = { 64, 96, 128, 160, 192, 256, 320 };

    /// <summary>
    /// The answer of <c>station.php</c>. Each value is checked as the Settings boxes would take it; one that does not fit
    /// becomes null (the DJ's own value stays), so a mistake on the website can never leave a station that cannot connect.
    /// </summary>
    internal static WebsiteStation? ParseStation(JsonElement j)
    {
        var s = Obj(j, "station");
        if (s.ValueKind != JsonValueKind.Object) return null;
        string? Text(string name, int max)
        {
            if (!s.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return null;
            var t = new string((v.GetString() ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
            return t.Length == 0 || t.Length > max ? null : t;
        }
        int? Int(string name, int min, int max)
        {
            if (!s.TryGetProperty(name, out var v)) return null;
            long n;
            if (v.ValueKind == JsonValueKind.Number) { if (!v.TryGetInt64(out n)) return null; }
            else if (v.ValueKind != JsonValueKind.String || !long.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out n)) return null;
            return n >= min && n <= max ? (int)n : null;
        }
        ServerKind? kind = Text("kind", 20) switch
        {
            "icecast" => ServerKind.Icecast, "shoutcast1" => ServerKind.Shoutcast1, "shoutcast2" => ServerKind.Shoutcast2, _ => null,
        };
        var host = Text("host", 253);
        if (host != null && Uri.CheckHostName(host) is not (UriHostNameType.Dns or UriHostNameType.IPv4)) host = null;
        var mount = Text("mount", 100);
        if (mount != null && (mount[0] != '/' || mount.Any(char.IsWhiteSpace))) mount = null;
        var bitrate = Int("bitrate", 1, 10_000);
        if (bitrate is { } b && !Bitrates.Contains(b)) bitrate = null;
        var url = Text("url", 200);
        if (url != null && !(Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps))) url = null;
        bool? isPublic = s.TryGetProperty("public", out var p) ? p.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;
        TitleCharacters? chars = Text("title_characters", 10) switch
        {
            "all" => Streaming.TitleCharacters.AllCharacters, "simple" => Streaming.TitleCharacters.SimpleCharacters, _ => null,
        };
        return new WebsiteStation(Str(j, "dj_name"), kind, host, Int("port", 1, 65535), mount, Int("stream_id", 1, 999), bitrate,
            Text("name", 300), Text("genre", 300), Text("description", 300), url, isPublic, Text("caption", 300), chars);
    }

    private static bool? BoxStatus(JsonElement box) => Str(box, "status") switch { "open" => true, "closed" => false, _ => null };

    private static JsonElement Obj(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : default;

    private static string Str(JsonElement o, string name)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch { JsonValueKind.String => v.GetString() ?? "", JsonValueKind.Number => v.GetRawText(), _ => "" };
    }

    private static long Num(JsonElement o, string name)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.TryGetInt64(out var n) ? n : 0;
        return v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0;
    }

    private static bool Flag(JsonElement o, string name)
    {
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out var v)) return false;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => v.TryGetInt64(out var n) && n != 0,
            JsonValueKind.String => v.GetString() is "1" or "true",
            _ => false,
        };
    }

    public void Dispose() { if (_ownsClient) _http.Dispose(); }
}
