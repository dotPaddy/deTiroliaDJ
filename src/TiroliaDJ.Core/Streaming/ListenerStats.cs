using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace TiroliaDJ.Core.Streaming;

/// <summary>
/// Where the listener count is read: the addresses to try, in order, and the stream to pick on the page. Worked out from
/// the settings; null (see <see cref="From"/>) when the count is switched off or there is nothing to ask.
/// </summary>
public sealed class ListenerSource
{
    public IReadOnlyList<string> Urls { get; }
    /// <summary>The mountpoint to look for on an Icecast page; "" = the only stream.</summary>
    public string Mount { get; }
    /// <summary>Identifies the source: a different key means the count starts again from nothing.</summary>
    public string Key { get; }

    /// <summary>
    /// The address came from the website, not from the DJ and not from the stream server in the settings. Such an
    /// address never leads to this PC or the home network, also not through a redirection (review 25 nov, 3.5).
    /// </summary>
    public bool FromWebsite { get; }

    private ListenerSource(IReadOnlyList<string> urls, string mount, bool fromWebsite)
    {
        Urls = urls; Mount = mount; FromWebsite = fromWebsite;
        Key = string.Join("\n", urls) + "\n#" + mount;
    }

    /// <summary>
    /// The address the DJ (or the website) set, or else the one that follows from the stream server. The server type is
    /// not trusted for Shoutcast v1, because Tirolia uses that mode against an Icecast server: there Icecast's page is
    /// tried first, then Shoutcast's <c>7.html</c>.
    /// The website's address (and its mountpoint) counts the station's listeners, so it is only used while the stream goes
    /// to one of the station's own servers (the website's <c>stream.hosts</c>, see <see cref="Website.StationHosts"/>);
    /// never for a server on this PC or the home network (a test with LocalIcecast, a home server) or another station's
    /// server: those listeners are not the station's. An address the DJ typed is always used.
    /// </summary>
    public static ListenerSource? From(AppSettings s)
    {
        var l = s.Listeners;
        if (l is not { Show: true }) return null;
        bool website = l.StatsUrlFromWebsite && !string.IsNullOrWhiteSpace(l.StatsUrl);
        // an address of the website that points at this PC or the home network is never asked: the station's listeners
        // are not there, and the app must not be sent to look around the DJ's own network
        bool skipWebsite = website && (!Website.StationHosts.IsStation(s.Stream?.Host, s.Website?.StreamHosts) || IsLocalAddress(l.StatsUrl));
        string statsUrl = skipWebsite ? "" : l.StatsUrl, ownMount = skipWebsite ? "" : l.Mount;
        var mount = ListenerParser.NormalizeMount(string.IsNullOrWhiteSpace(ownMount) ? s.Stream?.Mount : ownMount);
        IReadOnlyList<string> urls = !string.IsNullOrWhiteSpace(statsUrl)
            ? NormalizeUrl(statsUrl) is { } typed ? new[] { typed } : Array.Empty<string>()
            : s.Stream == null ? Array.Empty<string>() : Derive(s.Stream);
        return urls.Count == 0 ? null : new ListenerSource(urls, mount, website && !skipWebsite);
    }

    /// <summary>The address is on this PC or the home network (<see cref="IsLocalHost"/>).</summary>
    internal static bool IsLocalAddress(string? url) =>
        Uri.TryCreate(NormalizeUrl(url) ?? url?.Trim(), UriKind.Absolute, out var u) && IsLocalHost(u.Host);

    /// <summary>
    /// This PC or the home network: "localhost", 127.x, ::1, 10.x, 172.16-31.x, 192.168.x, 169.254.x, fc00::/7, fe80::/10.
    /// Only what the address itself says: a name is never looked up (that would be network traffic, maybe on the UI thread).
    /// </summary>
    public static bool IsLocalHost(string? host)
    {
        var h = host?.Trim().TrimEnd('.') ?? "";
        if (h.Length > 1 && h[0] == '[' && h[^1] == ']') h = h[1..^1];
        if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase) || h.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(h, out var ip)) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.Equals(IPAddress.IPv6Any);
        var b = ip.GetAddressBytes();
        return b[0] is 0 or 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
    }

    /// <summary>The public status pages of the stream server in the settings (plain http, like the stream itself).</summary>
    public static IReadOnlyList<string> Derive(StreamSettings st)
    {
        var host = st.Host?.Trim() ?? "";
        if (host.Length == 0) return Array.Empty<string>();
        if (host.Contains(':') && !host.StartsWith('[')) host = $"[{host}]";       // an IPv6 address
        var root = $"http://{host}:{st.Port}";
        var urls = st.Kind switch
        {
            ServerKind.Icecast => new[] { root + "/status-json.xsl" },
            ServerKind.Shoutcast2 => new[] { root + $"/stats?sid={st.StreamId}&json=1", root + $"/7.html?sid={st.StreamId}" },
            _ => new[] { root + "/status-json.xsl", root + "/7.html" },
        };
        return urls.All(u => Uri.TryCreate(u, UriKind.Absolute, out _)) ? urls : Array.Empty<string>();
    }

    /// <summary>
    /// A typed address as a full http(s) address: "server.nl:8000/status-json.xsl" gets "http://" in front. Anything
    /// else (another scheme, spaces in the name) is null, so nothing is asked.
    /// </summary>
    public static string? NormalizeUrl(string? typed)
    {
        var t = typed?.Trim() ?? "";
        if (t.Length == 0) return null;
        if (!t.Contains("://", StringComparison.Ordinal)) t = "http://" + t;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.Host.Length == 0) return null;
        return u.AbsoluteUri;
    }

    /// <summary>For the log: scheme, server, port and path only. A typed address could carry a password (user:pass@, ?pass=).</summary>
    public static string ForLog(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? $"{u.Scheme}://{u.Host}:{u.Port}{u.AbsolutePath}" : "(address)";
}

/// <summary>
/// The latest count. <see cref="Listeners"/> is null until the current source answered once: before that nothing is
/// shown at all (no "– listeners", which reads as "nobody hears me"). <see cref="Failing"/>: the last attempt failed,
/// so the number shown is the last one known. <see cref="Reconnected"/>: the stream dropped since the number was read
/// (the server may count differently now, and resets the peak), so it is the last one known until the server is asked
/// again. Kept apart from <see cref="Failing"/>, so a problem after the reconnect is still logged.
/// </summary>
public sealed record ListenerSnapshot(int? Listeners, int? Peak, bool Failing, bool Reconnected = false)
{
    public static readonly ListenerSnapshot None = new(null, null, false);
}

public enum ListenerLook { Hidden, Current, Stale }

/// <summary>What the on-air bar does with a snapshot. Kept out of the window so the rules can be tested.</summary>
public static class ListenerDisplay
{
    /// <summary>
    /// Hidden while the count is switched off, while the stream is stopped, and until the first good answer. Greyed
    /// (the last number) while the stream reconnects, after a reconnect until the server answered again, and when the
    /// server did not answer the last time.
    /// </summary>
    public static ListenerLook Look(bool show, EncoderState state, ListenerSnapshot snap)
    {
        if (!show || state == EncoderState.Stopped || snap.Listeners == null) return ListenerLook.Hidden;
        return state == EncoderState.Live && !snap.Failing && !snap.Reconnected ? ListenerLook.Current : ListenerLook.Stale;
    }

    /// <summary>"22 luisteraars", "1 luisteraar".</summary>
    public static string Text(int listeners) => Text(listeners, Loc.I.Language);

    /// <summary>The tooltip of the stream tile; null while nothing is shown.</summary>
    public static string? Tip(ListenerLook look, ListenerSnapshot snap) => Tip(look, snap, Loc.I.Language);

    // with the language as a parameter, so tests need not switch the language of the whole test run
    internal static string Text(int listeners, string lang) =>
        Format(Loc.Lookup(lang, listeners == 1 ? "BarListenerOne" : "BarListeners"), listeners);

    internal static string? Tip(ListenerLook look, ListenerSnapshot snap, string lang)
    {
        if (look == ListenerLook.Hidden) return null;
        var tip = Loc.Lookup(lang, look == ListenerLook.Stale ? "TipListenersStale" : "TipListeners");
        return snap.Peak is int peak ? tip + "\n" + Format(Loc.Lookup(lang, "TipListenersPeak"), peak) : tip;
    }

    private static string Format(string text, int n) => string.Format(System.Globalization.CultureInfo.CurrentCulture, text, n);
}

/// <summary>
/// Asks the stream server how many people listen: every 30 s, only while the stream is live, on a background task.
/// Nothing here can hold up the audio, the stream or the window: a request gets 5 s, there is no retry within a round,
/// and an answer that arrives after the stream stopped or the settings changed is thrown away. One shared
/// <see cref="HttpClient"/> for the whole app (a new one per call would leave sockets behind on old PCs).
/// </summary>
public sealed class ListenerStats : IDisposable
{
    /// <summary>A status page is about 1 KB; this limit stops a wrong address (the stream itself, a big page) early.</summary>
    private const int MaxAnswerBytes = 256 * 1024;

    private static readonly Lazy<HttpClient> SharedClient = new(() => NewClient(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),      // a server that moves to another address is found again
        UseCookies = false,
        AllowAutoRedirect = false,           // followed by hand in FetchAsync, where each step is looked at
    }, disposeHandler: true));

    /// <summary>Redirections followed for one request (as many as the automatic ones before 25 nov).</summary>
    private const int MaxRedirects = 3;

    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly object _gate = new();
    private ListenerSource? _source;
    private EncoderState _state = EncoderState.Stopped;
    private CancellationTokenSource? _loop;
    private int _run;                    // the polling round that may still publish; changes on every start and stop
    private int _preferred;              // the address that answered last (Shoutcast v1: 7.html, after one probe)
    private ListenerSnapshot _snapshot = ListenerSnapshot.None;
    private bool _disposed;

    public ListenerStats() : this(null) { }

    /// <summary>Tests pass a fake server.</summary>
    internal ListenerStats(HttpMessageHandler? handler)
    {
        _ownsClient = handler != null;
        _http = handler == null ? SharedClient.Value : NewClient(handler, disposeHandler: false);
    }

    private static HttpClient NewClient(HttpMessageHandler handler, bool disposeHandler)
    {
        var http = new HttpClient(handler, disposeHandler) { Timeout = Timeout.InfiniteTimeSpan };   // each request has its own limit
        // Shoutcast v1 only answers 7.html to a browser; to anything else it sends the stream
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (TiroliaDJ)");
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html", 0.9));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*", 0.5));
        return http;
    }

    /// <summary>Time between two rounds (tests use a short one).</summary>
    internal TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>How long one request may take.</summary>
    internal TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>Where problems and recoveries are written (the log file; tests listen in).</summary>
    internal Action<bool, string> Report { get; set; } = (warn, message) => { if (warn) Log.Warn(message); else Log.Info(message); };

    /// <summary>The latest count; safe to read from any thread.</summary>
    public ListenerSnapshot Snapshot { get { lock (_gate) return _snapshot; } }

    /// <summary>
    /// The snapshot changed. Raised on a background thread (or the caller's); listeners should read
    /// <see cref="Snapshot"/> on their own thread, so an older change can never overtake a newer one.
    /// </summary>
    public event Action? Changed;

    /// <summary>New settings. A different source starts from nothing: no number until it has answered once.</summary>
    public void Configure(ListenerSource? source)
    {
        bool changed;
        lock (_gate)
        {
            if (_disposed || source?.Key == _source?.Key) return;
            _source = source;
            _preferred = 0;
            changed = SetSnapshot(ListenerSnapshot.None);
            Restart();
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>
    /// Follows the stream: asks the server only while <see cref="EncoderState.Live"/>. While reconnecting the last
    /// number stays, marked <see cref="ListenerSnapshot.Reconnected"/> (greyed by <see cref="ListenerDisplay"/>) until
    /// the first good answer after going live again; stopping the stream forgets it.
    /// </summary>
    public void OnEncoderState(EncoderState state)
    {
        bool changed = false;
        lock (_gate)
        {
            if (_disposed || state == _state) return;
            _state = state;
            if (state == EncoderState.Stopped) changed = SetSnapshot(ListenerSnapshot.None);
            // the stream dropped: the number stays greyed until the server answered again, also once live again
            else if (state != EncoderState.Live && _snapshot.Listeners != null) changed = SetSnapshot(_snapshot with { Reconnected = true });
            Restart();
        }
        if (changed) Changed?.Invoke();
    }

    private bool SetSnapshot(ListenerSnapshot next)
    {
        if (next == _snapshot) return false;
        _snapshot = next;
        return true;
    }

    /// <summary>Stops the running round and, when live with something to ask, starts a new one. Called under the lock.</summary>
    private void Restart()
    {
        _ = _loop?.CancelAsync();                       // the cancel callbacks run on the thread pool, not on the caller's
        _loop = null;
        _run++;
        if (_disposed || _state != EncoderState.Live || _source == null) return;
        var loop = new CancellationTokenSource();
        _loop = loop;
        int run = _run; var source = _source;
        _ = Task.Run(() => PollAsync(source, run, loop.Token));
    }

    private async Task PollAsync(ListenerSource source, int run, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var (reading, index, problem) = await ReadOnceAsync(source, ct);
                Publish(run, source, reading, index, problem);
                await Task.Delay(Interval, ct);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }                          // stopped or reconfigured
        catch (Exception ex) { Report(true, "Listener count stopped: " + ex.Message); }   // never reaches the audio or the window
    }

    /// <summary>One round: the addresses in order, the one that answered last time first.</summary>
    internal async Task<(ListenerReading? Reading, int Index, string Problem)> ReadOnceAsync(ListenerSource source, CancellationToken ct)
    {
        int first;
        lock (_gate) first = _preferred;
        var problems = new List<string>();
        for (int i = 0; i < source.Urls.Count; i++)
        {
            int k = (first + i) % source.Urls.Count;
            var url = source.Urls[k];
            var (body, problem) = await FetchAsync(url, source.FromWebsite, ct);
            if (body != null && ListenerParser.TryParse(body, source.Mount, out var reading, out problem)) return (reading, k, "");
            problems.Add($"{ListenerSource.ForLog(url)}: {problem}");
        }
        return (null, -1, string.Join("; ", problems));
    }

    private async Task<(string? Body, string Problem)> FetchAsync(string url, bool fromWebsite, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(RequestTimeout);
        try
        {
            var address = new Uri(url);
            for (int hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {
                    // Followed by hand, so each step is looked at (review 25 nov, 3.5): an address that came from the
                    // website is never sent on to this PC or the home network. An address the DJ typed goes where it leads.
                    var next = location.IsAbsoluteUri ? location : new Uri(address, location);
                    if (hop >= MaxRedirects) return (null, "too many redirections");
                    if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps) return (null, "redirected to something that is not a web address");
                    if (fromWebsite && ListenerSource.IsLocalHost(next.Host))
                        return (null, "the website's address is redirected to this PC or the home network; not followed");
                    if (address.Scheme == Uri.UriSchemeHttps && next.Scheme == Uri.UriSchemeHttp) return (null, "redirected from https to http");
                    address = next;
                    continue;
                }
                if (!response.IsSuccessStatusCode) return (null, $"HTTP {(int)response.StatusCode}");
                var type = response.Content.Headers.ContentType?.MediaType ?? "";
                if (type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
                    type.Equals("application/ogg", StringComparison.OrdinalIgnoreCase))
                    return (null, "this address is the stream itself, not a status page");
                await using var body = await response.Content.ReadAsStreamAsync(limit.Token);
                using var copy = new MemoryStream();
                var chunk = new byte[16 * 1024];
                int n;
                while ((n = await body.ReadAsync(chunk, limit.Token)) > 0)
                {
                    copy.Write(chunk, 0, n);
                    if (copy.Length > MaxAnswerBytes) return (null, "the answer is too large for a status page");
                }
                // UTF-8 for JSON; a 7.html title in Latin-1 only garbles the title, which is not read
                return (new UTF8Encoding(false, false).GetString(copy.GetBuffer(), 0, (int)copy.Length), "");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, $"no answer within {RequestTimeout.TotalSeconds:0} s");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (null, ex.InnerException?.Message ?? ex.Message);           // refused, unknown name, not HTTP ...
        }
    }

    /// <summary>Stores a round's result, unless the stream stopped or the source changed while it ran.</summary>
    private void Publish(int run, ListenerSource source, ListenerReading? reading, int index, string problem)
    {
        bool changed; string? log = null; bool warn = false;
        lock (_gate)
        {
            if (run != _run) return;
            var old = _snapshot;
            ListenerSnapshot next;
            if (reading is { } r)
            {
                _preferred = index;
                next = new ListenerSnapshot(r.Listeners, r.Peak, false);
                if (old.Listeners == null || old.Failing)                        // the first answer, or back after a problem
                    log = $"Listener count: {r.Listeners} (read from {ListenerSource.ForLog(source.Urls[index])})";
            }
            else
            {
                next = old with { Failing = true };
                if (!old.Failing) { log = "Listener count could not be read: " + problem; warn = true; }   // once per problem
            }
            changed = SetSnapshot(next);
        }
        if (log != null) Report(warn, log);
        if (changed) Changed?.Invoke();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Restart();
        }
        if (_ownsClient) _http.Dispose();
    }
}
