using TiroliaDJ.Core.Streaming;

namespace TiroliaDJ.Core.Website;

/// <summary>Where the link with the website stands.</summary>
public enum WebsiteState
{
    /// <summary>Switched off in Settings: nothing is sent anywhere.</summary>
    Off,
    /// <summary>Switched on, but nobody is logged in (or the website ended the login).</summary>
    NotLoggedIn,
    /// <summary>Logged in; the first answer of the website is still on its way.</summary>
    Checking,
    /// <summary>Logged in, and this account may use the request box.</summary>
    Connected,
    /// <summary>Logged in, but this account may not use the request box.</summary>
    NoRights,
    /// <summary>The website refuses the account (blocked, e-mail not confirmed, internet address banned). The login is kept.</summary>
    Blocked,
    /// <summary>The website switched the link off for now (<c>api_disabled</c>).</summary>
    Disabled,
    /// <summary>No good answer (no internet, the website down, a wrong address). Tried again by itself.</summary>
    Unreachable,
}

public enum WebsiteNoticeKind
{
    /// <summary>Another DJ handled the request first (409).</summary>
    AlreadyHandled,
    /// <summary>The request no longer exists (404).</summary>
    Gone,
    /// <summary>Approving or rejecting did not work.</summary>
    ActionFailed,
    /// <summary>Opening or closing the box did not work.</summary>
    BoxFailed,
}

/// <summary>Something to tell the DJ in the window "Verzoekjes" after an action (replaced by the next action).</summary>
public sealed record WebsiteNotice(WebsiteNoticeKind Kind, string Name = "", string By = "", WebsiteError Error = WebsiteError.None);

/// <summary>
/// Everything the screens show about the website, at one moment. Immutable: the session swaps in a new one, so a reader
/// on another thread always sees a consistent picture.
/// </summary>
public sealed record WebsiteSnapshot
{
    public static readonly IReadOnlySet<long> NoneBusy = new HashSet<long>();
    public static readonly WebsiteSnapshot Off = new();

    public WebsiteState State { get; init; } = WebsiteState.Off;
    /// <summary>Why: for Blocked which refusal, for Unreachable which problem, for NotLoggedIn whether the website ended the login.</summary>
    public WebsiteError Problem { get; init; }
    /// <summary>A login is kept on this PC (also while the link is switched off).</summary>
    public bool HasLogin { get; init; }
    public WebsiteUser? User { get; init; }
    public bool MayUseRequests { get; init; }
    public bool MayNowPlaying { get; init; }
    /// <summary>The request box is open; null while not known.</summary>
    public bool? BoxOpen { get; init; }
    /// <summary>Open requests according to the last status (or the fetched list, which is more recent).</summary>
    public int OpenRequests { get; init; }
    public long NewestVid { get; init; }
    public WebsiteStream? Stream { get; init; }
    /// <summary>The open requests, oldest first; null while the window "Verzoekjes" is closed or the list is not fetched yet.</summary>
    public IReadOnlyList<WebsiteRequest>? Requests { get; init; }
    /// <summary>Opening or closing the box is on its way.</summary>
    public bool BoxBusy { get; init; }
    /// <summary>Requests that are being approved or rejected right now.</summary>
    public IReadOnlySet<long> Busy { get; init; } = NoneBusy;
    public WebsiteNotice? Notice { get; init; }
    /// <summary>Local time of the last good answer.</summary>
    public DateTime? UpdatedAt { get; init; }
    /// <summary>The last status call told the website "live" (<c>live=1</c>).</summary>
    public bool LiveReported { get; init; }

    /// <summary>The number of new requests to show.</summary>
    public int NewCount => Requests?.Count ?? OpenRequests;
    /// <summary>Approving, rejecting and the box button work only now.</summary>
    public bool CanAct => State == WebsiteState.Connected && MayUseRequests;
}

/// <summary>
/// What the session needs from the settings. Only <see cref="Enabled"/> and the address restart it;
/// <see cref="SendNowPlaying"/> (<see cref="WebsiteSettings.SendNowPlaying"/>) counts from the next round.
/// </summary>
public sealed record WebsiteConfig(bool Enabled, string BaseUrl, string StreamHost, IReadOnlyList<string> KnownHosts, bool SendNowPlaying = true)
{
    public static readonly WebsiteConfig None = new(false, WebsiteSettings.DefaultBaseUrl, "", Array.Empty<string>());

    public static WebsiteConfig From(AppSettings s) => new(
        s.Website?.Enabled == true, s.Website?.BaseUrl ?? WebsiteSettings.DefaultBaseUrl, s.Stream?.Host ?? "",
        (s.Website?.StreamHosts ?? new List<string>()).ToArray(), s.Website?.SendNowPlaying ?? true);

    /// <summary>The same website, switched on or off alike: no need to start again.</summary>
    internal bool SameSite(WebsiteConfig other) =>
        Enabled == other.Enabled &&
        string.Equals(WebsiteAddress.Normalize(BaseUrl) ?? BaseUrl.Trim(), WebsiteAddress.Normalize(other.BaseUrl) ?? other.BaseUrl.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>How often the website is asked (the spec's numbers; tests use short ones).</summary>
public sealed class WebsitePolicy
{
    /// <summary>The status while all is well: about two calls a minute.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>After 1, 2, 3, 4+ failures in a row.</summary>
    public IReadOnlyList<TimeSpan> Backoff { get; init; } = new[] { TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(300) };
    /// <summary>While blocked or switched off by the website.</summary>
    public TimeSpan Slow { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>A <c>Retry-After</c> longer than this is not believed.</summary>
    public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromHours(1);

    /// <summary>When to ask again; null = not until something changes (switched off, not logged in).</summary>
    public TimeSpan? Next(WebsiteState state, int failures, TimeSpan? retryAfter = null)
    {
        TimeSpan? wait = state switch
        {
            WebsiteState.Connected or WebsiteState.NoRights => Poll,
            WebsiteState.Blocked or WebsiteState.Disabled => Slow,
            WebsiteState.Unreachable => Backoff[Math.Clamp(failures - 1, 0, Backoff.Count - 1)],
            _ => null,
        };
        if (wait is { } w && retryAfter is { } ra && ra > w) wait = ra < MaxRetryAfter ? ra : MaxRetryAfter;
        return wait;
    }
}

/// <summary>
/// The link with the website, in the background. One loop asks <c>status.php</c> every 30 s while all is well (backing
/// off to 60, 120 and 300 s while the website cannot be reached, every 15 min while blocked or switched off), and fetches
/// the requests only while the window "Verzoekjes" is open and the status says the list changed (and right after an
/// action). Everything runs on background tasks; the result is an immutable <see cref="Snapshot"/> and a
/// <see cref="Changed"/> event, so the audio, the stream and the window never wait for the website. Problems go to the log
/// file only, never to the status line. The stream does not depend on any of this.
/// </summary>
public sealed class WebsiteSession : IDisposable
{
    private readonly WebsiteClient _client;
    private readonly IWebsiteTokenStore _store;
    private readonly bool _ownsClient;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _life = new();
    private CancellationTokenSource _round = new();      // cancelled when the website, the login or Enabled changes
    private WebsiteConfig _config = WebsiteConfig.None;
    private bool _configured;
    private int _gen;                                      // answers of an older generation are thrown away
    private WebsiteToken? _token;
    private bool _tokenLoaded;
    private EncoderState _encoder = EncoderState.Stopped;
    private IReadOnlyList<string> _hosts = Array.Empty<string>();
    private bool _hostsFromStatus;
    private bool _wantRequests, _forceRequests;
    private int _listOpen = -1; private long _listNewest = -1;   // the status numbers the fetched list belongs to
    private int _failures;
    private string _logged = "";
    private bool _liveLogged;
    private string? _npTitle;                              // the stream title of the song on air now
    private bool _npSent = true;                           // the website has it (or it is not to be sent again)
    private int? _listeners;                               // the last count read from the stream server
    private WebsiteSnapshot _snap = WebsiteSnapshot.Off;
    private Task? _loop;
    private bool _disposed;

    public WebsiteSession() : this(new WebsiteClient(), new WebsiteTokenStore(), ownsClient: true)
    {
        if (PolicyForScenarioTests is { } p) Policy = p;
    }

    /// <summary>
    /// The scenario tests (tests/TiroliaDJ.UiTests) run the app's own session against a website on this PC and shorten
    /// its intervals with this, so a new request shows up in a second instead of 30. Always null in the app.
    /// </summary>
    internal static WebsitePolicy? PolicyForScenarioTests { get; set; }

    /// <summary>Tests pass a fake website and a login kept in memory.</summary>
    internal WebsiteSession(WebsiteClient client, IWebsiteTokenStore store, bool ownsClient = false)
    {
        _client = client; _store = store; _ownsClient = ownsClient;
    }

    /// <summary>The intervals (tests shorten them).</summary>
    internal WebsitePolicy Policy { get; init; } = new();
    /// <summary>Tests run the rounds themselves (<see cref="RoundAsync"/>), so they need not wait for timers.</summary>
    internal bool StartLoop { get; init; } = true;
    /// <summary>Where problems and changes are written (the log file; tests listen in). Never the token or the password.</summary>
    internal Action<bool, string> Report { get; set; } = (warn, message) => { if (warn) Log.Warn(message); else Log.Info(message); };

    /// <summary>The latest picture; safe to read from any thread.</summary>
    public WebsiteSnapshot Snapshot { get { lock (_gate) return _snap; } }

    /// <summary>
    /// The snapshot changed. Raised on a background thread; the window posts to its own thread and reads
    /// <see cref="Snapshot"/> there, so an older change can never overtake a newer one.
    /// </summary>
    public event Action? Changed;

    // ------------------------------------------------------------------ inputs

    /// <summary>New settings (also at start). Another address or switching on/off starts again; nothing waits for it.</summary>
    public void Configure(WebsiteConfig config)
    {
        bool changed = false;
        lock (_gate)
        {
            if (_disposed) return;
            bool restart = !_configured || !_config.SameSite(config);
            _config = config;
            _configured = true;
            if (!_hostsFromStatus) _hosts = config.KnownHosts;
            if (restart)
            {
                NewGeneration();
                _tokenLoaded = false;                      // read again for this website, on the loop
                _failures = 0;
                changed = Set(new WebsiteSnapshot { State = config.Enabled ? WebsiteState.Checking : WebsiteState.Off, HasLogin = _snap.HasLogin });
            }
            if (StartLoop) _loop ??= Task.Run(() => RunAsync(_life.Token));
        }
        if (changed) Raise();
        Wake();
    }

    /// <summary>
    /// The stream's state, for the <c>live=1</c> report. Cheap: remembered for the next status call. Going live asks
    /// the website at once, so the song already playing reaches its list; stopping forgets the song (nothing is on air).
    /// </summary>
    public void OnEncoderState(EncoderState state)
    {
        bool wake;
        lock (_gate)
        {
            wake = state == EncoderState.Live && _encoder != EncoderState.Live && _npTitle != null && !_npSent;
            _encoder = state;
            if (state == EncoderState.Stopped) { _npTitle = null; _npSent = true; }
        }
        if (wake) Wake();
    }

    /// <summary>
    /// A song (or a jingle the DJ put on a deck) went on air with this stream title. While the stream is live to the
    /// station's server it goes to the website's list of played songs (<c>nowplaying.php</c>) at once; otherwise it is
    /// kept, and sent as soon as the stream goes live. Jingles of the jingle board never come here. A call that does not
    /// get through is tried again at the next round, for as long as this is the song on air.
    /// </summary>
    public void OnNowPlaying(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        bool wake;
        lock (_gate)
        {
            if (_disposed) return;
            _npTitle = title.Trim();
            _npSent = false;
            wake = StationHosts.ReportLive(_encoder, _config.StreamHost, _hosts);
        }
        if (wake) Wake();
    }

    /// <summary>The listener count of the stream server (null while not known); sent along with the song, 0 when not known.</summary>
    public void OnListeners(int? listeners) { lock (_gate) _listeners = listeners is >= 0 ? listeners : null; }

    /// <summary>The window "Verzoekjes" is open: fetch the list now and keep it up to date; closed: forget it.</summary>
    public bool RequestsWanted
    {
        set
        {
            bool changed;
            lock (_gate)
            {
                if (_disposed || _wantRequests == value) return;
                _wantRequests = value;
                _forceRequests = value;
                changed = !value && Set(_snap with { Requests = null });
            }
            if (changed) Raise();
            if (value) Wake();
        }
    }

    /// <summary>Ask the website now (instead of at the next round).</summary>
    public void Refresh() => Wake();

    // ------------------------------------------------------------------ login and logout

    /// <summary>
    /// Logs in at <paramref name="baseUrl"/> (the address in the Settings box, maybe not confirmed with OK yet). On success
    /// the token is kept (<see cref="IWebsiteTokenStore"/>); the password is not kept anywhere. Call it from a background
    /// task: it can take up to 20 s.
    /// </summary>
    public async Task<WebsiteResult<WebsiteLogin>> LoginAsync(string baseUrl, string username, string password)
    {
        var root = WebsiteAddress.Normalize(baseUrl);
        if (root == null) return WebsiteResult<WebsiteLogin>.Fail(WebsiteError.WrongAddress, 0, "", "not a usable website address");
        var name = username?.Trim() ?? "";
        var r = await _client.LoginAsync(root, name, password ?? "", _life.Token).ConfigureAwait(false);
        if (!r.Ok)
        {
            Report(r.Error is not (WebsiteError.InvalidCredentials or WebsiteError.BadRequest), $"Website: login as '{name}' at {root} refused: {r.Detail}");
            return r;
        }
        var login = r.Value!;
        var token = new WebsiteToken(root, login.Uid, login.Token);
        var kept = SafeLoad();                             // the login this one replaces, read before it is overwritten
        try { _store.Save(token); }
        catch (Exception ex) { Report(true, "Website: the login could not be kept on this PC (it works until TiroliaDJ closes): " + ex.Message); }
        bool changed = false;
        WebsiteToken? held;
        lock (_gate)
        {
            if (_disposed) return r;
            held = _token;
            if (WebsiteAddress.Same(_config.BaseUrl, root))
            {
                NewGeneration();
                _token = token; _tokenLoaded = true; _failures = 0;
                changed = Set(new WebsiteSnapshot
                {
                    State = _config.Enabled ? WebsiteState.Checking : WebsiteState.Off, HasLogin = true,
                    User = new WebsiteUser(login.Uid, login.Name, login.DjName),
                });
            }
            else changed = Set(_snap with { HasLogin = true });   // for the address in the box; used once it is confirmed
        }
        Report(false, $"Website: logged in at {root} as '{login.Name}' (uid {login.Uid})");
        if (changed) Raise();
        Wake();
        EndReplaced(token, kept, held);
        return r;
    }

    /// <summary>
    /// A new login (another DJ on this PC, or the same one again) replaced an older login of the same website: that one
    /// ends on the website too, in the background, as with <see cref="Logout"/>. Otherwise it would stay valid there for
    /// weeks, as a device "TiroliaDJ" that no PC holds any more. A login for another website address is left alone.
    /// </summary>
    private void EndReplaced(WebsiteToken now, params WebsiteToken?[] before)
    {
        var old = before
            .Where(t => t != null && (t.Uid != now.Uid || t.Token != now.Token) && WebsiteAddress.Same(t.BaseUrl, now.BaseUrl))
            .Select(t => t!)
            .DistinctBy(t => (t.Uid, t.Token))
            .ToList();
        if (old.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var t in old)
            {
                try
                {
                    var r = await _client.LogoutAsync(t, _life.Token).ConfigureAwait(false);
                    Report(!r.Ok, r.Ok ? $"Website: the previous login on this PC (uid {t.Uid}) was ended on the website"
                                       : $"Website: the previous login on this PC (uid {t.Uid}) could not be ended on the website: {r.Detail}");
                }
                catch (OperationCanceledException) { }
            }
        });
    }

    /// <summary>Forgets the login at once and tells the website in the background (only this PC's login ends there).</summary>
    public void Logout()
    {
        WebsiteToken? token;
        lock (_gate)
        {
            if (_disposed) return;
            token = _token;
            _token = null; _tokenLoaded = true;
            NewGeneration();
            Set(new WebsiteSnapshot { State = _config.Enabled ? WebsiteState.NotLoggedIn : WebsiteState.Off });
        }
        Raise();
        _ = Task.Run(async () =>
        {
            token ??= SafeLoad();
            try { _store.Clear(); } catch (Exception ex) { Report(true, "Website: the login could not be removed from this PC: " + ex.Message); }
            if (token == null) return;
            try
            {
                var r = await _client.LogoutAsync(token, _life.Token).ConfigureAwait(false);
                Report(!r.Ok, r.Ok ? "Website: logged out" : "Website: logged out on this PC; the website did not confirm it: " + r.Detail);
            }
            catch (OperationCanceledException) { }
        });
    }

    // ------------------------------------------------------------------ the station's settings

    /// <summary>
    /// "Instellingen ophalen van Tirolia-Express": the station defaults of the website at <paramref name="baseUrl"/> (the
    /// address in the Settings box, maybe not confirmed with OK yet), with the login kept for that website. Only when the
    /// DJ asks; this changes nothing by itself. Without a login there nothing is asked: <see cref="WebsiteError.NotLoggedIn"/>.
    /// Call it from a background task: it can take up to 10 s.
    /// </summary>
    public async Task<WebsiteResult<WebsiteStation>> FetchStationAsync(string baseUrl)
    {
        var root = WebsiteAddress.Normalize(baseUrl);
        if (root == null) return WebsiteResult<WebsiteStation>.Fail(WebsiteError.WrongAddress, 0, "", "not a usable website address");
        WebsiteToken? token;
        lock (_gate)
        {
            if (_disposed) return WebsiteResult<WebsiteStation>.Fail(WebsiteError.Unreachable, 0, "", "the link has ended");
            token = _token;
        }
        if (token == null || !WebsiteAddress.Same(token.BaseUrl, root)) token = SafeLoad();    // a login of this dialog, not confirmed yet
        if (token == null || !WebsiteAddress.Same(token.BaseUrl, root))
            return WebsiteResult<WebsiteStation>.Fail(WebsiteError.NotLoggedIn, 0, "", "not logged in at " + root);
        WebsiteResult<WebsiteStation> r;
        try { r = await _client.StationAsync(token, _life.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return WebsiteResult<WebsiteStation>.Fail(WebsiteError.Unreachable, 0, "", "the app is closing"); }
        Report(!r.Ok, r.Ok ? $"Website: the station settings of {root} fetched ({(r.Value!.IsEmpty ? "nothing filled in there" : "for the DJ to check")})"
                           : $"Website: the station settings of {root} could not be fetched: {r.Detail}");
        return r;
    }

    // ------------------------------------------------------------------ actions

    /// <summary>Opens or closes the request box. The answer arrives in <see cref="Snapshot"/>.</summary>
    public void SetBox(bool open)
    {
        WebsiteToken token; int gen; CancellationToken ct;
        lock (_gate)
        {
            if (_disposed || !_snap.CanAct || _snap.BoxBusy || _token == null) return;
            token = _token; gen = _gen; ct = _round.Token;
            Set(_snap with { BoxBusy = true, Notice = null });
        }
        Raise();
        _ = Task.Run(async () =>
        {
            WebsiteResult<WebsiteBox>? r = null;
            try { r = await _client.SetBoxAsync(token, open, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            bool clear = false;
            lock (_gate)
            {
                if (gen != _gen || _disposed) return;
                var next = _snap with { BoxBusy = false };
                if (r is { Ok: true }) next = next with { BoxOpen = r.Value!.Open };
                else if (r != null)
                {
                    (next, clear) = AfterRefusal(next, r.Error);
                    next = next with { Notice = new WebsiteNotice(WebsiteNoticeKind.BoxFailed, Error: r.Error) };
                }
                _forceRequests = true;
                Set(next);
            }
            if (r != null) Report(!r.Ok, r.Ok ? $"Website: request box {(r.Value!.Open ? "opened" : "closed")}" : $"Website: {(open ? "opening" : "closing")} the request box failed: {r.Detail}");
            if (clear) DiscardStored(token);
            Raise();
            Wake();
        });
    }

    /// <summary>
    /// Approves (<paramref name="approve"/>) or rejects a request. On success, and when another DJ was first (409) or it
    /// is gone (404), its card disappears; the list is fetched again right after.
    /// </summary>
    public void Handle(WebsiteRequest request, bool approve)
    {
        WebsiteToken token; int gen; CancellationToken ct;
        lock (_gate)
        {
            if (_disposed || !_snap.CanAct || _snap.Busy.Contains(request.Vid) || _token == null) return;
            token = _token; gen = _gen; ct = _round.Token;
            Set(_snap with { Busy = new HashSet<long>(_snap.Busy) { request.Vid }, Notice = null });
        }
        Raise();
        _ = Task.Run(async () =>
        {
            WebsiteResult<WebsiteDone>? r = null;
            try { r = await _client.HandleRequestAsync(token, request.Vid, approve, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            bool clear = false;
            lock (_gate)
            {
                if (gen != _gen || _disposed) return;
                var busy = new HashSet<long>(_snap.Busy); busy.Remove(request.Vid);
                var next = _snap with { Busy = busy };
                if (r != null && (r.Ok || r.Error is WebsiteError.AlreadyHandled or WebsiteError.NotFound))
                {
                    next = next with
                    {
                        Requests = next.Requests?.Where(x => x.Vid != request.Vid).ToList(),
                        OpenRequests = Math.Max(0, next.OpenRequests - 1),
                        Notice = r.Error switch
                        {
                            WebsiteError.AlreadyHandled => new WebsiteNotice(WebsiteNoticeKind.AlreadyHandled, request.Name, r.HandledBy ?? ""),
                            WebsiteError.NotFound => new WebsiteNotice(WebsiteNoticeKind.Gone, request.Name),
                            _ => null,
                        },
                    };
                }
                else if (r != null)
                {
                    (next, clear) = AfterRefusal(next, r.Error);
                    next = next with { Notice = new WebsiteNotice(WebsiteNoticeKind.ActionFailed, request.Name, Error: r.Error) };
                }
                _forceRequests = true;
                Set(next);
            }
            if (r != null)
                Report(!(r.Ok || r.Error == WebsiteError.AlreadyHandled), r.Ok
                    ? $"Website: request {request.Vid} {(approve ? "approved" : "rejected")}"
                    : r.Error == WebsiteError.AlreadyHandled ? $"Website: request {request.Vid} was already handled by {r.HandledBy ?? "another DJ"}"
                    : $"Website: {(approve ? "approving" : "rejecting")} request {request.Vid} failed: {r.Detail}");
            if (clear) DiscardStored(token);
            Raise();
            Wake();
        });
    }

    // ------------------------------------------------------------------ the loop

    private async Task RunAsync(CancellationToken life)
    {
        while (!life.IsCancellationRequested)
        {
            TimeSpan? wait;
            while (_wake.Wait(0)) { }                     // this round covers every wake so far; one during it counts again
            try { wait = await RoundAsync(life).ConfigureAwait(false); }
            catch (OperationCanceledException) when (life.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { wait = TimeSpan.Zero; }                    // a new generation: start over
            catch (Exception ex)
            {
                Report(true, "Website: unexpected error in the link (tried again later): " + ex.Message);
                wait = Policy.Backoff[^1];
            }
            try
            {
                if (wait == TimeSpan.Zero) continue;
                await _wake.WaitAsync(wait ?? Timeout.InfiniteTimeSpan, life).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One round: the login (read once per generation), the status, and the list when it is due.</summary>
    internal async Task<TimeSpan?> RoundAsync(CancellationToken life)
    {
        WebsiteConfig config; int gen; CancellationToken round; bool load; WebsiteToken? token;
        lock (_gate) { config = _config; gen = _gen; round = _round.Token; load = !_tokenLoaded; token = _token; }

        if (load)
        {
            token = SafeLoad();
            var root = WebsiteAddress.Normalize(config.BaseUrl);
            if (token != null && root != null && !WebsiteAddress.Same(token.BaseUrl, root))
            {
                // thrown away only once the link is really used: while it is off (also a screenshot or test profile)
                // the kept login is left alone, it is just not used
                if (config.Enabled)
                {
                    Report(false, "Website: the kept login was for another website address; it is not used");
                    DiscardStored(token);
                }
                token = null;
            }
            lock (_gate)
            {
                if (gen != _gen) return TimeSpan.Zero;
                _token = token; _tokenLoaded = true;
                if (token == null && _snap.HasLogin) Set(_snap with { HasLogin = false });
                else if (token != null && !_snap.HasLogin) Set(_snap with { HasLogin = true });
            }
        }

        if (!config.Enabled) { Publish(gen, s => new WebsiteSnapshot { State = WebsiteState.Off, HasLogin = s.HasLogin }); return null; }
        if (WebsiteAddress.Normalize(config.BaseUrl) == null)
        {
            Publish(gen, s => new WebsiteSnapshot { State = WebsiteState.Unreachable, Problem = WebsiteError.WrongAddress, HasLogin = s.HasLogin });
            LogState(WebsiteState.Unreachable, WebsiteError.WrongAddress, "the website address in Settings is not usable");
            return null;
        }
        if (token == null)
        {
            Publish(gen, s => new WebsiteSnapshot { State = WebsiteState.NotLoggedIn, Problem = s.State == WebsiteState.NotLoggedIn ? s.Problem : WebsiteError.None });
            return null;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(life, round);
        bool live;
        lock (_gate) live = StationHosts.ReportLive(_encoder, config.StreamHost, _hosts);
        var status = await _client.StatusAsync(token, live, linked.Token).ConfigureAwait(false);

        WebsiteState state; bool fetch = false, clear = false; TimeSpan? wait;
        lock (_gate)
        {
            if (gen != _gen) return TimeSpan.Zero;
            var next = _snap;
            if (status.Ok)
            {
                var s = status.Value!;
                _failures = 0;
                _hosts = s.Stream.Hosts; _hostsFromStatus = true;
                state = s.MayUseRequests ? WebsiteState.Connected : WebsiteState.NoRights;
                next = next with
                {
                    State = state, Problem = WebsiteError.None, HasLogin = true, User = s.User,
                    MayUseRequests = s.MayUseRequests, MayNowPlaying = s.MayNowPlaying,
                    BoxOpen = s.BoxOpen ?? (state == WebsiteState.Connected ? next.BoxOpen : null),
                    OpenRequests = s.OpenRequests, NewestVid = s.NewestVid, Stream = s.Stream,
                    Requests = state == WebsiteState.Connected ? next.Requests : null,
                    UpdatedAt = DateTime.Now, LiveReported = live,
                };
                fetch = state == WebsiteState.Connected && _wantRequests &&
                        (_forceRequests || next.Requests == null || s.OpenRequests != _listOpen || s.NewestVid != _listNewest);
            }
            else if (IsRefusal(status.Error))
            {
                _failures = 0;
                (next, clear) = AfterRefusal(next, status.Error);
                state = next.State;
            }
            else
            {
                // no (fitting) answer of the API: keep what is known, try again later, a little less often each time
                _failures++;
                state = WebsiteState.Unreachable;
                next = next with { State = state, Problem = status.Error, LiveReported = false };
            }
            Set(next);
            wait = Policy.Next(state, _failures, status.RetryAfter);
        }
        if (clear) DiscardStored(token);
        LogState(state, status.Ok ? WebsiteError.None : status.Error, status.Ok
            ? $"connected as '{status.Value!.User.Display}' (request box: {(status.Value.MayUseRequests ? "allowed" : "not allowed")})"
            : status.Detail);
        LogLive(live, config.StreamHost);
        Raise();

        // the hosts may only now be known (the first status of a session), so "live" is decided again for the song.
        // Switched off in Settings: the song stays due, so switching it on again sends the one on air
        bool push;
        lock (_gate) push = config.SendNowPlaying && status.Ok && status.Value!.MayNowPlaying && _npTitle != null && !_npSent &&
                            StationHosts.ReportLive(_encoder, config.StreamHost, _hosts);
        if (push) await PushNowPlayingAsync(gen, token, linked.Token).ConfigureAwait(false);
        if (fetch) await FetchRequestsAsync(gen, token, status.Value!, linked.Token).ConfigureAwait(false);
        return wait;
    }

    /// <summary>
    /// Sends the song on air to the website's list. Done when the website answered (written, a repeat, or not a song);
    /// a title it refuses as unusable is not sent again either. No answer: it stays due, for the next round.
    /// </summary>
    private async Task PushNowPlayingAsync(int gen, WebsiteToken token, CancellationToken ct)
    {
        string title; int listeners;
        lock (_gate)
        {
            if (_npTitle == null || _npSent) return;
            title = _npTitle; listeners = _listeners ?? 0;
        }
        var r = await _client.NowPlayingAsync(token, title, listeners, ct).ConfigureAwait(false);
        bool clear = false, changed = false;
        lock (_gate)
        {
            if (gen != _gen) return;
            if (r.Ok || r.Error == WebsiteError.BadRequest)
            {
                if (_npTitle == title) _npSent = true;     // a newer song meanwhile stays due
            }
            else if (IsRefusal(r.Error))
            {
                WebsiteSnapshot next;
                (next, clear) = AfterRefusal(_snap, r.Error);
                changed = Set(next);
            }
        }
        if (r.Ok) Report(false, r.Value!.Recorded ? $"Website: now playing sent ({listeners} listeners): {title}"
                                                  : $"Website: now playing not written by the website ({r.Value.Reason}): {title}");
        else Report(true, $"Website: now playing could not be sent{(r.Error == WebsiteError.BadRequest ? " (the website refused the title)" : ", tried again later")}: {r.Detail}");
        if (clear) DiscardStored(token);
        if (changed) Raise();
    }

    private async Task FetchRequestsAsync(int gen, WebsiteToken token, WebsiteStatus status, CancellationToken ct)
    {
        lock (_gate) _forceRequests = false;              // an action during the call asks for another fetch
        var r = await _client.RequestsAsync(token, ct).ConfigureAwait(false);
        bool clear = false;
        lock (_gate)
        {
            if (gen != _gen || !_wantRequests) return;
            if (r.Ok)
            {
                _listOpen = status.OpenRequests; _listNewest = status.NewestVid;
                var list = r.Value!;
                Set(_snap with { Requests = list.Requests, BoxOpen = list.BoxOpen ?? _snap.BoxOpen, OpenRequests = list.Requests.Count });
            }
            else
            {
                var (next, c) = AfterRefusal(_snap, r.Error);
                clear = c;
                _forceRequests = true;                    // try again at the next round
                Set(next);
            }
        }
        if (!r.Ok) Report(true, "Website: the requests could not be fetched: " + r.Detail);
        if (clear) DiscardStored(token);
        Raise();
    }

    /// <summary>The website answered and said no (as opposed to no answer, or one that does not fit).</summary>
    internal static bool IsRefusal(WebsiteError e) => e is WebsiteError.NotLoggedIn or WebsiteError.AccountBlocked or
        WebsiteError.EmailUnverified or WebsiteError.IpBanned or WebsiteError.ApiDisabled or WebsiteError.NoRights;

    /// <summary>
    /// What a refusal of the website means for the link (the same for every call). Returns whether the kept login must
    /// be thrown away (only when the website said it is no longer valid).
    /// </summary>
    private (WebsiteSnapshot Next, bool ClearLogin) AfterRefusal(WebsiteSnapshot s, WebsiteError error)
    {
        switch (error)
        {
            case WebsiteError.NotLoggedIn:
                _token = null; NewGeneration();
                return (new WebsiteSnapshot { State = WebsiteState.NotLoggedIn, Problem = WebsiteError.NotLoggedIn }, true);
            case WebsiteError.AccountBlocked or WebsiteError.EmailUnverified or WebsiteError.IpBanned:
                return (s with { State = WebsiteState.Blocked, Problem = error, Requests = null, BoxOpen = null, MayUseRequests = false, LiveReported = false }, false);
            case WebsiteError.ApiDisabled:
                return (s with { State = WebsiteState.Disabled, Problem = error, Requests = null, BoxOpen = null, LiveReported = false }, false);
            case WebsiteError.NoRights:
                return (s with { State = WebsiteState.NoRights, Problem = WebsiteError.None, MayUseRequests = false, Requests = null }, false);
            default:
                return (s, false);
        }
    }

    // ------------------------------------------------------------------ helpers

    private void Publish(int gen, Func<WebsiteSnapshot, WebsiteSnapshot> make)
    {
        bool changed;
        lock (_gate)
        {
            if (gen != _gen) return;
            changed = Set(make(_snap));
        }
        if (changed) Raise();
    }

    /// <summary>Called under the lock. True when the picture really changed.</summary>
    private bool Set(WebsiteSnapshot next)
    {
        if (next == _snap) return false;
        _snap = next;
        return true;
    }

    private void Raise()
    {
        if (Volatile.Read(ref _disposed)) return;
        try { Changed?.Invoke(); } catch (Exception ex) { Report(true, "Website: a screen update failed: " + ex.Message); }
    }

    private void Wake()
    {
        try { if (_wake.CurrentCount == 0) _wake.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Called under the lock: answers still on their way belong to the old situation and are thrown away.</summary>
    private void NewGeneration()
    {
        _gen++;
        _ = _round.CancelAsync();
        _round = new CancellationTokenSource();
        _forceRequests = true;
        _listOpen = -1; _listNewest = -1;
        _hostsFromStatus = false;
        _hosts = _config.KnownHosts;
        _logged = "";
    }

    private WebsiteToken? SafeLoad()
    {
        try { return _store.Load(); } catch (Exception) { return null; }
    }

    /// <summary>Removes the kept login, unless a newer one (a login meanwhile) has replaced it.</summary>
    private void DiscardStored(WebsiteToken token)
    {
        try { if (SafeLoad() is not { } kept || kept == token) _store.Clear(); }
        catch (Exception ex) { Report(true, "Website: the login could not be removed from this PC: " + ex.Message); }
    }

    /// <summary>Writes a change of state once (not every 30 s).</summary>
    private void LogState(WebsiteState state, WebsiteError problem, string detail)
    {
        var key = $"{state}/{problem}";
        lock (_gate) { if (key == _logged) return; _logged = key; }
        Report(state is not (WebsiteState.Connected or WebsiteState.NoRights), $"Website: {state}: {detail}");
    }

    private void LogLive(bool live, string host)
    {
        lock (_gate) { if (live == _liveLogged) return; _liveLogged = live; }
        Report(false, live ? $"Website: telling the website this PC is live (stream to {StationHosts.Normalize(host)})" : "Website: no longer telling the website this PC is live");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _life.Cancel();                                   // the loop and any call on its way stop; nothing is waited for
        _round.Cancel();
        if (_ownsClient) _client.Dispose();
    }
}
