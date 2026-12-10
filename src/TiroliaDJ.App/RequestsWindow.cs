using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TiroliaDJ.Core;
using TiroliaDJ.Core.Website;

namespace TiroliaDJ.App;

/// <summary>
/// The window "Verzoekjes": the requests from the website, with a large button to open or close the request box and a
/// card per request (time, name, songs, message) with "Goedkeuren" and "Afkeuren". A window of its own, so a DJ can put
/// it on a second screen; it comes back where it was (<see cref="Place"/>, <see cref="Spot"/>). Everything it shows comes
/// from the session's snapshot; every click only starts a background call, so nothing here ever waits for the website.
/// </summary>
public sealed class RequestsWindow : PlacedWindow
{
    public const double DefaultWidth = 520, DefaultHeight = 640;

    private readonly WebsiteSession? _session;
    private readonly Button _box = new() { Classes = { "big" } };
    private readonly TextBlock _state = new() { TextWrapping = TextWrapping.Wrap, FontSize = 15, Classes = { "muted" } };
    private readonly TextBlock _notice = new() { TextWrapping = TextWrapping.Wrap, FontSize = 15, FontWeight = FontWeight.SemiBold };
    private readonly Button _settings = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly StackPanel _cards = new() { Spacing = 8, Margin = new Thickness(12, 0, 12, 12) };
    private readonly TextBlock _updated = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" } };
    private WebsiteSnapshot _shown = WebsiteSnapshot.Off;
    private (IReadOnlyList<WebsiteRequest>? List, IReadOnlySet<long> Busy, bool CanAct, string Lang)? _cardsFor;

    /// <summary>The DJ asked for the website settings (shown while not logged in or the address is wrong).</summary>
    public event Action? SettingsRequested;

    /// <param name="session">null for screenshots: then the window only shows what <see cref="ShowSnapshot"/> gives it.</param>
    internal RequestsWindow(WebsiteSession? session) : base(DefaultWidth, DefaultHeight)
    {
        _session = session;
        Title = Loc.T("WebRequestsTitle");
        Icon = AppIcons.Current;
        MinWidth = 380; MinHeight = 300;

        _box.Click += (_, _) =>
        {
            if (_session == null || !_shown.CanAct || _shown.BoxBusy || _shown.BoxOpen is not { } open) return;
            _session.SetBox(!open);
        };
        _settings.Click += (_, _) => SettingsRequested?.Invoke();

        var top = new StackPanel { Spacing = 8, Margin = new Thickness(12), Children = { _box, _state, _settings, _notice } };
        var bottom = new Border { Classes = { "dialogbar" }, Padding = new Thickness(12, 6), Child = _updated };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        Content = new DockPanel { Children = { top, bottom, new ScrollViewer { Content = _cards } } };

        Loc.I.LanguageChanged += OnLanguageChanged;
        if (_session != null) _session.Changed += OnSessionChanged;
        Closed += (_, _) =>
        {
            Loc.I.LanguageChanged -= OnLanguageChanged;
            if (_session != null) _session.Changed -= OnSessionChanged;
        };
        ShowSnapshot(_session?.Snapshot ?? WebsiteSnapshot.Off);
    }

    // the session raises this on a background thread: the window reads the newest snapshot on its own thread
    private void OnSessionChanged() => Dispatcher.UIThread.Post(() => { if (IsVisible && _session != null) ShowSnapshot(_session.Snapshot); });

    private void OnLanguageChanged() => Dispatcher.UIThread.Post(() =>
    {
        Title = Loc.T("WebRequestsTitle");
        _cardsFor = null;
        ShowSnapshot(_shown);
    });

    /// <summary>Shows one picture of the website (also used by tools/SkinShots).</summary>
    internal void ShowSnapshot(WebsiteSnapshot s)
    {
        _shown = s;
        bool connected = s.State == WebsiteState.Connected;

        // the request box: open = accent, closed = grey; only clickable while the website listens
        bool knownBox = s.BoxOpen != null && (connected || s.State is WebsiteState.Unreachable or WebsiteState.Checking);
        _box.IsVisible = knownBox || connected;
        _box.Content = s.BoxOpen switch { true => Loc.T("WebBoxOpen"), false => Loc.T("WebBoxClosed"), _ => Loc.T("WebBoxUnknown") };
        _box.Classes.Set("primary", s.BoxOpen == true);
        _box.IsEnabled = s.CanAct && !s.BoxBusy && s.BoxOpen != null;
        ToolTip.SetTip(_box, s.BoxOpen switch { true => Loc.T("WebBoxOpenTip"), false => Loc.T("WebBoxClosedTip"), _ => null });

        // where the link stands, in plain words: only when something is not as usual
        _state.Text = connected ? "" : WebsiteTexts.StatusLine(s);
        _state.IsVisible = !connected;
        _settings.Content = Loc.T("WebMenuSettings");
        _settings.IsVisible = s.State is WebsiteState.NotLoggedIn or WebsiteState.Off ||
                              s.State == WebsiteState.Unreachable && s.Problem == WebsiteError.WrongAddress;

        var notice = WebsiteTexts.Notice(s.Notice);
        _notice.Text = notice ?? "";
        _notice.IsVisible = notice != null;
        _updated.Text = s.UpdatedAt is { } at ? Loc.T("WebUpdatedAt", at.ToString("HH:mm")) : "";

        var key = (s.Requests, s.Busy, s.CanAct, Loc.I.Language);
        if (_cardsFor is { } k && ReferenceEquals(k.List, key.Requests) && ReferenceEquals(k.Busy, key.Busy) && k.CanAct == key.CanAct && k.Lang == key.Language) return;
        _cardsFor = key;
        BuildCards(s);
    }

    private void BuildCards(WebsiteSnapshot s)
    {
        _cards.Children.Clear();
        if (s.Requests == null)
        {
            if (s.CanAct) _cards.Children.Add(Muted(Loc.T("WebLoadingRequests")));
            return;
        }
        if (s.Requests.Count == 0) { _cards.Children.Add(Muted(Loc.T("WebNoRequests"))); return; }
        foreach (var r in s.Requests) _cards.Children.Add(Card(r, s.CanAct && !s.Busy.Contains(r.Vid)));
    }

    private static TextBlock Muted(string text) =>
        new() { Text = text, FontSize = 15, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8), Classes = { "muted" } };

    /// <summary>One request: everything as plain text (the website already removed markup); never the requester's IP.</summary>
    private Border Card(WebsiteRequest r, bool canAct)
    {
        var rows = new StackPanel { Spacing = 6 };
        var when = new TextBlock { Text = WebsiteTexts.When(r.Time), Classes = { "label" }, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(when, Dock.Right);
        rows.Children.Add(new DockPanel
        {
            Children =
            {
                when,
                new TextBlock { Text = r.Name, FontSize = 17, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
            },
        });
        AddLine(rows, "WebSong1", r.Song1);
        AddLine(rows, "WebSong2", r.Song2);
        AddLine(rows, "WebMessage", r.Message);

        var approve = new Button { Content = Loc.T("WebApprove"), Classes = { "primary" }, IsEnabled = canAct };
        var reject = new Button { Content = Loc.T("WebReject"), IsEnabled = canAct };
        ToolTip.SetTip(approve, Loc.T("WebApproveTip"));
        ToolTip.SetTip(reject, Loc.T("WebRejectTip"));
        approve.Click += (_, _) => _session?.Handle(r, approve: true);       // no question first, as on the website
        reject.Click += (_, _) => _session?.Handle(r, approve: false);
        rows.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 4, 0, 0), Children = { approve, reject },
        });
        return new Border { Classes = { "card" }, Child = rows };
    }

    private static void AddLine(StackPanel rows, string labelKey, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        rows.Children.Add(new StackPanel
        {
            Spacing = 0,
            Children =
            {
                new TextBlock { Text = Loc.T(labelKey), Classes = { "label" } },
                new TextBlock { Text = text.Trim(), TextWrapping = TextWrapping.Wrap },
            },
        });
    }
}
