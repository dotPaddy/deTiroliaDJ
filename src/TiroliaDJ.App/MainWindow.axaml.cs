using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Track = TiroliaDJ.Core.Track;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TiroliaDJ.Core;
using TiroliaDJ.Core.Audio;
using TiroliaDJ.Core.Library;
using TiroliaDJ.Core.Streaming;
using TiroliaDJ.Core.Website;

namespace TiroliaDJ.App;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly LibraryDb _db;
    private readonly AudioEngine _engine = new();
    private readonly LoudnessNormalizer _normalizer;
    private readonly LoudnessBatch _loudnessBatch = new();
    private readonly StreamEncoder _encoder;
    private readonly ObservableCollection<Track> _queue = new();
    private readonly ObservableCollection<HistoryEntry> _history = new();
    private readonly DispatcherTimer _queueSave = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _uiTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private readonly Random _rng = new();
    private List<Track> _shown = new();
    private List<Category> _categories = new();

    private void OnSkinChanged() => Dispatcher.UIThread.Post(() => { UpdateStreamButton(); UpdateTabVisuals(); });

    /// <summary>One colour rule: grey = off, red = on air, amber = connecting or trying again.</summary>
    private void UpdateStreamButton()
    {
        var state = StreamState;
        StreamBtn.Content = Loc.T(state == EncoderState.Stopped ? "StreamStart" : "StreamStop");
        // classes, not local colours: Fluent's own hover style would otherwise turn the red button grey exactly when the
        // DJ points at it to stop the stream
        StreamBtn.Classes.Set("onair", state == EncoderState.Live);
        StreamBtn.Classes.Set("warn", state is EncoderState.Connecting or EncoderState.Error);
    }

    /// <summary>The encoder's state; tools/SkinShots can show the bar as if on the air (<see cref="DemoOnAir"/>).</summary>
    private EncoderState StreamState => _demoOnAir ? EncoderState.Live : _encoder.State;

    // ---------------------------------------------------------------- window place

    /// <summary>tools/SkinShots renders at a fixed size and leaves the place alone.</summary>
    internal bool RestorePlacement { get; init; } = true;
    private WindowPlacement? _normalBounds;
    private WindowState _lastState = WindowState.Normal;                // the state before a minimise

    /// <summary>
    /// First start: maximised, so the default layout fills the screen. Later: where it was, unless that place is no longer
    /// on any screen (a second monitor that is gone, a smaller laptop screen): then maximised on the main screen.
    /// </summary>
    private void RestoreWindowPlacement()
    {
        var w = _settings.Window;
        if (w != null && w.Width >= MinWidth && w.Height >= MinHeight)
        {
            var corner = new PixelPoint(w.X + 40, w.Y + 20);
            var screen = Screens.All.FirstOrDefault(s => s.WorkingArea.Contains(corner));
            if (screen != null)
            {
                // never larger than that screen (a size saved on a big monitor, shown on a laptop); Width is in DIPs
                double maxW = screen.WorkingArea.Width / screen.Scaling, maxH = screen.WorkingArea.Height / screen.Scaling;
                Position = new PixelPoint(w.X, w.Y);
                Width = Math.Min(w.Width, maxW); Height = Math.Min(w.Height, maxH);
                _normalBounds = w;
                if (w.Maximized) WindowState = WindowState.Maximized;
                return;
            }
        }
        WindowState = WindowState.Maximized;
    }

    /// <summary>The normal (not maximised) place, kept up to date so it can be saved also when the window is closed maximised.</summary>
    private void RememberNormalBounds()
    {
        if (WindowState != WindowState.Normal || !IsVisible) return;
        _normalBounds = new WindowPlacement { X = Position.X, Y = Position.Y, Width = Bounds.Width, Height = Bounds.Height };
    }

    private void SaveWindowPlacement()
    {
        if (!RestorePlacement) return;
        bool maximized = (WindowState == WindowState.Minimized ? _lastState : WindowState) == WindowState.Maximized;
        // Never been "normal" (opened maximised at the first start): the normal size stays the design size, near the
        // top left of the main screen, instead of the full-screen rectangle of the maximised window.
        var origin = Screens.Primary?.WorkingArea.Position ?? new PixelPoint(0, 0);
        var p = _normalBounds ?? new WindowPlacement { X = origin.X + 40, Y = origin.Y + 40, Width = 1200, Height = 820 };
        _settings.Window = new WindowPlacement { X = p.X, Y = p.Y, Width = p.Width, Height = p.Height, Maximized = maximized };
    }

    // ---------------------------------------------------------------- on-air bar

    private long? _liveSince;                                          // Environment.TickCount64: no jump at a DST change

    /// <summary>The bar under the menu: stream, microphone and Auto DJ at a glance, 12 times a second. Only classes and texts change.</summary>
    private void RefreshOnAirBar()
    {
        var state = StreamState;
        if (state == EncoderState.Live) _liveSince ??= Environment.TickCount64; else _liveSince = null;
        StreamTile.Classes.Set("onair", state == EncoderState.Live);
        StreamTile.Classes.Set("warn", state is EncoderState.Connecting or EncoderState.Error);
        StreamTileText.Text = state switch
        {
            EncoderState.Live => Loc.T("BarOnAir", TimeSpan.FromMilliseconds(Environment.TickCount64 - _liveSince!.Value).ToString(@"hh\:mm\:ss")),
            EncoderState.Stopped => Loc.T("BarStreamOff"),
            _ => Loc.T("BarConnecting"),
        };
        RefreshListeners(state);
        RefreshWebsiteTile();

        bool mic = _engine.Mic.OnAir;
        MicTile.Classes.Set("onair", mic);
        MicTileText.Text = Loc.T(mic ? "BarMicLive" : "BarMicOff");

        bool auto = _engine.AutoDj, hold = auto && _engine.AutoHold;
        AutoDjTile.Classes.Set("on", auto && !hold);
        AutoDjTile.Classes.Set("warn", hold);
        AutoDjTileText.Text = Loc.T(!auto ? "BarAutoDjOff" : hold ? "BarAutoDjHold" : "BarAutoDjOn");

        BarClock.Text = DateTime.Now.ToString("HH:mm:ss");
    }

    // ---------------------------------------------------------------- listener count (A1)

    /// <summary>Asks the stream server in the background while live; never touches the stream, the audio or StatusText.</summary>
    private readonly ListenerStats _listenerStats = new();
    /// <summary>The latest count, copied on the UI thread.</summary>
    private ListenerSnapshot _listenerSnap = ListenerSnapshot.None;
    private string? _listenerTip;
    private bool _demoOnAir;

    /// <summary>
    /// The second line of the stream tile: "22 luisteraars", only after the server answered, greyed while it is not
    /// up to date. The line keeps its room while empty, so the bar does not jump at going live or stopping.
    /// </summary>
    private void RefreshListeners(EncoderState state)
    {
        bool show = _settings.Listeners?.Show == true;
        ListenersRoom.IsVisible = show;                          // switched off: no room needed either
        var look = ListenerDisplay.Look(show, state, _listenerSnap);
        ListenersText.IsVisible = look != ListenerLook.Hidden;
        if (look != ListenerLook.Hidden) ListenersText.Text = ListenerDisplay.Text(_listenerSnap.Listeners!.Value);
        ListenersText.Opacity = look == ListenerLook.Stale ? 0.6 : 1;
        var tip = ListenerDisplay.Tip(look, _listenerSnap);
        if (tip != _listenerTip) { _listenerTip = tip; ToolTip.SetTip(StreamTile, tip); }
    }

    // ---------------------------------------------------------------- the link with the website (A2)

    /// <summary>
    /// The website in the background: status, requests, the request box. Its problems never reach StatusText or the
    /// stream; they go to the log, the tile (grey), the window "Verzoekjes" and Settings > Website.
    /// </summary>
    private readonly WebsiteSession _website = new();
    /// <summary>The latest picture, copied on the UI thread.</summary>
    private WebsiteSnapshot _webSnap = WebsiteSnapshot.Off;
    private WebsiteSnapshot? _tileFor;
    private string? _tileLang;
    private RequestsWindow? _requestsWindow;
    private bool _settingsOpen, _demoWebsite;

    private bool WebsiteOn => _demoWebsite || _settings.Website?.Enabled == true;

    private void InitWebsite()
    {
        _website.Changed += () => Dispatcher.UIThread.Post(OnWebsiteChanged);
        _website.OnEncoderState(_encoder.State);
        _website.Configure(WebsiteConfig.From(_settings));      // nothing is sent while the link is off (the default)
        WebsiteTile.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left) OpenRequestsWindow(); };
        WebsiteRequestsItem.Click += (_, _) => OpenRequestsWindow();
        WebsiteOpenItem.Click += (_, _) => OpenWebsiteInBrowser();
        WebsiteSettingsItem.Click += async (_, _) => await OpenSettings(startPage: SettingsWindow.WebsitePage);
        UpdateWebsiteVisibility();
    }

    private void OnWebsiteChanged()
    {
        if (_closing || _demoWebsite) return;
        _webSnap = _website.Snapshot;
        // a fresh status: the station's servers, the listener address while it comes from the website, the account's
        // names. Not while Settings is open: its boxes show the old values and would take the new ones for typed ones.
        if (_settingsOpen || !WebsiteSync.Apply(_settings, _webSnap)) return;
        _listenerStats.Configure(ListenerSource.From(_settings));
        SaveSettingsQuietly();
    }

    /// <summary>For the website's changes: a failure goes to the log, never to the status line.</summary>
    private void SaveSettingsQuietly()
    {
        if (!_settings.TrySave(out var error)) Log.Warn("Website: the settings could not be saved: " + error);
    }

    /// <summary>The menu "Website" and the tile exist only while the link is switched on.</summary>
    private void UpdateWebsiteVisibility()
    {
        WebsiteMenu.IsVisible = WebsiteOn;
        WebsiteTile.IsVisible = WebsiteOn;
        if (!WebsiteOn) _requestsWindow?.Close();
    }

    // ---------------------------------------------------------------- stations (USER 24 nov)

    private bool _fillingStations;

    private void InitStationPicker() => RefreshStationPicker();

    /// <summary>
    /// The button next to "Stream starten": the name of the station the stream goes to and an arrow. A click opens the
    /// list of stations (USER 25 nov; it was a drop-down list with a label). Only with more than one station.
    /// </summary>
    private void RefreshStationPicker()
    {
        var list = _settings.Stations;
        int current = Math.Max(0, list.IndexOf(_settings.Station));
        StationMenuBtn.IsVisible = list.Count > 1;
        StationMenuBtn.Content = list[current].Label(current) + "  ▾";
        var items = new List<MenuItem>();
        for (int i = 0; i < list.Count; i++)
        {
            int index = i;
            var item = new MenuItem { Header = list[i].Label(i), ToggleType = MenuItemToggleType.Radio, IsChecked = i == current };
            item.Click += (_, _) => { PickStation(index); RefreshStationPicker(); };
            items.Add(item);
        }
        StationMenuBtn.Flyout = new MenuFlyout { ItemsSource = items, Placement = PlacementMode.BottomEdgeAlignedRight };
        StationMenuBtn.IsEnabled = _encoder.State == EncoderState.Stopped;
    }

    private void PickStation(int index)
    {
        var list = _settings.Stations;
        if (index < 0 || index >= list.Count || list[index].Id == _settings.Station.Id) return;
        if (_encoder.State != EncoderState.Stopped) { RefreshStationPicker(); return; }     // never in the middle of a show
        _settings.ActiveStation = list[index].Id;
        Log.Info($"Station: '{list[index].Label(index)}' is the station in use now");
        _website.Configure(WebsiteConfig.From(_settings));     // the website link of this station (or none)
        UpdateWebsiteVisibility();
        _listenerStats.Configure(ListenerSource.From(_settings));
        RefreshStreamTitle();                                  // this station's title template, not the previous one's
        SaveSettingsQuietly();
    }

    /// <summary>The song the listeners hear now (in a crossfade the one coming in), or the one that is paused; null: nothing.</summary>
    private Track? TrackOnAir() =>
        _engine.OnAirDeck?.Track ?? new[] { _engine.DeckA, _engine.DeckB }.FirstOrDefault(d => d.State == DeckState.Paused)?.Track;

    /// <summary>
    /// Gives the stream the title of what plays now, in the words of the station in use, or no title when nothing plays.
    /// For "Stream starten" and for another station: the encoder keeps the last title it got and sends it when the stream
    /// goes live, and that was the last song of an earlier show, or a title in the words of the previous station, with
    /// its DJ name in front (review 25 nov, 2.5). Only while the stream is off: a live stream keeps its title.
    /// </summary>
    private void RefreshStreamTitle()
    {
        if (_encoder.State != EncoderState.Stopped) return;
        _encoder.UpdateNowPlaying(TrackOnAir() is { } t ? CaptionTemplate.Render(_settings.Stream.CaptionTemplate, t) : "");
    }

    /// <summary>12 times a second from the on-air bar; the texts are only worked out again when something changed.</summary>
    private void RefreshWebsiteTile()
    {
        if (!WebsiteTile.IsVisible) return;
        if (ReferenceEquals(_tileFor, _webSnap) && _tileLang == Loc.I.Language) return;
        _tileFor = _webSnap; _tileLang = Loc.I.Language;
        var look = WebsiteTexts.Tile(_webSnap);
        WebsiteTile.Classes.Set("on", look.Accent);             // accent or grey, nothing else
        WebsiteTileText.Text = look.Text;
        WebsiteTileSub.Text = look.Sub ?? "";
        WebsiteTileSub.IsVisible = look.Sub != null;
    }

    /// <summary>
    /// Opens the window "Verzoekjes" where it was (also on a second screen), or brings it to the front. At the start of
    /// the app (<paramref name="activate"/> false) it comes back without taking the focus from the main window.
    /// </summary>
    private void OpenRequestsWindow(bool activate = true)
    {
        if (!WebsiteOn || _closing) return;
        if (_requestsWindow is { } open)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            if (activate) open.Activate();
            return;
        }
        var w = new RequestsWindow(_demoWebsite ? null : _website) { ShowActivated = activate };
        _requestsStation = _settings.Station.Id;               // its place is kept with this station, also after a switch
        w.Place(_settings.Website.RequestsWindow, this);
        HookMicKeys(w);                                        // F8/F9 work here too: it has the focus during a show
        w.SettingsRequested += async () => { if (!_settingsOpen) await OpenSettings(startPage: SettingsWindow.WebsitePage); };
        w.Closing += (_, _) =>
        {
            if (_closing) return;                              // the app closes: Shutdown kept it as open
            RememberRequestsWindow(w, open: false);            // closed by the DJ: where it was, and that it is closed
            SaveSettingsQuietly();
        };
        w.Closed += (_, _) =>
        {
            if (ReferenceEquals(_requestsWindow, w)) _requestsWindow = null;
            _website.RequestsWanted = false;                   // the list is no longer fetched
            _engine.Mic.SetPushToTalk(false);                  // closed while F9 was held: never stay on air
        };
        _requestsWindow = w;
        if (_demoWebsite) w.ShowSnapshot(_webSnap);
        w.Show(this);                                          // stays above the main window, also on another screen
        if (!_demoWebsite) _website.RequestsWanted = true;
    }

    private string _requestsStation = "";                      // the station the window Verzoekjes was opened for

    /// <summary>
    /// Notes the window's place (while it still exists) with the station it was opened for; a failure only costs the
    /// remembered place. Not with the station in use: when the DJ picks a station without the website link the window
    /// closes AFTER the switch, and its place and "closed" landed with that other station (review 25 nov, 1.3).
    /// </summary>
    private void RememberRequestsWindow(RequestsWindow w, bool open)
    {
        try
        {
            var station = _settings.Stations.Find(p => p.Id == _requestsStation);
            if (station != null) station.Website.RequestsWindow = w.Spot(open);      // removed meanwhile: nothing to keep
        }
        catch (Exception ex) { Log.Warn("Website: the place of the window Verzoekjes could not be read: " + ex.Message); }
    }

    /// <summary>"Website openen": the website in the browser of the system (on a background task: never a hanging window).</summary>
    private void OpenWebsiteInBrowser()
    {
        var url = WebsiteAddress.Normalize(_settings.Website?.BaseUrl);
        if (url == null) { Log.Warn("Website: the address in Settings is not usable; nothing was opened"); return; }
        Task.Run(() =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url + "/") { UseShellExecute = true }); }
            catch (Exception ex) { Log.Warn("Website: the browser could not be opened: " + ex.Message); }
        });
    }

    /// <summary>For the designer and tools/SkinShots: opens the library of this PC directly.</summary>
    public MainWindow() : this(new LibraryDb(LibraryFile.DefaultPath)) { }

    /// <summary>The app opens the library itself first, so a damaged or locked file leads to a choice instead of a crash (H10).</summary>
    public MainWindow(LibraryDb db)
    {
        _db = db;
        _db.KeepMissingDays = _settings.KeepMissingDays;
        Loc.I.SetLanguage(_settings.Language);
        UiPrefs.I.HoverMode = _settings.HoverInfo;
        InitializeComponent();
        Icon = AppIcons.Current;
        SayStanding("Ready");
        InitWorkspaceUi();
        InitMic();
        InitJingles();
        Loc.I.LanguageChanged += OnLanguageChanged;
        _normalizer = new LoudnessNormalizer(_db);
        _engine.Normalizer = _normalizer;
        _engine.Leveling = _settings.Leveling;
        _engine.RadioStrength = _settings.RadioStrength;
        _engine.RadioTuning = _settings.RadioCustom;
        _engine.SetEq(_settings.Eq);
        // remember how fast this PC measures (only from runs that were long enough to be meaningful)
        _loudnessBatch.Finished += speed => Dispatcher.UIThread.Post(() =>
        {
            if (_loudnessBatch.Done >= 5 && speed > 0) { _settings.AnalysisSpeedX = Math.Round(speed, 1); SaveSettings(); }
        });
        _encoder = new StreamEncoder(_engine);
        // the count arrives on a background thread; the window reads the latest one on its own thread
        _listenerStats.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            _listenerSnap = _listenerStats.Snapshot;
            _website.OnListeners(_listenerSnap.Listeners);            // sent along with the song (0 while not known)
        });
        _listenerStats.Configure(ListenerSource.From(_settings));
        InitWebsite();
        InitStationPicker();
        UpdateStreamButton();
        SkinManager.Changed += OnSkinChanged;

        DeckAView.Bind(_engine, _engine.DeckA);
        DeckBView.Bind(_engine, _engine.DeckB);
        QueueList.ItemsSource = _queue;
        HistoryList.ItemsSource = _history;

        _engine.AutoDj = _settings.AutoDj; AutoDjBox.IsChecked = _settings.AutoDj;
        _engine.CrossfadeSeconds = _settings.CrossfadeSeconds; XfadeBox.Value = (decimal)_settings.CrossfadeSeconds;
        _engine.NextTrackProvider = NextTrack;
        _engine.TrackPrepared += (deck, t) =>
        {
            lock (_queueLock) _handedOut.Add(t);                       // NextTrack must not hand it out again meanwhile
            Dispatcher.UIThread.Post(() => OnTrackPrepared(deck, t));
        };
        // Eject on a prepared request means "skip this song": it is not put back in the queue
        _engine.PreparedTrackEjected += t => Dispatcher.UIThread.Post(() => { int i = IndexOfSame(_preparedRequests, t); if (i >= 0) _preparedRequests.RemoveAt(i); });
        _engine.TrackStarted += (_, t) => Dispatcher.UIThread.Post(() => OnTrackStarted(t));
        _engine.Jingles.Started += t => Dispatcher.UIThread.Post(() => { if (!_closing) AddToHistory(t, jingle: true); });
        _engine.Error += m => Dispatcher.UIThread.Post(() => { Log.Warn(m); StatusText.Text = m; });
        _engine.OutputLost += (main, reason) => Dispatcher.UIThread.Post(() => OnOutputLost(main, reason));
        _engine.MicLost += reason => Dispatcher.UIThread.Post(() => OnMicLost(reason));
        _deviceRetry.Tick += (_, _) => { try { RetryDevices(); } catch (Exception ex) { Log.Error("Device retry failed", ex); } };
        _encoder.StatusChanged += (state, text) => Dispatcher.UIThread.Post(() =>
        {
            if (state == EncoderState.Error) Log.Warn("Stream: " + text); else Log.Info("Stream: " + text);
            StatusText.Text = text;
            UpdateStreamButton();
            StationMenuBtn.IsEnabled = state == EncoderState.Stopped;     // another station only while the stream is off
            bool showBegins = state == EncoderState.Live && !_streamWasLive;   // the first time on the air since "Stream starten"
            if (state == EncoderState.Live) _streamWasLive = true;
            _listenerStats.OnEncoderState(state);                     // asks the server only while live
            // going live in the middle of a song: that song is on air now, so it goes to the website's list too
            if (state == EncoderState.Live && _engine.OnAirDeck?.Track is { } onAir)   // in a crossfade: the song coming in
                _website.OnNowPlaying(SourceConnection.TitleText(_settings.Stream, CaptionTemplate.Render(_settings.Stream.CaptionTemplate, onAir)));
            _website.OnEncoderState(state);                           // "live" for the website only while Live to the station
            // "Stream starten" also starts the music (USER 25 nov): now, with the stream on the air, so no note is lost
            // while it connects. Not after a reconnect, and not when music plays already.
            if (showBegins && _settings.StartMusicWithStream && !_closing) _engine.StartTheShow();
        });
        Dispatcher.UIThread.UnhandledException += OnUnhandledException;

        AutoDjBox.IsCheckedChanged += (_, _) => _engine.AutoDj = AutoDjBox.IsChecked == true;
        XfadeBox.ValueChanged += (_, _) => _engine.CrossfadeSeconds = (double)(XfadeBox.Value ?? 4);
        MasterVol.PropertyChanged += (_, e) =>
        {
            if (e.Property == Slider.ValueProperty) _engine.MasterVolume = (float)MasterVol.Value;
        };
        XfadeAB.Click += (_, _) => { if (!_engine.CrossfadeFrom(_engine.DeckA)) StatusText.Text = Loc.T("NeedAB"); };
        XfadeBA.Click += (_, _) => { if (!_engine.CrossfadeFrom(_engine.DeckB)) StatusText.Text = Loc.T("NeedBA"); };

        StreamBtn.Click += async (_, _) => await ToggleStream();
        SettingsMenuItem.Click += async (_, _) => await OpenSettings();
        PanelLibrary.ContextMenu = NewLibraryMenu();
        PanelQueue.ContextMenu = NewQueueMenu();
        TrackGrid.KeyDown += async (_, e) => { if (e.Key == Key.F2) { e.Handled = true; await EditSelectedTags(); } };
        QueueList.KeyDown += async (_, e) => { if (e.Key == Key.F2 && QueueList.SelectedItem is Track t) { e.Handled = true; await EditTags(new[] { t }); } };
        // a right-click on a song that is not selected yet selects it, so "Edit tags" acts on what was clicked
        TrackGrid.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(TrackGrid).Properties.IsRightButtonPressed) return;
            for (var v = e.Source as Visual; v != null; v = v.GetVisualParent())
                if (v is StyledElement { DataContext: Track clicked })
                {
                    if (!TrackGrid.SelectedItems.Contains(clicked)) TrackGrid.SelectedItem = clicked;
                    break;
                }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        // the queue is saved a moment after every change (so a crash or power cut loses nothing) and again on exit
        _queueSave.Tick += (_, _) => { _queueSave.Stop(); try { SaveQueue(); } catch (Exception ex) { Log.Error("Saving the queue failed", ex); } };
        _queue.CollectionChanged += (_, _) =>
        {
            lock (_queueLock) _queueSnapshot = _queue.ToList();         // Auto DJ reads this copy from its own thread
            _queueSave.Stop(); _queueSave.Start();
        };
        _searchDebounce.Tick += (_, _) => { _searchDebounce.Stop(); RefreshTracks(); };
        SearchBox.TextChanged += (_, _) => { _searchDebounce.Stop(); _searchDebounce.Start(); };   // wait for a pause in typing
        CategoryList.SelectionChanged += (_, _) => RefreshTracks();
        TrackGrid.DoubleTapped += async (_, _) => await LoadToFreeDeck();
        LoadABtn.Click += async (_, _) => await LoadTo(_engine.DeckA);
        LoadBBtn.Click += async (_, _) => await LoadTo(_engine.DeckB);
        QueueBtn.Click += (_, _) => { foreach (var t in Selected()) _queue.Add(t); };
        PreviewBtn.Click += async (_, _) =>
        {
            if (Selected().FirstOrDefault() is not { } t) return;
            if (IsPreviewing(t)) _engine.StopCue();
            else await GuardAsync(() => _engine.PreviewOnCueAsync(t));
            UpdatePreviewButton();
        };

        QueueRemoveBtn.Click += (_, _) => { if (QueueList.SelectedItem is Track t) _queue.Remove(t); };
        QueueClearBtn.Click += async (_, _) =>
        {
            if (RiskyActions.ClearQueueNeedsConfirm(_queue.Count) &&
                !await Ask("AskClearQueueTitle", Loc.T("AskClearQueue", _queue.Count), "AskClearQueueYes", "AskClearQueueNo")) return;
            _queue.Clear();
        };
        QueueUpBtn.Click += (_, _) => MoveQueue(-1);
        QueueDownBtn.Click += (_, _) => MoveQueue(1);

        TrackDrag.Attach(QueueList, () => QueueList.SelectedItem is Track t ? new[] { t } : Array.Empty<Track>(),
                         fromQueue: true, indexAt: QueueRowAt);
        TrackDrag.Attach(TrackGrid, () => TrackGrid.SelectedItems.Cast<Track>().ToList(), fromQueue: false);
        // a song from the history can be played again: drag it back into the queue (or onto a deck)
        TrackDrag.Attach(HistoryList, () => HistoryList.SelectedItem is HistoryEntry h ? new[] { h.Track } : Array.Empty<Track>(), fromQueue: false);

        // the queue accepts tracks from the library (copy) and lets its own items be reordered (move)
        DragDrop.SetAllowDrop(PanelQueue, true);
        PanelQueue.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            bool has = TrackDrag.CurrentTracks is { Count: > 0 };
            e.DragEffects = has ? (TrackDrag.CurrentFromQueue ? DragDropEffects.Move : DragDropEffects.Copy) : DragDropEffects.None;
            if (!has) { QueueDropLine.IsVisible = false; return; }
            var (_, lineY) = QueueDropTarget(e);
            QueueDropLine.Margin = new Thickness(0, Math.Max(0, lineY - 1), 0, 0);
            QueueDropLine.IsVisible = true;
        });
        PanelQueue.AddHandler(DragDrop.DragLeaveEvent, (_, _) => QueueDropLine.IsVisible = false);
        PanelQueue.AddHandler(DragDrop.DropEvent, (_, e) => { QueueDropLine.IsVisible = false; OnQueueDrop(e); });
        DeckAView.TrackDropped += OnTrackDropped;
        DeckBView.TrackDropped += OnTrackDropped;
        DeckAView.IsLive = DeckBView.IsLive = () => _encoder.State != EncoderState.Stopped;   // reconnecting still counts as on air

        _uiTimer.Tick += (_, _) =>
        {
            try { RefreshUi(); } catch (Exception ex) { Log.Error("Screen refresh failed", ex); }
            try { CheckMicSignal(); } catch (Exception ex) { Log.Error("Microphone check failed", ex); }
            try { SyncCueAvailability(); } catch (Exception ex) { Log.Error("Cue availability failed", ex); }
            try { if (JinglesShown) _jinglesBoard.Refresh(); } catch (Exception ex) { Log.Error("Jingle board refresh failed", ex); }
        };
        _uiTimer.Start();

        PositionChanged += (_, _) => RememberNormalBounds();
        Resized += (_, _) => RememberNormalBounds();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState != WindowState.Minimized) _lastState = WindowState;
        };
        Opened += (_, _) =>
        {
            if (RestorePlacement) RestoreWindowPlacement();
            // a settings file of before 25 nov holds the stream password in readable text: keep it apart from now on
            if (_settings.MovePasswordsOutOfFile(out var moveError)) Log.Info("Settings: the stream password was moved out of settings.json.");
            else if (moveError != null) Log.Warn("Settings: the stream password could not be moved out of settings.json: " + moveError);
            var recovered = RecoverLibraryFolders();
            foreach (var f in _settings.LibraryFolders) { try { _db.AdoptUnassigned(f); } catch (ArgumentException) { } }
            RefreshCategories(); RefreshTracks();
            RestoreQueue();                       // before audio starts, so Auto DJ plays the saved queue first
            StartAudio();
            if (_settings.LibraryFolders.Count == 0 && _db.Count() == 0) SayStanding("LibNoFolders");
            // panel positions need the real workspace size, so apply once layout has run
            Dispatcher.UIThread.Post(LoadWorkspace, DispatcherPriority.Loaded);
            _ = ReportSettingsProblem(recovered);
            StartDailyBackup();
            // the window "Verzoekjes" comes back if it was open when the app closed
            if (RestorePlacement && WebsiteOn && _settings.Website.RequestsWindow?.Open == true)
                Dispatcher.UIThread.Post(() => OpenRequestsWindow(activate: false), DispatcherPriority.Background);   // F8/F9 keep working at once
            // and so does the jingle window, also without taking the focus
            if (RestorePlacement && _settings.Jingles.PoppedOut)
                Dispatcher.UIThread.Post(() => PopOutJingles(activate: false), DispatcherPriority.Background);
        };
        Closing += (_, e) =>
        {
            // Closing on the air asks first (H11) - not when Windows shuts down or the app closes itself
            if (!_closeConfirmed && !e.IsProgrammatic && e.CloseReason == WindowCloseReason.WindowClosing &&
                RiskyActions.CloseNeedsConfirm(_encoder.State, _engine.DeckA.State, _engine.DeckB.State))
            {
                e.Cancel = true;
                _ = AskToClose();
                return;
            }
            Shutdown();
        };
    }

    // ---------------------------------------------------------------- language and the status line

    private void OnLanguageChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_closing) return;
        var sel = CategoryList.SelectedIndex;
        RefreshCategories(); CategoryList.SelectedIndex = Math.Max(0, sel);
        UpdateCountText();
        UpdateStreamButton();
        RefreshStationPicker();             // a station without a name is "Zender 2" in the new language
        UpdatePreviewButton(force: true);   // its text is set from code once it has switched
        _cueSynced = false;                 // the cue tooltips are set from code too: re-apply them in the new language
        // a standing message still in the status line follows too (a DJ who switches language at the first start would
        // otherwise keep reading "Nog geen muziekmappen…" in the old language)
        if (_standing is { } st && StatusText.Text == st.Shown) SayStanding(st.Key, st.Args);
        UpdateJinglesNote();
    });

    /// <summary>The standing message shown last, as long as nothing else replaced it in the status line.</summary>
    private (string Key, object[] Args, string Shown)? _standing;

    /// <summary>
    /// A message about how things stand (ready, no music folders yet, press play): it is said again in the new language
    /// when the DJ switches. Messages about something that happened (an error, a scan result) stay as they were said.
    /// </summary>
    private void SayStanding(string key, params object[] args)
    {
        var text = args.Length == 0 ? Loc.T(key) : Loc.T(key, args);
        StatusText.Text = text;
        _standing = (key, args, text);
    }

    /// <summary>An unexpected error in a button or menu handler is written to the log and shown; the broadcast carries on.</summary>
    private void OnUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Unexpected error in the window", e.Exception);
        StatusText.Text = Loc.T("UiError", e.Exception.Message);
        e.Handled = true;
    }

    // ---------------------------------------------------------------- risky actions ask first (H11)

    private bool _closeConfirmed, _askingToClose;

    private async Task AskToClose()
    {
        if (_askingToClose) return;                                   // a second click on X while the question is open
        _askingToClose = true;
        try
        {
            bool streaming = _encoder.State is EncoderState.Live or EncoderState.Connecting;
            if (!await Ask("AskCloseTitle", Loc.T(streaming ? "AskCloseStream" : "AskCloseMusic"), "AskCloseYes",
                           streaming ? "KeepBroadcasting" : "AskEjectNo")) return;   // "keep playing" when there is no stream
            _closeConfirmed = true;
            Close();
        }
        finally { _askingToClose = false; }
    }

    /// <summary>The standard question: the action named on its button, the safe answer the default. A failure counts as "no".</summary>
    private async Task<bool> Ask(string titleKey, string message, string yesKey, string noKey)
    {
        try { return await ConfirmWindow.Ask(this, Loc.T(titleKey), message, Loc.T(yesKey), Loc.T(noKey)); }
        catch (Exception ex) { Log.Error("A confirmation could not be shown", ex); return false; }
    }

    // ---------------------------------------------------------------- daily library backup (H10)

    private readonly DispatcherTimer _backupTimer = new() { Interval = TimeSpan.FromMinutes(2) };   // not in the busy first minutes
    private int _backupRunning;

    /// <summary>Checks every hour whether a new backup is due (one a day); the work runs in the background at low disk priority.</summary>
    private void StartDailyBackup()
    {
        if (_db.FilePath == ":memory:") return;
        _backupTimer.Tick += (_, _) =>
        {
            _backupTimer.Interval = TimeSpan.FromHours(1);
            if (Interlocked.Exchange(ref _backupRunning, 1) == 1) return;
            var path = _db.FilePath;
            Task.Run(() =>
            {
                try
                {
                    if (LibraryFile.BackupIfDue(path, LibraryFile.BackupEvery) == BackupOutcome.Damaged)
                        Dispatcher.UIThread.Post(() => StatusText.Text = Loc.T("LibBackupDamaged"));
                }
                finally { Volatile.Write(ref _backupRunning, 0); }
            });
        };
        _backupTimer.Start();
    }

    private void Guard(Action a)
    {
        try { a(); } catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private async Task GuardAsync(Func<Task> a)
    {
        try { await a(); } catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    /// <summary>Saves the settings; a full disk or a locked file is reported in the status bar instead of closing the app.</summary>
    private bool SaveSettings()
    {
        if (_settings.TrySave(out var error)) return true;
        StatusText.Text = Loc.T("SettingsSaveFailed", error ?? "");
        return false;
    }

    /// <summary>Set when the window is closing: work that was waiting on a dialog must not touch the closed library.</summary>
    private bool _closing;

    /// <summary>
    /// Music folders that have tracks in the library but are missing from the settings (e.g. after the settings file was
    /// lost) are put back in the list, so the library stays complete and visible. Returns the folders that were added.
    /// </summary>
    private List<string> RecoverLibraryFolders()
    {
        try
        {
            var missing = LibraryReconcile.MissingFolders(_db.Sources().Select(s => s.Path), _settings.LibraryFolders);
            if (missing.Count > 0) { _settings.LibraryFolders.AddRange(missing); SaveSettings(); }
            return missing;
        }
        catch (Exception) { return new List<string>(); }
    }

    /// <summary>Tells the DJ, once, when the settings file was damaged and what was done about it.</summary>
    private async Task ReportSettingsProblem(List<string> recoveredFolders)
    {
        var lines = new List<string>();
        if (_settings.LoadResult == SettingsLoadResult.FromBackup) lines.Add(Loc.T("SettingsFromBackup"));
        if (_settings.LoadResult == SettingsLoadResult.Unreadable) lines.Add(Loc.T("SettingsUnreadable"));
        // a missing settings file next to a filled library also means the settings were lost
        if (_settings.LoadResult == SettingsLoadResult.NotFound && recoveredFolders.Count > 0) lines.Add(Loc.T("SettingsMissing"));
        if (lines.Count > 0 && _settings.UnreadableCopy != null) lines.Add(Loc.T("SettingsKeptCopy", _settings.UnreadableCopy));
        if (recoveredFolders.Count > 0) lines.Add(Loc.T("SettingsFoldersRecovered", string.Join(", ", recoveredFolders)));
        if (lines.Count == 0) return;
        Log.Warn("Settings problem at start-up: " + string.Join(" | ", lines));
        try { await ConfirmWindow.Inform(this, Loc.T("SettingsTitle"), string.Join("\n\n", lines)); }
        catch (Exception) { StatusText.Text = lines[0]; }
    }

    private static bool NoAudio => Environment.GetEnvironmentVariable("TIROLIADJ_NOAUDIO") == "1";   // screenshots and tests run without a sound device

    /// <summary>At start-up: open the sound devices. Unless the DJ chose otherwise, nothing goes on air until play is pressed.</summary>
    private void StartAudio()
    {
        if (NoAudio) return;
        if (!_settings.PlayAtStart) _engine.HoldAtStart();      // the first songs load, but nothing goes on air until play is pressed
        StartOutputs();
        StartMicCapture();
    }

    // ---------------------------------------------------------------- sound devices (see OutputRecovery for the rules)

    private OutputRecovery? _recovery;
    private OutputRecovery Recovery => _recovery ??= new OutputRecovery(_engine);
    private readonly DispatcherTimer _deviceRetry = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _micLost;
    private string? _lastDeviceStatus;

    /// <summary>
    /// Opens the outputs on the chosen devices, or brings them there. Used at start-up and after Settings; it never puts
    /// Auto DJ on hold, and a working output is only replaced once the new device has opened.
    /// </summary>
    private void StartOutputs()
    {
        if (NoAudio) return;
        Recovery.Main = _settings.MainDevice; Recovery.Cue = _settings.CueDevice;
        var (state, _) = Recovery.Step();
        if (state == OutputState.OnChosen) SayStanding(_engine.AutoHold ? "AutoHoldStart" : "AudioRunning");
        else ShowDeviceState(state, force: true);
        if (state != OutputState.OnChosen) RestartRetry();
    }

    /// <summary>
    /// An output stopped by itself (USB mixer or headset unplugged, a monitor with speakers asleep, a driver hiccup).
    /// The stream is fed by the speaker output, so it must come back at once.
    /// </summary>
    private void OnOutputLost(bool main, string reason)
    {
        if (_closing || NoAudio) return;
        if (!main) _engine.StopCue();                            // a preview must not come back on another device later
        Recovery.Lost(main);
        StatusText.Text = Loc.T(main ? "OutputLost" : "CueLost", reason);
        _lastDeviceStatus = StatusText.Text;                    // so that "the sound is back" follows once it is
        RetryDevices();
        RestartRetry();
    }

    /// <summary>The microphone stopped: switch it off (so it does not come back live by surprise) and keep watching for it.</summary>
    private void OnMicLost(string reason)
    {
        if (_closing || NoAudio) return;
        SwitchMicOff();
        StatusText.Text = Loc.T("MicLost", reason);
        _micLost = true;
        // a microphone that fails again soon after it came back is retried less and less often (30 s, doubling to 5 min)
        var now = DateTime.UtcNow;
        if (now - _micStartedAt < OutputRecovery.QuickFailure)
        {
            _micRetryAt = now + _micWait;
            _micWait = TimeSpan.FromTicks(Math.Min(_micWait.Ticks * 2, OutputRecovery.MaxBackoff.Ticks));
        }
        else { _micRetryAt = DateTime.MinValue; _micWait = OutputRecovery.FirstBackoff; }
        RestartRetry();
    }

    private DateTime _micStartedAt = DateTime.MinValue, _micRetryAt = DateTime.MinValue;
    private TimeSpan _micWait = OutputRecovery.FirstBackoff;

    private void SwitchMicOff()
    {
        if (!_engine.Mic.Toggle) return;
        _engine.Mic.Toggle = false;
        SyncMicPanel();
    }

    /// <summary>A DispatcherTimer whose handler once threw stays "enabled" but dead; stop and start revives it.</summary>
    private void RestartRetry() { _deviceRetry.Stop(); _deviceRetry.Start(); }

    private void RetryDevices()
    {
        if (_closing || NoAudio) { _deviceRetry.Stop(); return; }
        Recovery.Main = _settings.MainDevice; Recovery.Cue = _settings.CueDevice;
        var (state, changed) = Recovery.Step();
        ShowDeviceState(state, force: changed);

        if (_micLost && !MicOnChosen && DateTime.UtcNow >= _micRetryAt && MicCapture.DeviceAvailable(_settings.Mic.Device))
        {
            try
            {
                _engine.StartMic(_settings.Mic.Device);
                _micStartedAt = DateTime.UtcNow;
                _micLost = false;
                Log.Info("Microphone is back");
                StatusText.Text = Loc.T("MicBack");
            }
            catch (Exception ex) { Log.Warn("Microphone not back yet: " + ex.Message); }
        }
        if (state == OutputState.OnChosen && !_micLost) _deviceRetry.Stop();
    }

    /// <summary>Tells the DJ where the sound is. Each message once (not on every retry), the hold hint kept.</summary>
    private void ShowDeviceState(OutputState state, bool force)
    {
        string text = state switch
        {
            OutputState.OnChosen => Loc.T("OutputBack"),
            OutputState.MainOnStandard => Loc.T("OutputFallback", _settings.MainDevice),
            OutputState.CueMissing => Loc.T("CueMissing", _settings.CueDevice),
            _ => Loc.T("OutputNone"),
        };
        if (_engine.AutoHold) text += " " + Loc.T("AutoHoldStart");
        if (!force && text == _lastDeviceStatus) return;
        if (state == OutputState.OnChosen && _lastDeviceStatus == null) return;     // nothing was wrong: no "it is back"
        if (text != _lastDeviceStatus) Log.Info("Sound devices: " + state);
        _lastDeviceStatus = state == OutputState.OnChosen ? null : text;
        StatusText.Text = text;
    }

    /// <summary>
    /// After Settings: brings each sound device to what the settings say, if it is not there already. A chosen device
    /// that is not connected while the music runs on the standard device is left to the retry (no gap on every OK).
    /// </summary>
    private void ReopenDevicesIfNeeded()
    {
        if (NoAudio) return;
        Recovery.Main = _settings.MainDevice; Recovery.Cue = _settings.CueDevice;
        if (!Recovery.MainOnChosen || !Recovery.CueOnChosen)
        {
            var (state, changed) = Recovery.Step();
            ShowDeviceState(state, force: changed);
            if (state != OutputState.OnChosen) RestartRetry();
        }
        if (!MicOnChosen) StartMicCapture();
    }

    // The same rule as for the outputs: a chosen microphone that is not connected does not count.
    private bool MicOnChosen => _engine.MicOpenOn(_settings.Mic.Device)
                                && (_settings.Mic.Device == "" || MicCapture.DeviceAvailable(_settings.Mic.Device));

    private void StartMicCapture()
    {
        if (NoAudio) return;
        var device = _settings.Mic.Device;
        if (device != "" && !MicCapture.DeviceAvailable(device))
        {
            // never record from another input instead (a webcam microphone would go on air)
            Log.Warn($"Microphone '{device}' is not connected");
            _engine.StopMic();
            SwitchMicOff();
            StatusText.Text = Loc.T("MicMissing", device);
            _micLost = true;
            RestartRetry();
            return;
        }
        try { _engine.StartMic(device); _micStartedAt = DateTime.UtcNow; _micLost = false; }
        catch (Exception ex)
        {
            Log.Warn("Microphone could not start: " + ex.Message);
            SwitchMicOff();
            StatusText.Text = Loc.T("MicFailed", ex.Message);    // e.g. no microphone connected
            _micLost = true;                                     // comes back by itself once it is plugged in
            RestartRetry();
        }
    }

    /// <summary>A microphone that stops delivering without any error (some USB drivers) is treated like an unplugged one.</summary>
    private void CheckMicSignal()
    {
        if (NoAudio || _micLost || !_engine.MicRunning) return;
        if (_engine.Mic.MillisecondsSinceFeed < 3000) return;
        Log.Warn("Microphone delivers nothing for 3 seconds");
        _engine.Mic.CaptureStopped();
        try { OnMicLost("no signal"); }
        finally
        {
            var engine = _engine;
            ThreadPool.QueueUserWorkItem(_ => { try { engine.StopMic(); } catch (Exception ex) { Log.Warn("Stopping the silent microphone failed: " + ex.Message); } });
        }
    }

    private IEnumerable<Track> Selected() => TrackGrid.SelectedItems.Cast<Track>().ToList();

    private async Task LoadTo(DeckPlayer d)
    {
        if (Selected().FirstOrDefault() is not { } t) return;
        if (d.State == DeckState.Playing) { StatusText.Text = Loc.T("DeckOnAir", d.Name); return; }
        await GuardAsync(() => LoadByHand(d, t));                     // a prepared request is not lost
    }

    private Task LoadToFreeDeck()
    {
        var d = _engine.DeckA.State is DeckState.Empty or DeckState.Ready ? _engine.DeckA : _engine.DeckB;
        return LoadTo(d);
    }

    /// <summary>
    /// Drop on a deck: load it, start NOTHING (USER's decision of 17 Nov; it used to crossfade at once, so a slip of
    /// the mouse changed the music on air-21). Starting is the DJ's own act: the play button, a
    /// crossfade button - or no act at all, because a ready deck is taken automatically anyway when the playing
    /// deck reaches its end (AutoCrossfade), and Auto DJ starts a ready deck by itself when the station is silent.
    /// </summary>
    private async void OnTrackDropped(DeckPlayer deck, Track track, bool fromQueue)
    {
        if (deck.State == DeckState.Playing) { StatusText.Text = Loc.T("DropOther", deck.Name); return; }
        await GuardAsync(async () =>
        {
            if (!await LoadByHand(deck, track)) return;
            if (fromQueue)
            {
                // Now that the drop no longer plays at once, the song can sit Ready for minutes: register it as a
                // prepared request, like LoadTo does, so a restart keeps it and loading over it re-queues it.
                if (deck.State == DeckState.Ready && !deck.HasPlayed) _preparedRequests.Add(track);
                _queue.Remove(track);
            }
        });
    }

    /// <summary>
    /// Where a drop at the pointer would land: the insertion index and the Y position (inside the queue list)
    /// of the marker line. Over an item it is the item's top edge, or its bottom edge on the lower half;
    /// on empty space it is the end of the list.
    /// </summary>
    private (int Index, double LineY) QueueDropTarget(DragEventArgs e)
    {
        var items = QueueList.GetVisualDescendants().OfType<ListBoxItem>().ToList();
        double Top(ListBoxItem i) => i.TranslatePoint(new Point(0, 0), QueueList)?.Y ?? 0;

        var pos = e.GetPosition(QueueList);
        if (QueueList.InputHitTest(pos) is Visual hit)
        {
            for (var v = hit; v != null; v = v.GetVisualParent())
            {
                if (v is ListBoxItem { DataContext: Track over } item)
                {
                    int index = _queue.IndexOf(over);
                    bool lower = e.GetPosition(item).Y > item.Bounds.Height / 2;
                    return (lower ? index + 1 : index, Top(item) + (lower ? item.Bounds.Height : 0));
                }
            }
        }
        double end = items.Count == 0 ? 0 : items.Max(i => Top(i) + i.Bounds.Height);
        return (_queue.Count, end);
    }

    /// <summary>The row of the queue a press landed on (-1: not on a row), for a drag that starts there.</summary>
    private int QueueRowAt(Visual? pressed)
    {
        for (var v = pressed; v != null; v = v.GetVisualParent())
            if (v is ListBoxItem item) return QueueList.IndexFromContainer(item);
        return -1;
    }

    /// <summary>
    /// Drop on the queue: insert before the item under the pointer (after it when dropped on its lower half),
    /// or append when dropped on empty space. Items dragged from the queue itself are moved.
    /// </summary>
    private void OnQueueDrop(DragEventArgs e)
    {
        if (TrackDrag.CurrentTracks is not { Count: > 0 } tracks) return;

        var (target, _) = QueueDropTarget(e);

        if (TrackDrag.CurrentFromQueue)
        {
            // the row that was pressed. If the queue changed during the drag (Auto DJ took a song), find the song again;
            // if it is gone there is nothing to move, and a drag inside the queue never adds a song
            int src = TrackDrag.CurrentQueueIndex;
            if (src < 0 || src >= _queue.Count || !ReferenceEquals(_queue[src], tracks[0])) src = _queue.IndexOf(tracks[0]);
            if (src < 0) return;
            var moved = _queue[src];
            _queue.RemoveAt(src);
            if (target > src) target--;
            target = Math.Clamp(target, 0, _queue.Count);
            _queue.Insert(target, moved);
            QueueList.SelectedIndex = target;
        }
        else
        {
            foreach (var t in tracks) _queue.Insert(Math.Min(target++, _queue.Count), t);
        }
    }

    private void MoveQueue(int delta)
    {
        int i = QueueList.SelectedIndex, j = i + delta;
        if (i < 0 || j < 0 || j >= _queue.Count) return;
        _queue.Move(i, j); QueueList.SelectedIndex = j;
    }

    // ---------------------------------------------------------------- the queue and Auto DJ

    private readonly object _queueLock = new();
    private List<Track> _queueSnapshot = new();
    private readonly Queue<long> _recentlyPlayed = new();              // track ids, newest last
    /// <summary>Queued songs (requests) that Auto DJ has loaded into a deck but that have not played yet.</summary>
    private readonly List<Track> _preparedRequests = new();
    private readonly HashSet<Track> _handedOut = new(ReferenceEqualityComparer.Instance);   // loaded by Auto DJ, not yet seen by the screen

    /// <summary>
    /// Called on Auto DJ's thread: the first queued song that can be played, else a random one that has not played
    /// recently. The song stays in the queue until it has really been loaded (<see cref="OnTrackPrepared"/>), so a
    /// request on a USB stick that is not plugged in is kept and tried again later. Never waits for the screen.
    /// </summary>
    private Track? NextTrack()
    {
        List<Track> queue; List<long> avoid; HashSet<Track> handedOut;
        lock (_queueLock) { queue = _queueSnapshot; avoid = _recentlyPlayed.ToList(); handedOut = new(_handedOut, ReferenceEqualityComparer.Instance); }
        // the songs in the decks right now are not picked again either (the one that just started is not "recent" yet)
        foreach (var inDeck in new[] { _engine.DeckA.Track, _engine.DeckB.Track }) if (inDeck != null) avoid.Add(inDeck.Id);
        foreach (var t in queue)
        {
            if (ReferenceEquals(_engine.DeckA.Track, t) || ReferenceEquals(_engine.DeckB.Track, t) || handedOut.Contains(t)) continue;   // just loaded
            if (_engine.IsKnownUnavailable(t.Path)) continue;          // stays queued; tried again in a while
            return t;
        }
        for (int i = 0; i < 5; i++)
        {
            var r = _db.RandomTrack(avoid);
            if (r == null) return null;
            if (!_engine.IsKnownUnavailable(r.Path)) return r;
        }
        return null;
    }

    /// <summary>Auto DJ loaded a song: if it came from the queue, it moves from the queue to "prepared".</summary>
    private void OnTrackPrepared(DeckPlayer deck, Track t)
    {
        lock (_queueLock) _handedOut.Remove(t);
        int i = IndexOfSame(_queue, t);
        if (i < 0) return;                                             // a random song (or the DJ removed it meanwhile)
        bool inDeck = ReferenceEquals(deck.Track, t);
        if (!inDeck) return;                                           // replaced before we heard of it: it stays queued
        _queue.RemoveAt(i);
        if (deck.State == DeckState.Ready && !deck.HasPlayed) _preparedRequests.Add(t);   // (already on air: done)
    }

    private readonly Dictionary<DeckPlayer, int> _handLoads = new();

    /// <summary>
    /// A song is loaded by hand into a deck: if that deck held a prepared request, the request goes back to the queue.
    /// Opening the file can take seconds on a slow disk or share, so that happens on a background thread (K5); only the
    /// hand-over happens here. False when the deck went on air in the meantime, or when the DJ chose another song for
    /// this deck while this one was still opening: the last click wins, whichever file opens first.
    /// </summary>
    private async Task<bool> LoadByHand(DeckPlayer d, Track t)
    {
        int ticket = _handLoads[d] = _handLoads.GetValueOrDefault(d) + 1;    // the screen's thread only: no lock needed
        var prepared = await Task.Run(() => d.Prepare(t));
        if (_handLoads[d] != ticket) { prepared.Dispose(); return false; }   // a later choice for this deck
        if (d.State == DeckState.Playing)
        {
            prepared.Dispose();
            StatusText.Text = Loc.T("DeckOnAir", d.Name);
            return false;
        }
        var replaced = d.State == DeckState.Ready && !d.HasPlayed ? d.Track : null;
        d.Load(prepared);
        if (replaced != null && !ReferenceEquals(d.Track, replaced)) ReturnRequest(replaced);
        return true;
    }

    /// <summary>A prepared request was thrown out of its deck (ejected, or another song loaded over it): back to the front of the queue.</summary>
    private void ReturnRequest(Track t)
    {
        int i = IndexOfSame(_preparedRequests, t);
        if (i < 0) return;
        _preparedRequests.RemoveAt(i);
        _queue.Insert(0, t);
    }

    private static int IndexOfSame(IList<Track> list, Track t)
    {
        for (int i = 0; i < list.Count; i++) if (ReferenceEquals(list[i], t)) return i;
        return -1;
    }

    // demo hooks for tools/SkinShots
    internal AudioEngine DemoEngine => _engine;
    internal ObservableCollection<Track> DemoQueue => _queue;
    internal void DemoPlayed(Track t) => OnTrackStarted(t);
    internal void DemoRefresh() { RefreshCategories(); RefreshTracks(); }
    internal void DemoSelectRow(int index) { if (TrackGrid.ItemsSource is System.Collections.IList l && index < l.Count) TrackGrid.SelectedItem = l[index]; }
    /// <summary>Shows the request tile and menu as if the website had answered this; nothing is sent anywhere.</summary>
    internal void DemoWebsite(WebsiteSnapshot snapshot)
    {
        _demoWebsite = true;
        _webSnap = snapshot;
        UpdateWebsiteVisibility();
    }
    /// <summary>Shows the on-air bar as if live with this count, without a server: nothing is sent anywhere.</summary>
    internal void DemoOnAir(int listeners, int? peak)
    {
        _demoOnAir = true;
        _listenerSnap = new ListenerSnapshot(listeners, peak, false);
        UpdateStreamButton();
    }

    private void OnTrackStarted(Track t)
    {
        // a request that goes on air is done; and Auto DJ avoids repeating what played recently
        int p = IndexOfSame(_preparedRequests, t);
        if (p >= 0) { _preparedRequests.RemoveAt(p); SaveQueue(); }
        AddToHistory(t, jingle: t.IsJingle);
        // Everything a DECK plays is "now playing": the stream title and the website's list of played songs, a jingle
        // the DJ put on a deck too (decision USER 23 nov; it used to keep the song's title). A jingle of the jingle
        // board never comes here: it plays on its own player, over a song, and sends no title at all.
        var caption = CaptionTemplate.Render(_settings.Stream.CaptionTemplate, t);
        _encoder.UpdateNowPlaying(caption);
        // the website gets exactly the text the stream server gets ("Tekens in de titel" in Settings, USER 24 nov)
        _website.OnNowPlaying(SourceConnection.TitleText(_settings.Stream, caption));   // sent only while live to the station
        if (t.IsJingle) return;              // Auto DJ's "played recently" is about songs only
        lock (_queueLock)
        {
            _recentlyPlayed.Enqueue(t.Id);
            int keep = Math.Clamp(_libraryCount / 3, 1, 100);
            while (_recentlyPlayed.Count > keep) _recentlyPlayed.Dequeue();
        }
    }

    /// <summary>A line in the history; a jingle gets its mark (from the board, or from a deck).</summary>
    private void AddToHistory(Track t, bool jingle)
    {
        _history.Insert(0, new HistoryEntry(DateTime.Now, t, jingle));
        while (_history.Count > 200) _history.RemoveAt(_history.Count - 1);
    }

    private long _streamStartedAt = long.MinValue / 2;    // Environment.TickCount64 of the last "Stream starten"
    private bool _streamWasLive;                          // the stream got on the air since it was started

    private bool _askingStreamReady;                      // the window "nog niet klaar om te streamen" is open

    private async Task ToggleStream()
    {
        if (_encoder.State == EncoderState.Stopped)
        {
            // Nothing filled in for the stream server (USER 27 nov): no server takes that, so do not start an attempt that
            // can only fail. Say what is missing and offer the way to it.
            var missing = StreamReady.Missing(_settings.Stream);
            if (missing != StreamMissing.None)
            {
                if (_askingStreamReady) return;              // the second click of a double click
                _askingStreamReady = true;
                try
                {
                    var stations = _settings.Stations;
                    var name = _settings.Station.Label(Math.Max(0, stations.IndexOf(_settings.Station)));
                    Log.Info($"Stream: not started, the settings of '{name}' are not complete ({missing})");
                    // "Instellingen openen" is the first choice here (the blue button): nothing risky is asked, the DJ is helped on
                    int pick = 1;
                    try
                    {
                        pick = await ConfirmWindow.Choose(this, Loc.T("StreamNotReadyTitle"), Loc.T("StreamNotReady", name, StreamReady.Describe(missing)),
                                                          new[] { Loc.T("StreamNotReadyOpen"), Loc.T("Cancel") }, primary: 0, cancel: 1);
                    }
                    catch (Exception ex) { Log.Error("The window about the stream settings could not be shown", ex); }
                    if (pick == 0 && !_closing) await OpenSettings(startPage: SettingsWindow.StationsPage);
                }
                finally { _askingStreamReady = false; }
                return;
            }
            _streamStartedAt = Environment.TickCount64;
            _streamWasLive = false;
            _settings.Stream.Password = _settings.Stream.Password ?? "";
            RefreshStreamTitle();                    // what plays now, not the last song of an earlier show
            _encoder.Start(_settings.Stream);
            return;
        }
        // the second click of a double click on "Stream starten" is not "stop"
        if (RiskyActions.IsSecondClickOfStart(TimeSpan.FromMilliseconds(Environment.TickCount64 - _streamStartedAt))) return;
        if (RiskyActions.StopStreamNeedsConfirm(_encoder.State) &&
            !await Ask("AskStopStreamTitle", Loc.T(_settings.StopMusicWithStream ? "AskStopStreamAndMusic" : "AskStopStream"),
                       "AskStopStreamYes", "KeepBroadcasting")) return;
        if (_encoder.State != EncoderState.Stopped)
        {
            _encoder.Stop();
            // the show is over: silence is intended. Not for a stream that never got on the air: there was no show
            if (RiskyActions.StopStreamAlsoStopsMusic(_settings.StopMusicWithStream, _streamWasLive)) _engine.UserStopAll();
        }
    }

    /// <summary>
    /// From opening Settings until everything after it is done: the dialog, a scan of the dialog that still has to stop,
    /// and tidying up the library (review 25 nov, 2.7). <see cref="_settingsOpen"/> ends when the dialog closes, and in
    /// the moment after that a second click opened Settings again, or a scan started next to the one that was stopping.
    /// </summary>
    private bool _inSettings;

    private async Task OpenSettings(int startPage = 0)
    {
        if (_inSettings) return;
        _inSettings = true;
        List<string> resume;
        try { resume = await ShowSettings(startPage); }
        finally { _inSettings = false; }
        // a scan cut short by closing the dialog carries on here, in the background, for the folders that were kept
        if (resume.Count > 0 && !_closing) await ScanFolders(resume);
    }

    /// <summary>The Settings dialog and what follows from it; returns the folders whose scan was cut short and must go on.</summary>
    private async Task<List<string>> ShowSettings(int startPage)
    {
        var none = new List<string>();
        var before = _settings.Clone();      // the dialog edits _settings in place, so compare against this copy afterwards
        var openedUtc = DateTime.UtcNow;     // tracks added after this moment are the dialog's own scan
        var w = new SettingsWindow(_settings, _db, startPage, _loudnessBatch, _engine.Mic, _engine, _website,
                                   onAir: () => _encoder.State != EncoderState.Stopped, scanRunning: () => _scanning);
        _settingsOpen = true;
        try { await w.ShowDialog(this); }
        finally { _settingsOpen = false; }
        var interrupted = await w.StopScanAsync();   // a scan still running must stop before the library is tidied up
        if (_closing) return none;
        if (w.Accepted)
        {
            // the website link is not part of the stream connection: switching it on or off never reconnects
            _website.Configure(WebsiteConfig.From(_settings));
            UpdateWebsiteVisibility();
            RefreshStationPicker();                  // stations added, removed, renamed, or another one chosen
        }
        OnWebsiteChanged();                          // what the website said while the dialog was open
        bool libraryChanged = await ReconcileLibrary(before.LibraryFolders, w.ScannedFolders, openedUtc) || w.LibraryChanged;
        if (_closing) return none;
        if (!w.Accepted && !libraryChanged) return none;

        if (w.Accepted) Loc.I.SetLanguage(_settings.Language);
        if (w.Accepted) UiPrefs.I.HoverMode = _settings.HoverInfo;
        if (w.Accepted)
        {
            _engine.Leveling = _settings.Leveling; _engine.RadioStrength = _settings.RadioStrength;
            _engine.RadioTuning = _settings.RadioCustom; _engine.SetEq(_settings.Eq);
            _engine.Mic.Settings = _settings.Mic; SyncMicPanel();
        }
        if (w.Accepted) _db.KeepMissingDays = _settings.KeepMissingDays;
        if (w.Accepted)
        {
            // OK hands over new station objects: the encoder reads the title's characters from the ones it is given here
            // (review 25 nov, 1.1). Then the title of the song that plays, for the stream and for the website alike,
            // in case the template or the characters changed. Nothing plays: the title stays as it is.
            _encoder.UseSettings(_settings.Stream);
            if (_encoder.State == EncoderState.Stopped) RefreshStreamTitle();
            else if (TrackOnAir() is { } playing)
            {
                var caption = CaptionTemplate.Render(_settings.Stream.CaptionTemplate, playing);
                bool changed = caption != _encoder.NowPlaying || before.Stream.TitleCharacters != _settings.Stream.TitleCharacters;
                _encoder.UpdateNowPlaying(caption);
                if (changed) _website.OnNowPlaying(SourceConnection.TitleText(_settings.Stream, caption));
            }
        }
        RefreshCategories(); RefreshTracks();
        if (w.Accepted)
        {
            // Only what really changed is reopened: pressing OK during a show must not drop the listeners, cut the sound,
            // or put Auto DJ on hold (which used to silence the station after the current song).
            if (SettingsChanges.StreamConnectionChanged(before, _settings) && _encoder.State != EncoderState.Stopped)
            {
                _encoder.Stop(); _encoder.Start(_settings.Stream);
            }
            _listenerStats.Configure(ListenerSource.From(_settings));   // a new address shows nothing until it answered
            ReopenDevicesIfNeeded();
        }
        // saved last, so a failure is not hidden behind the status messages of the restarts above
        if (!SaveSettings())
        {
            try { await ConfirmWindow.Inform(this, Loc.T("SettingsTitle"), StatusText.Text ?? ""); } catch (Exception) { }
        }
        return interrupted.Where(f => _settings.LibraryFolders.Any(k => LibraryDb.SameRoot(k, f))).ToList();
    }

    // ---------------------------------------------------------------- editing tags

    private Task EditSelectedTags() => EditTags(TrackGrid.SelectedItems.Cast<Track>().ToList());

    private ContextMenu NewQueueMenu()
    {
        var menu = new ContextMenu();
        menu.Opening += (_, _) =>
        {
            var edit = new MenuItem { Header = Loc.T("EditTags"), InputGesture = new KeyGesture(Key.F2), IsEnabled = QueueList.SelectedItem is Track };
            edit.Click += async (_, _) => { if (QueueList.SelectedItem is Track t) await EditTags(new[] { t }); };
            menu.ItemsSource = new[] { edit };
        };
        return menu;
    }

    private async Task EditTags(IReadOnlyList<Track> tracks)
    {
        if (tracks.Count == 0) return;
        var asked = await TagEditorWindow.Ask(this, tracks);
        if (asked is not { } a) return;                       // cancelled or nothing changed

        // a song in a deck: its file is held open, so the tags go into the library only (the DJ is told below)
        var inDeck = new[] { _engine.DeckA, _engine.DeckB }.Where(d => d.Track != null).Select(d => d.Track!.Path).ToList();
        TagEditResult result;
        try { result = await Task.Run(() => TagEditor.Apply(_db, tracks, a.Edit, a.WriteFiles, inDeck)); }   // file writing can be slow
        catch (Exception ex) { StatusText.Text = ex.Message; return; }

        // the same song may also sit in the queue, the history, on a deck or on the jingle board as a separate object:
        // bring those up to date. A song that is not in the library (id 0) is told apart by its file, not by its number.
        var same = TagEdits.SameSong(tracks);
        foreach (var t in tracks) a.Edit.ApplyTo(t);
        for (int i = 0; i < _queue.Count; i++)
            if (same(_queue[i])) { a.Edit.ApplyTo(_queue[i]); _queue[i] = _queue[i]; }       // re-assign: redraws the row
        for (int i = 0; i < _history.Count; i++)
            if (same(_history[i].Track)) { a.Edit.ApplyTo(_history[i].Track); _history[i] = _history[i] with { }; }
        foreach (var d in new[] { _engine.DeckA, _engine.DeckB })
            if (d.Track != null && same(d.Track)) a.Edit.ApplyTo(d.Track);
        DeckAView.Invalidate(); DeckBView.Invalidate();
        _jinglesBoard?.TagsEdited(same, a.Edit);
        RefreshTracks();

        var problems = new List<string>();
        if (result.InDeck.Count > 0) problems.Add(Loc.T("EditInDeck", result.InDeck.Count));
        if (result.Failures.Count > 0) problems.Add(Loc.T("EditFailed", result.Failures.Count, result.Failures[0].Error));
        StatusText.Text = problems.Count > 0 ? problems[0]
                        : a.WriteFiles ? Loc.T("EditDoneFiles", result.Updated, result.FilesWritten)
                        : Loc.T("EditDone", result.Updated);
        // the status line alone is easily missed, and the DJ asked for "also in the file": say it in a window
        if (problems.Count > 0 && !_closing)
        {
            try { await ConfirmWindow.Inform(this, Loc.T("EditTagsTitle"), string.Join("\n\n", problems)); }
            catch (Exception) { }
        }
    }

    // ---------------------------------------------------------------- music folders (right-click menu in the library)

    private bool _scanning;

    private ContextMenu NewLibraryMenu()
    {
        var menu = new ContextMenu();
        menu.Opening += (_, _) => FillLibraryMenu(menu);   // rebuilt on every open: folder list and language may have changed
        return menu;
    }

    private void FillLibraryMenu(ContextMenu menu)
    {
        var folders = _settings.LibraryFolders.ToList();
        var items = new List<Control>();

        var edit = new MenuItem { Header = Loc.T("EditTags"), InputGesture = new KeyGesture(Key.F2), IsEnabled = TrackGrid.SelectedItems.Count > 0 };
        edit.Click += async (_, _) => await EditSelectedTags();
        items.Add(edit); items.Add(new Separator());

        var add = new MenuItem { Header = Loc.T("LibAdd"), IsEnabled = !_scanning };
        add.Click += async (_, _) => await AddLibraryFolder();
        var rescan = new MenuItem { Header = Loc.T("LibRescan"), IsEnabled = folders.Count > 0 && !_scanning };
        rescan.Click += async (_, _) => await ScanFolders(_settings.LibraryFolders.ToList());
        items.Add(add); items.Add(rescan);

        if (folders.Count > 0)
        {
            items.Add(new Separator());
            var remove = new MenuItem { Header = Loc.T("LibRemove"), IsEnabled = !_scanning };   // not while a scan is still adding tracks
            // TextBlock headers: folder names may contain '_' which a plain string header would treat as an access key
            remove.ItemsSource = folders.Select(f =>
            {
                var mi = new MenuItem { Header = new TextBlock { Text = f } };
                mi.Click += async (_, _) => await RemoveLibraryFolder(f);
                return mi;
            }).ToList();
            items.Add(remove);
        }

        items.Add(new Separator());
        var manage = new MenuItem { Header = Loc.T("LibManage") };
        manage.Click += async (_, _) => await OpenSettings(startPage: 1);
        items.Add(manage);
        menu.ItemsSource = items;
    }

    private async Task AddLibraryFolder()
    {
        var path = await LibraryActions.PickFolderAsync(this);
        if (path == null) return;
        if (!_settings.LibraryFolders.Any(f => LibraryActions.Same(f, path))) _settings.LibraryFolders.Add(path);
        SaveSettings();
        await ScanFolders(new List<string> { path });
    }

    private async Task ScanFolders(List<string> folders)
    {
        if (_scanning || _inSettings) return;      // one scan at a time, also while Settings finishes its own
        _scanning = true;
        try { StatusText.Text = await LibraryActions.ScanAsync(_db, folders, m => StatusText.Text = m); }
        finally { _scanning = false; }
        
        RefreshCategories(); RefreshTracks();
    }

    private async Task RemoveLibraryFolder(string folder)
    {
        var source = _db.Sources().FirstOrDefault(s => LibraryDb.SameRoot(s.Path, folder));   // the folder as the library spells it
        if (source.Count > 0 && !await ConfirmRemoveFolder(folder, source.Count)) return;
        if (_closing) return;
        _settings.LibraryFolders.RemoveAll(f => LibraryActions.Same(f, folder));
        int n = source.Path != null ? _db.RemoveSource(source.Path) : 0;
        SaveSettings();

        RefreshCategories(); RefreshTracks();
        StatusText.Text = Loc.T("LibRemoved", folder, n);
    }

    /// <summary>Asks before a music folder leaves the library: its edited tags, categories and measurements go with it.</summary>
    private Task<bool> ConfirmRemoveFolder(string folder, int tracks) =>
        ConfirmWindow.Ask(this, Loc.T("LibRemoveConfirmTitle"), Loc.T("LibRemoveConfirm", folder, tracks),
            Loc.T("LibRemoveYes"), Loc.T("LibRemoveNo"));

    /// <summary>
    /// After the settings dialog: takes folders out of the library that the DJ removed there (after asking), and folders
    /// that were scanned there but not kept. Folders the dialog did not deal with are never touched, so a lost or reset
    /// settings file can no longer empty the library. Returns true when tracks were removed.
    /// </summary>
    private async Task<bool> ReconcileLibrary(IReadOnlyCollection<string> foldersBefore, IReadOnlyCollection<string> scannedInDialog, DateTime openedUtc)
    {
        var sources = _db.Sources();
        var plan = LibraryReconcile.Plan(sources.Select(s => s.Path), foldersBefore, _settings.LibraryFolders, scannedInDialog);
        if (plan.IsEmpty) return false;
        int removed = 0;
        // scanned here but not kept: only the tracks this dialog added go; older tracks the scan took over are released
        foreach (var path in plan.ScannedNotKept) removed += _db.UndoScan(path, openedUtc);
        foreach (var path in plan.RemovedByUser)
        {
            int count = sources.FirstOrDefault(s => LibraryDb.SameRoot(s.Path, path)).Count;
            bool confirmed = await ConfirmRemoveFolder(path, count);
            if (_closing) return removed > 0;
            if (confirmed) removed += _db.RemoveSource(path);
            else if (!_settings.LibraryFolders.Any(f => LibraryDb.SameRoot(f, path))) _settings.LibraryFolders.Add(path);   // the DJ keeps it
        }
        // released tracks go back to the kept folder that holds them
        foreach (var f in _settings.LibraryFolders) { try { _db.AdoptUnassigned(f); } catch (ArgumentException) { } }
        return true;
    }

    private volatile int _libraryCount;

    private void RefreshCategories()
    {
        try { _libraryCount = _db.Count(); } catch (Exception) { }
        _categories = _db.Categories();
        var items = new List<string> { Loc.T("AllTracks"), Loc.T("IncompleteList") };
        items.AddRange(_categories.Select(c => c.Name));
        CategoryList.ItemsSource = items;
        CategoryList.SelectedIndex = 0;
    }

    // A huge library (hundreds of thousands of tracks) must not freeze the window: the query runs in the background,
    // typing waits for a short pause, and only the newest search is shown. The list is capped; the total is shown.
    private const int TrackLimit = 10_000;
    private int _searchVersion, _shownTotal;
    private readonly DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(200) };

    private async void RefreshTracks()
    {
        int version = ++_searchVersion;
        var query = SearchBox.Text;
        int sel = CategoryList.SelectedIndex;
        bool incomplete = sel == 1;
        long? cat = sel >= 2 && sel - 2 < _categories.Count
            ? _categories[sel - 2].Id : null;
        try
        {
            var (list, total) = await Task.Run(() => (_db.Search(query, cat, TrackLimit, incomplete), _db.CountMatches(query, cat, incomplete)));
            if (version != _searchVersion) return;           // a newer search has started meanwhile
            _shown = list; _shownTotal = total;
            TrackGrid.ItemsSource = _shown;
            UpdateCountText();
        }
        catch (Exception ex) { if (version == _searchVersion) StatusText.Text = ex.Message; }
    }

    private void UpdateCountText()
        => CountText.Text = _shownTotal > _shown.Count
            ? Loc.T("TrackCountPartial", _shown.Count, _shownTotal)
            : Loc.T("TrackCount", _shown.Count);

    /// <summary>True when this song is playing on the cue output (compared by file, the list may hold a fresh copy).</summary>
    private bool IsPreviewing(Track t) =>
        _engine.Cue.State == DeckState.Playing && _engine.Cue.Track is { } c && string.Equals(c.Path, t.Path, StringComparison.OrdinalIgnoreCase);

    private bool _previewShowsStop;

    /// <summary>"Stop voorluisteren" while the selected song is being previewed, otherwise "Voorluisteren (cue)".</summary>
    /// <summary>
    /// "No headphones" chosen (the default: most of our DJs never pre-listen): the preview button and "microphone in
    /// the headphones" show as off. Runs on the UI timer, so it also follows a settings change without extra wiring.
    /// </summary>
    private bool _cueSynced;
    private void SyncCueAvailability()
    {
        bool off = _engine.CueOff;
        if (_cueSynced && PreviewBtn.IsEnabled == !off) return;
        _cueSynced = true;
        PreviewBtn.IsEnabled = !off;
        MicCueBtn.IsEnabled = !off;
        ToolTip.SetTip(PreviewBtn, off ? Loc.T("CueOffHint") : null);
        ToolTip.SetTip(MicCueBtn, off ? Loc.T("CueOffHint") : Loc.T("MicRouteCueTip"));
    }

    private void UpdatePreviewButton(bool force = false)
    {
        bool stop = Selected().FirstOrDefault() is { } t && IsPreviewing(t);
        if (stop == _previewShowsStop && !force) return;
        _previewShowsStop = stop;
        PreviewBtn.Content = Loc.T(stop ? "PreviewStop" : "Preview");
        PreviewBtn.Classes.Set("on", stop);
    }

    private readonly VuMeter _masterVuL = new(), _masterVuR = new();
    private readonly System.Diagnostics.Stopwatch _sinceRefresh = System.Diagnostics.Stopwatch.StartNew();

    private void RefreshUi()
    {
        DeckAView.Refresh(); DeckBView.Refresh();
        UpdatePreviewButton();
        var (l, r) = _engine.MasterPeak;
        double dt = _sinceRefresh.Elapsed.TotalSeconds; _sinceRefresh.Restart();
        DeckControl.Show(MasterL, _masterVuL, l, dt); DeckControl.Show(MasterR, _masterVuR, r, dt);
        RefreshMic();
        RefreshOnAirBar();
    }

    // ---------------------------------------------------------------- microphone panel

    private bool _syncingMic;

    /// <summary>Hooks the panel's controls to the microphone channel. The settings object is shared, so changes are saved at exit.</summary>
    private void InitMic()
    {
        _engine.Mic.Settings = _settings.Mic;
        SyncMicPanel();
        MicOnBtn.Click += (_, _) => _engine.Mic.Toggle = !_engine.Mic.Toggle;
        MicDuckSlider.ValueChanged += (_, _) => MicSettingChanged(m => m.DuckDb = (float)-MicDuckSlider.Value);
        MicGainSlider.ValueChanged += (_, _) => MicSettingChanged(m => m.InputGainDb = (float)MicGainSlider.Value);
        MicAutoBtn.IsCheckedChanged += (_, _) => MicSettingChanged(m => m.AutoDuck = MicAutoBtn.IsChecked == true);
        MicStreamBtn.IsCheckedChanged += (_, _) => MicSettingChanged(m => m.ToStream = MicStreamBtn.IsChecked == true);
        MicSpeakersBtn.IsCheckedChanged += (_, _) => MicSettingChanged(m => m.ToSpeakers = MicSpeakersBtn.IsChecked == true);
        MicCueBtn.IsCheckedChanged += (_, _) => MicSettingChanged(m => m.ToCue = MicCueBtn.IsChecked == true);
        MicSettingsBtn.Click += async (_, _) => await OpenSettings(startPage: 3);

        HookMicKeys(this);
    }

    /// <summary>
    /// F8 switches the microphone on and off, F9 held down is push-to-talk, wherever the focus is in <paramref name="w"/>:
    /// the main window, and the window "Verzoekjes", which has the focus while the DJ handles requests during a show.
    /// </summary>
    private void HookMicKeys(Window w)
    {
        // A key that is held repeats about 30 times a second. For F8 that is still ONE press: without this the microphone
        // flipped on and off and ended in a random state when the DJ held the key a little too long (review 25 nov, 2.7d).
        bool f8Held = false;
        w.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.F8 && !e.Handled && e.KeyModifiers == KeyModifiers.None)
            {
                if (!f8Held) _engine.Mic.Toggle = !_engine.Mic.Toggle;
                f8Held = true;
                e.Handled = true;
            }
            else if (e.Key == Key.F9) { _engine.Mic.SetPushToTalk(true); e.Handled = true; }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        w.AddHandler(KeyUpEvent, (_, e) =>
        {
            if (e.Key == Key.F9) _engine.Mic.SetPushToTalk(false);
            if (e.Key == Key.F8) f8Held = false;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        w.Deactivated += (_, _) =>
        {
            _engine.Mic.SetPushToTalk(false);                             // never stay on air because a key-up was missed
            f8Held = false;                                               // the key-up may go to another window
        };
    }

    private void MicSettingChanged(Action<MicSettings> change)
    {
        if (_syncingMic) return;
        change(_settings.Mic);
        _engine.Mic.ApplySettings();
    }

    /// <summary>Shows the saved microphone settings in the panel.</summary>
    private void SyncMicPanel()
    {
        _syncingMic = true;
        try
        {
            var m = _settings.Mic;
            MicDuckSlider.Value = -m.DuckDb; MicGainSlider.Value = m.InputGainDb;
            MicAutoBtn.IsChecked = m.AutoDuck; MicStreamBtn.IsChecked = m.ToStream;
            MicSpeakersBtn.IsChecked = m.ToSpeakers; MicCueBtn.IsChecked = m.ToCue;
        }
        finally { _syncingMic = false; }
    }

    /// <summary>Button state (also follows the F9 key) and level meter, 12 times a second.</summary>
    private void RefreshMic()
    {
        var mic = _engine.Mic;
        bool on = mic.OnAir;
        MicOnBtn.Content = Loc.T(on ? "MicOnLabel" : "MicOffLabel");
        var back = SkinManager.Brush(on ? "DangerBrush" : "ButtonBrush");
        MicOnBtn.Background = back;
        MicOnBtn.Foreground = on ? SkinManager.TextOn(back) : SkinManager.Brush("ButtonTextBrush");
        double db = 20 * Math.Log10(Math.Max(mic.Level, 1e-6));
        MicMeter.Value = _engine.MicRunning ? Math.Clamp((db + 60) / 60, 0, 1) : 0;      // 0 .. -60 dB over the bar
    }

    // ---------------------------------------------------------------- the jingle board (SAM: "Sound FX")

    private JinglesBoard _jinglesBoard = null!;
    private JinglesWindow? _jinglesWindow;
    private readonly TextBlock _jinglesNoteText = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, TextAlignment = Avalonia.Media.TextAlignment.Center, Classes = { "muted" } };
    private readonly Button _jinglesShowBtn = new() { Name = "JinglesShowWindowBtn", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center };
    private readonly Button _jinglesBackBtn = new() { Name = "JinglesBringBackBtn", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center };
    private Control _jinglesNote = null!;

    /// <summary>
    /// The board lives in the panel "Jingles" or in its own window, never in both: while it is in the window, the panel
    /// shows a short grey note with a button to bring it back. Ctrl+1 .. Ctrl+9 play the first nine buttons wherever
    /// the focus is in the main window or the jingle window - but only while the board is on the screen.
    /// </summary>
    private void InitJingles()
    {
        _jinglesBoard = new JinglesBoard(_engine, _settings.Jingles, _db, () => SaveSettings(),
            canPreview: () => !_engine.CueOff && _settings.CueDevice != AudioEngine.NoDevice);   // headphones "Geen" (the default): no previewing
        _jinglesBoard.PopOutRequested += () => PopOutJingles();
        _jinglesBoard.PopInRequested += PopInJingles;
        _jinglesShowBtn.Click += (_, _) => PopOutJingles();
        _jinglesBackBtn.Click += (_, _) => PopInJingles();
        _jinglesNote = new StackPanel
        {
            Spacing = 10, Margin = new Thickness(16), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Children = { _jinglesNoteText, new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, Children = { _jinglesShowBtn, _jinglesBackBtn } } },
        };
        UpdateJinglesNote();
        PanelJingles.Content = _jinglesBoard;
        HookJingleKeys(this);
        TrackDrag.Started += OnTrackDragStarted;
        PanelLibrary.SizeChanged += (_, e) => FitLibraryToWidth(e.NewSize.Width);
    }

    /// <summary>
    /// A song is being dragged: the jingle board comes to the front, so it can be dropped on. Clicking the song brought
    /// the library forward a moment ago, and in the standard layout the board lies over the library.
    /// </summary>
    private void OnTrackDragStarted()
    {
        if (!_closing && PanelJingles.IsVisible && ReferenceEquals(PanelJingles.Content, _jinglesBoard)) PanelJingles.ZIndex = ++_z;
    }

    private void UpdateJinglesNote()
    {
        _jinglesNoteText.Text = Loc.T("JinglePoppedOut");
        _jinglesShowBtn.Content = Loc.T("JingleShowWindow");
        _jinglesBackBtn.Content = Loc.T("JingleBringBack");
    }

    /// <summary>
    /// The board can be seen: in its window (not minimised), or in the panel of the workspace tab that is shown, with
    /// at least half of it not covered by other panels in front of it.
    /// </summary>
    private bool JinglesShown =>
        _jinglesWindow is { } w ? w.IsVisible && w.WindowState != WindowState.Minimized
        : PanelJingles.IsVisible && ReferenceEquals(PanelJingles.Content, _jinglesBoard) && MostlyInSight(PanelJingles);

    /// <summary>At least half of the panel is not covered by panels in front of it (looked at on a grid of points).</summary>
    private bool MostlyInSight(FloatingPanel panel)
    {
        var b = panel.Bounds;
        var front = _panels.Values.Where(p => !ReferenceEquals(p, panel) && p.IsVisible && p.ZIndex > panel.ZIndex).Select(p => p.Bounds).ToList();
        if (front.Count == 0 || b.Width <= 0 || b.Height <= 0) return true;
        const int n = 8;
        int seen = 0;
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                var pt = new Point(b.X + (i + 0.5) * b.Width / n, b.Y + (j + 0.5) * b.Height / n);
                if (!front.Any(r => r.Contains(pt))) seen++;
            }
        return seen * 2 >= n * n;
    }

    /// <summary>The digit keys held down right now (a held key repeats its key-down; only the first press counts).</summary>
    private readonly HashSet<Key> _jingleKeysDown = new();

    /// <summary>
    /// Ctrl+1 .. Ctrl+9 (also on the number pad): the first nine buttons of the set that is shown. One press is one
    /// click: a key held down a little longer (Windows repeats it about 30 times a second) does not switch the jingle
    /// on and off again; the key counts again once it is let go, or when the window loses the focus.
    /// </summary>
    private void HookJingleKeys(Window w)
    {
        w.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.Control) return;
            int n = e.Key is >= Key.D1 and <= Key.D9 ? e.Key - Key.D1 : e.Key is >= Key.NumPad1 and <= Key.NumPad9 ? e.Key - Key.NumPad1 : -1;
            if (n < 0) return;
            if (!_jingleKeysDown.Add(e.Key)) { if (JinglesShown) e.Handled = true; return; }   // the key repeats: still the same press
            if (!JinglesShown) return;
            _jinglesBoard.PlayShortcut(n);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        w.AddHandler(KeyUpEvent, (_, e) => _jingleKeysDown.Remove(e.Key), Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        w.Deactivated += (_, _) => _jingleKeysDown.Clear();              // a key-up that went to another window is never missed
    }

    /// <summary>
    /// Puts the board in its own window (where it was last time, also on a second screen), or brings that window to the
    /// front. At the start of the app (<paramref name="activate"/> false) it comes back without taking the focus.
    /// </summary>
    private void PopOutJingles(bool activate = true)
    {
        if (_closing) return;
        if (_jinglesWindow is { } open)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            if (activate) open.Activate();
            return;
        }
        PanelJingles.Content = _jinglesNote;                     // out of the panel first: a control has one parent
        var w = new JinglesWindow { ShowActivated = activate };
        w.Place(_settings.Jingles.Window, this);
        w.Board = _jinglesBoard;
        _jinglesBoard.InWindow = true;
        HookMicKeys(w);                                          // F8/F9 work here too
        HookJingleKeys(w);
        w.Closing += (_, _) => { if (!_closing) RememberJinglesWindow(w); };
        w.Closed += (_, _) =>
        {
            if (ReferenceEquals(_jinglesWindow, w)) _jinglesWindow = null;
            _engine.Mic.SetPushToTalk(false);                    // closed while F9 was held: never stay on air
            if (!_closing) BringJinglesHome();                   // closing the window = the board goes back to the main window
        };
        _jinglesWindow = w;
        _settings.Jingles.PoppedOut = true;
        w.Show(this);
        SaveSettings();
    }

    /// <summary>"Terugzetten": closes the jingle window; the board goes back into the panel.</summary>
    private void PopInJingles()
    {
        if (_jinglesWindow is { } w) w.Close();                  // Closed brings the board home
        else BringJinglesHome();
    }

    private void BringJinglesHome()
    {
        if (_jinglesBoard.Parent is JinglesWindow jw) jw.Board = null;
        PanelJingles.Content = _jinglesBoard;
        _jinglesBoard.InWindow = false;
        _settings.Jingles.PoppedOut = false;
        if (!PanelJingles.IsVisible)                             // back on the screen, never "gone" because its panel was closed
        {
            PanelJingles.IsVisible = true;
            PanelJingles.ZIndex = ++_z;
            if (_layoutReady) ApplyLayout(CaptureLayout().WithJinglesShown().Normalized(Workspace.Bounds.Width, Workspace.Bounds.Height));
            UpdateViewMenu();
        }
        SaveSettings();
    }

    /// <summary>Notes where the jingle window is (while it still exists); a failure only costs the remembered place.</summary>
    private void RememberJinglesWindow(JinglesWindow w)
    {
        try { _settings.Jingles.Window = w.Spot(open: true); }
        catch (Exception ex) { Log.Warn("Jingles: the place of the jingle window could not be read: " + ex.Message); }
    }

    /// <summary>The panel Jingles is switched off (Beeld or its ✕): where it took room from the library, the library gets it back.</summary>
    private void HideJinglesPanel()
    {
        if (!_layoutReady) { PanelJingles.IsVisible = false; UpdateViewMenu(); return; }
        ApplyLayout(CaptureLayout().WithJinglesHidden().Normalized(Workspace.Bounds.Width, Workspace.Bounds.Height));
    }

    /// <summary>
    /// A narrow library (the jingle board beside it, a small window) keeps its songs readable: the category list gets
    /// narrower, and the album column makes way for artist and title.
    /// </summary>
    private void FitLibraryToWidth(double width)
    {
        CategoryList.Width = width < 700 ? 120 : 170;
        if (TrackGrid.Columns.FirstOrDefault(c => c.SortMemberPath == "Album") is { } album) album.IsVisible = width - CategoryList.Width >= 560;
    }

    // demo hooks for tools/SkinShots and the scenario tests' screenshots
    internal JinglesBoard DemoJinglesBoard => _jinglesBoard;
    /// <summary>The title the stream carries now (scenario tests: a jingle never changes it).</summary>
    internal string StreamTitle => _encoder.NowPlaying;
    internal JinglesWindow? DemoJinglesWindow => _jinglesWindow;
    /// <summary>As Beeld > Jingles does it.</summary>
    internal void DemoShowJingles()
    {
        PanelJingles.IsVisible = true;
        ApplyLayout(CaptureLayout().WithJinglesShown().Normalized(Workspace.Bounds.Width, Workspace.Bounds.Height));
    }
    internal void DemoPopOutJingles() => PopOutJingles(activate: false);

    // ---------------------------------------------------------------- workspace: floating panels + tabs

    private Dictionary<string, FloatingPanel> _panels = new();
    private Dictionary<string, MenuItem> _viewItems = new();
    private WorkspaceSet _set = WorkspaceSet.Default();
    private int _z;
    private bool _layoutReady, _rebuildingTabs;

    private void InitWorkspaceUi()
    {
        _panels = new()
        {
            [WorkspaceLayout.DeckA] = PanelDeckA, [WorkspaceLayout.DeckB] = PanelDeckB, [WorkspaceLayout.Master] = PanelMaster,
            [WorkspaceLayout.Library] = PanelLibrary, [WorkspaceLayout.Queue] = PanelQueue, [WorkspaceLayout.History] = PanelHistory,
            [WorkspaceLayout.Mic] = PanelMic, [WorkspaceLayout.Jingles] = PanelJingles,
        };
        _viewItems = new()
        {
            [WorkspaceLayout.DeckA] = ViewDeckA, [WorkspaceLayout.DeckB] = ViewDeckB, [WorkspaceLayout.Master] = ViewMaster,
            [WorkspaceLayout.Library] = ViewLibrary, [WorkspaceLayout.Queue] = ViewQueue, [WorkspaceLayout.History] = ViewHistory,
            [WorkspaceLayout.Mic] = ViewMic, [WorkspaceLayout.Jingles] = ViewJingles,
        };
        foreach (var panel in _panels.Values)
        {
            panel.Activated += p => p.ZIndex = ++_z;
            panel.CloseRequested += p =>
            {
                if (ReferenceEquals(p, PanelJingles)) { HideJinglesPanel(); return; }
                p.IsVisible = false; UpdateViewMenu();
            };
        }
        foreach (var (id, item) in _viewItems)
        {
            var panelId = id;
            item.Click += (_, _) =>
            {
                if (panelId == WorkspaceLayout.Jingles && !item.IsChecked) { HideJinglesPanel(); return; }
                _panels[panelId].IsVisible = item.IsChecked;
                if (!item.IsChecked) return;
                _panels[panelId].ZIndex = ++_z;
                var layout = CaptureLayout();
                if (panelId == WorkspaceLayout.Jingles) layout = layout.WithJinglesShown();   // next to the library, not inside it
                ApplyLayout(layout.Normalized(Workspace.Bounds.Width, Workspace.Bounds.Height));
            };
        }
        LayoutExportItem.Click += async (_, _) => await ExportLayout();
        LayoutImportItem.Click += async (_, _) => await ImportLayout();
        LayoutResetItem.Click += (_, _) => ApplyLayout(WorkspaceLayout.Default(Workspace.Bounds.Width, Workspace.Bounds.Height).Normalized(Workspace.Bounds.Width, Workspace.Bounds.Height));
        TabAddBtn.Click += (_, _) => AddTab();
        Tabs.SelectionChanged += (_, _) => OnTabSelected();
        Loc.I.LanguageChanged += OnLanguageChangedTabs;
    }

    /// <summary>The tab names follow the language (a named method, so <see cref="Shutdown"/> can leave the event again).</summary>
    private void OnLanguageChangedTabs() => Dispatcher.UIThread.Post(() => { if (_layoutReady && !_closing) RebuildTabs(); });

    private void LoadWorkspace()
    {
        double w = Workspace.Bounds.Width, h = Workspace.Bounds.Height;
        var saved = _settings.Workspaces;
        if (saved == null)                                     // first start: the standard layout, filling this window
        {
            saved = WorkspaceSet.Default();
            saved.Tabs[0].Layout = WorkspaceLayout.Default(w, h);
        }
        _set = saved.Normalized(w, h);
        // a layout saved before the decks grew (PR #9) cuts off their buttons: say how to get the new standard layout
        if (_settings.Workspaces != null && _set.Tabs.Any(t => t.Layout.Panels.Any(pl =>
                pl.Visible && pl.Id is WorkspaceLayout.DeckA or WorkspaceLayout.DeckB && pl.Height < 195)))
            StatusText.Text = Loc.T("LayoutTooSmall");
        RebuildTabs();
        ApplyLayout(_set.Tabs[_set.Active].Layout);
        _layoutReady = true;
    }

    private void ApplyLayout(WorkspaceLayout layout)
    {
        foreach (var pl in layout.Panels)
        {
            if (!_panels.TryGetValue(pl.Id, out var p)) continue;
            Canvas.SetLeft(p, pl.X); Canvas.SetTop(p, pl.Y);
            p.Width = pl.Width; p.Height = pl.Height;
            p.IsVisible = pl.Visible; p.ZIndex = pl.Z;
            _z = Math.Max(_z, pl.Z);
        }
        UpdateViewMenu();
    }

    private WorkspaceLayout CaptureLayout()
    {
        var l = new WorkspaceLayout();
        foreach (var (id, p) in _panels)
        {
            double x = Canvas.GetLeft(p), y = Canvas.GetTop(p);
            l.Panels.Add(new PanelLayout
            {
                Id = id, X = double.IsNaN(x) ? 0 : x, Y = double.IsNaN(y) ? 0 : y,
                Width = p.Bounds.Width > 0 ? p.Bounds.Width : p.Width,
                Height = p.Bounds.Height > 0 ? p.Bounds.Height : p.Height,
                Visible = p.IsVisible, Z = p.ZIndex,
            });
        }
        return l;
    }

    private void UpdateViewMenu()
    {
        foreach (var (id, item) in _viewItems) item.IsChecked = _panels[id].IsVisible;
    }

    private void SaveCurrentTab() => _set.Tabs[_set.Active].Layout = CaptureLayout();

    private void RebuildTabs()
    {
        _rebuildingTabs = true;
        try
        {
            Tabs.Items.Clear();
            for (int i = 0; i < _set.Tabs.Count; i++)
            {
                int index = i;
                var item = new TabStripItem
                {
                    Content = new Border
                    {
                        Padding = new Avalonia.Thickness(10, 2), MinWidth = 56, CornerRadius = new Avalonia.CornerRadius(4, 4, 0, 0),
                        Child = new TextBlock { Text = TabDisplayName(_set.Tabs[i].Name), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center },
                    },
                    Margin = new Avalonia.Thickness(0, 0, 2, 0), MinHeight = 0,
                    Padding = new Avalonia.Thickness(0),
                };
                ToolTip.SetTip(item, Loc.T("TabHint"));
                item.DoubleTapped += async (_, _) => await RenameTab(index);
                item.ContextMenu = BuildTabMenu(index);
                Tabs.Items.Add(item);
            }
            Tabs.SelectedIndex = _set.Active;
        }
        finally { _rebuildingTabs = false; }
        UpdateTabVisuals();
    }

    /// <summary>Purely numeric names are automatic ("1" -> "Tab 1"); custom names are shown as typed.</summary>
    private static string TabDisplayName(string name)
        => name.Length > 0 && name.All(char.IsDigit) ? Loc.T("TabDefault", name) : name;

    /// <summary>Active tab: blue with white bold text; others: light with dark text.</summary>
    private void UpdateTabVisuals()
    {
        for (int i = 0; i < Tabs.ItemCount; i++)
        {
            if (Tabs.Items[i] is not TabStripItem { Content: Border b }) continue;
            bool active = i == Tabs.SelectedIndex;
            b.Background = SkinManager.Brush(active ? "AccentBrush" : "BarBrush");
            if (b.Child is TextBlock t)
            {
                t.Foreground = SkinManager.Brush(active ? "OnAccentBrush" : "TextBrush");
                t.FontWeight = active ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.Normal;
            }
        }
    }

    private ContextMenu BuildTabMenu(int index)
    {
        var rename = new MenuItem { Header = Loc.T("TabRename") };
        rename.Click += async (_, _) => await RenameTab(index);
        var dup = new MenuItem { Header = Loc.T("TabDuplicate") };
        dup.Click += (_, _) => DuplicateTab(index);
        var del = new MenuItem { Header = Loc.T("TabDelete"), IsEnabled = _set.Tabs.Count > 1 };
        del.Click += (_, _) => DeleteTab(index);
        return new ContextMenu { ItemsSource = new[] { rename, dup, del } };
    }

    private void OnTabSelected()
    {
        if (_rebuildingTabs || !_layoutReady) return;
        UpdateTabVisuals();
        int i = Tabs.SelectedIndex;
        if (i < 0 || i >= _set.Tabs.Count || i == _set.Active) return;
        SaveCurrentTab();
        _set.Active = i;
        ApplyLayout(_set.Tabs[i].Layout);
    }

    private bool CanAddTab()
    {
        if (_set.Tabs.Count < WorkspaceSet.MaxTabs) return true;
        StatusText.Text = Loc.T("TabLimit", WorkspaceSet.MaxTabs);
        return false;
    }

    private void AddTab()
    {
        if (!_layoutReady || !CanAddTab()) return;
        SaveCurrentTab();
        int n = 1; while (_set.Tabs.Any(t => t.Name == n.ToString())) n++;
        _set.Tabs.Add(new TabLayout
        {
            Name = n.ToString(),
            Layout = WorkspaceLayout.Default(Workspace.Bounds.Width, Workspace.Bounds.Height).Normalized(Workspace.Bounds.Width, Workspace.Bounds.Height),
        });
        _set.Active = _set.Tabs.Count - 1;
        RebuildTabs(); ApplyLayout(_set.Tabs[_set.Active].Layout);
    }

    private void DuplicateTab(int index)
    {
        if (!_layoutReady || !CanAddTab()) return;
        SaveCurrentTab();
        var src = _set.Tabs[index];
        var name = TabDisplayName(src.Name) + " (2)";
        _set.Tabs.Insert(index + 1, new TabLayout
        {
            Name = name.Length > WorkspaceSet.MaxNameLength ? name[..WorkspaceSet.MaxNameLength] : name,
            Layout = WorkspaceLayout.FromJson(src.Layout.ToJson()) ?? WorkspaceLayout.Default(),
        });
        _set.Active = index + 1;
        RebuildTabs(); ApplyLayout(_set.Tabs[_set.Active].Layout);
    }

    private void DeleteTab(int index)
    {
        if (!_layoutReady || _set.Tabs.Count <= 1) return;
        SaveCurrentTab();
        _set.Tabs.RemoveAt(index);
        _set.Active = index == _set.Active ? Math.Max(0, index - 1)
                    : index < _set.Active ? _set.Active - 1 : _set.Active;
        _set.Active = Math.Clamp(_set.Active, 0, _set.Tabs.Count - 1);
        RebuildTabs(); ApplyLayout(_set.Tabs[_set.Active].Layout);
    }

    private async Task RenameTab(int index)
    {
        if (index < 0 || index >= _set.Tabs.Count) return;
        var name = (await PromptWindow.Ask(this, Loc.T("TabNameTitle"), TabDisplayName(_set.Tabs[index].Name)))?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        _set.Tabs[index].Name = name.Length > WorkspaceSet.MaxNameLength ? name[..WorkspaceSet.MaxNameLength] : name;
        RebuildTabs();
    }

    private static FilePickerFileType LayoutFileType() => new(Loc.T("LayoutFiles")) { Patterns = new[] { "*.json" } };

    private async Task ExportLayout()
    {
        if (!_layoutReady) return;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Loc.T("LayoutExport"), SuggestedFileName = "tiroliadj-layout.json", DefaultExtension = "json",
                FileTypeChoices = new[] { LayoutFileType() },
            });
            if (file == null) return;
            SaveCurrentTab();
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek) stream.SetLength(0);
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(_set.ToJson());
            StatusText.Text = Loc.T("LayoutExported");
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private async Task ImportLayout()
    {
        if (!_layoutReady) return;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Loc.T("LayoutImport"), AllowMultiple = false, FileTypeFilter = new[] { LayoutFileType() },
            });
            if (files.Count == 0) return;
            await using var stream = await files[0].OpenReadAsync();
            using var reader = new StreamReader(stream);
            var buf = new char[2_000_001];                       // larger than the limit => rejected by FromJson
            int n = await reader.ReadBlockAsync(buf, 0, buf.Length);
            var imported = WorkspaceSet.FromJson(new string(buf, 0, n));
            if (imported == null) { StatusText.Text = Loc.T("LayoutImportFailed"); return; }
            _set = imported.Normalized(Workspace.Bounds.Width, Workspace.Bounds.Height);
            RebuildTabs(); ApplyLayout(_set.Tabs[_set.Active].Layout);
            StatusText.Text = Loc.T("LayoutImported");
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void SaveQueue()
    {
        // requests already loaded into a deck come first, so a restart (or a crash) does not lose them
        var prepared = new[] { _engine.DeckA, _engine.DeckB }
            .Where(d => d.State == DeckState.Ready && !d.HasPlayed && d.Track != null && IndexOfSame(_preparedRequests, d.Track) >= 0)
            .OrderBy(d => d.LoadSequence)
            .Select(d => d.Track!.Path);
        try { QueueStore.Save(QueueStore.DefaultPath, prepared.Concat(_queue.Select(t => t.Path)).ToList()); }
        catch { /* a queue that cannot be saved must never get in the way of the broadcast */ }
    }

    /// <summary>Puts the queue of the previous session back, with up-to-date tags from the library; songs no longer in it are skipped.</summary>
    private void RestoreQueue()
    {
        try
        {
            var paths = QueueStore.Load(QueueStore.DefaultPath);
            if (paths.Count == 0) return;
            var found = _db.TracksByPath(paths);
            foreach (var p in paths)
                if (found.TryGetValue(p, out var t)) _queue.Add(t);
        }
        catch { /* start with an empty queue instead */ }
    }

    private void Shutdown()
    {
        _closing = true;
        Loc.I.LanguageChanged -= OnLanguageChanged;           // a closed window no longer follows the app-wide events
        Loc.I.LanguageChanged -= OnLanguageChangedTabs;
        _backupTimer.Stop();
        _deviceRetry.Stop();
        _queueSave.Stop();
        SaveQueue();
        _loudnessBatch.Stop();                 // a running measurement ends here and is NOT resumed next time; the user restarts it by hand
        SkinManager.Changed -= OnSkinChanged;
        _normalizer.Dispose();
        _uiTimer.Stop();
        _settings.AutoDj = AutoDjBox.IsChecked == true;
        _settings.CrossfadeSeconds = (double)(XfadeBox.Value ?? 4);
        if (_layoutReady) { SaveCurrentTab(); _settings.Workspaces = _set; }
        SaveWindowPlacement();
        if (_requestsWindow != null && !_demoWebsite) RememberRequestsWindow(_requestsWindow, open: true);   // opens again next time
        if (_jinglesWindow != null) RememberJinglesWindow(_jinglesWindow);   // PoppedOut stays: it opens again next time
        _jinglesBoard.Detach();
        TrackDrag.Started -= OnTrackDragStarted;
        SaveSettings();
        _listenerStats.Dispose();              // only cancels; a request still running is not waited for
        _website.Dispose();                    // the same; closing the app does not log out
        _encoder.Dispose();
        _engine.Dispose();
        _db.Dispose();
        Dispatcher.UIThread.UnhandledException -= OnUnhandledException;   // last: an error while closing is still caught
    }
}
