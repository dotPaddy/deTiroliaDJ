using Avalonia.Controls;
using Avalonia.Platform.Storage;
using TiroliaDJ.Core;
using TiroliaDJ.Core.Audio;
using TiroliaDJ.Core.Library;
using TiroliaDJ.Core.Streaming;
using TiroliaDJ.Core.Website;

namespace TiroliaDJ.App;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _s;
    private readonly LibraryDb _db;
    private static readonly int[] Bitrates = { 64, 96, 128, 160, 192, 256, 320 };
    private static readonly string[] LanguageNames = { "English", "Nederlands", "Deutsch" }; // same order as Loc.Languages

    /// <summary>Set when the library was rescanned so the caller can refresh.</summary>
    public bool LibraryChanged { get; private set; }
    /// <summary>Folders scanned from this dialog; if they are not kept (Cancel), the caller takes them out of the library again.</summary>
    public IReadOnlyCollection<string> ScannedFolders => _scanned;
    private readonly List<string> _scanned = new();
    public bool Accepted { get; private set; }

    public SettingsWindow() : this(new AppSettings(), null!) { }

    private readonly System.Collections.ObjectModel.ObservableCollection<string> _folders = new();

    private readonly LoudnessBatch? _batch;
    private readonly Avalonia.Threading.DispatcherTimer _levelTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _wasRunning, _stopRequested;

    private readonly MicChannel? _mic;

    /// <summary>The page "Zenders" in the navigation list (USER 24 nov: one tab per station).</summary>
    public const int StationsPage = 5;
    /// <summary>Not a page of its own: "Zenders", at the tab Tirolia-Express of the station in use (Website > Instellingen voor de website…).</summary>
    public const int WebsitePage = 6;

    // the stations as the window shows them: copies, so Cancel leaves the settings as they were
    private readonly List<StationProfile> _stations = new();
    private string _activeId = "";                // the station to stream with after OK
    private int _shown = -1;                      // the station on the boxes
    private bool _loadingStation;
    private bool _closed;                         // the window is gone: nothing that was waiting may touch it
    private readonly Func<bool> _onAir;           // the stream is not off: no switching, and no fetching for the station in use
    private string? _fetchNote;                   // what the last "Instellingen ophalen" ended with, until the next station is shown
    private bool _fetching;
    private readonly WebsiteSession? _website;
    private WebsiteSnapshot? _demoWebsite;
    private string? _websiteNote;                 // after logging in or out here: what happened, until the address is edited
    private readonly Avalonia.Threading.DispatcherTimer _micTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };

    private readonly AudioEngine? _engine;      // sound-page changes are applied live, so the DJ hears what a slider does

    public SettingsWindow(AppSettings s, LibraryDb db, int startPage = 0, LoudnessBatch? batch = null, MicChannel? mic = null,
                          AudioEngine? engine = null, WebsiteSession? website = null, Func<bool>? onAir = null,
                          Func<bool>? scanRunning = null)
    {
        InitializeComponent();
        Icon = AppIcons.Current;
        _scanElsewhere = scanRunning ?? (() => false);
        _s = s; _db = db; _batch = batch; _mic = mic; _engine = engine; _website = website; _onAir = onAir ?? (() => false);

        // Device lists: the system default (stored as ""), the connected devices, and a saved device that is not
        // connected right now (shown as "... (niet aangesloten)") so that pressing OK keeps it instead of switching to
        // the standard device. What is saved comes from the list that was shown, never from a fresh enumeration.
        FillLocalizedLists();   // populate and select
        _filling = true;
        LangBox.SelectedIndex = string.IsNullOrEmpty(s.Language) ? 0 : Math.Max(0, Array.IndexOf(Loc.Languages, s.Language) + 1);
        _filling = false;

        // Language applies immediately while browsing the list; closing without OK restores the saved one.
        LangBox.SelectionChanged += (_, _) =>
        {
            if (_filling) return;
            Loc.I.SetLanguage(LangBox.SelectedIndex > 0 ? Loc.Languages[LangBox.SelectedIndex - 1] : "");
        };
        // like the language: the skin is shown live while browsing the list; closing without OK goes back to the saved one
        SkinBox.SelectionChanged += (_, _) => { if (!_filling && SkinBox.SelectedIndex >= 0) SkinManager.Apply(SkinManager.All[SkinBox.SelectedIndex].Id); };
        IconBox.SelectionChanged += (_, _) => { if (!_filling && IconBox.SelectedIndex >= 0) AppIcons.Apply(AppIcons.All[IconBox.SelectedIndex].Id); };
        Loc.I.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) =>
        {
            Loc.I.LanguageChanged -= OnLanguageChanged;
            if (!Accepted) Loc.I.SetLanguage(_s.Language);
            if (!Accepted) SkinManager.Apply(_s.Skin);
            if (!Accepted) AppIcons.Apply(_s.AppIcon);
            if (!Accepted && _engine != null)
            {
                // the sound page is heard live while trying out; Cancel puts back what is saved
                _engine.Leveling = _s.Leveling;
                _engine.RadioStrength = _s.RadioStrength;
                _engine.RadioTuning = _s.RadioCustom;
                _engine.SetEq(_s.Eq);
            }
        };

        Kind.ItemsSource = new[] { "Icecast 2", "Shoutcast v1", "Shoutcast v2" };
        Kind.SelectionChanged += (_, _) => UpdateServerRows();
        Nav.SelectionChanged += (_, _) => { if (!_filling) OnNavPicked(); };
        Bitrate.ItemsSource = Bitrates;

        foreach (var f in s.LibraryFolders) _folders.Add(f);
        LibFolders.ItemsSource = _folders;
        StopMusicBox.IsChecked = s.StopMusicWithStream;
        StartMusicBox.IsChecked = s.StartMusicWithStream;
        Caption.TextChanged += (_, _) => UpdateCaptionPreview();
        TitleCharsBox.ItemsSource = new[] { Loc.T("TitleCharsAll"), Loc.T("TitleCharsSimple") };
        TitleCharsBox.SelectionChanged += (_, _) => UpdateCaptionPreview();
        ListenersUrl.TextChanged += (_, _) => UpdateListenersHint();
        InitWebsite();
        InitStations();                                   // fills the station boxes with the station in use

        AddFolderBtn.Click += async (_, _) =>
        {
            var path = await LibraryActions.PickFolderAsync(this);
            if (path != null && !_folders.Any(f => LibraryActions.Same(f, path))) _folders.Add(path);
        };
        RemoveFolderBtn.Click += (_, _) => { if (LibFolders.SelectedItem is string f) _folders.Remove(f); };
        ScanBtn.Click += async (_, _) => await ScanAsync();
        RefreshDbInfo();
        KeepMissingNum.Value = Math.Clamp(s.KeepMissingDays, LibraryDb.MinKeepMissingDays, LibraryDb.MaxKeepMissingDays);
        PlayAtStartBox.IsChecked = s.PlayAtStart;
        OpenDataBtn.Click += (_, _) =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AppSettings.Dir) { UseShellExecute = true }); }
            catch { /* no file manager available: the path is shown above anyway */ }
        };
        if (startPage >= StationsPage) SelectStation(_shown >= 0 ? _shown : 0);       // "Zenders": the station in use
        else Nav.SelectedIndex = Math.Clamp(startPage, 0, StationsPage - 1);
        Closed += (_, _) => _closed = true;
        if (startPage == WebsitePage && Shown.IsTirolia) StationPages.SelectedItem = TiroliaTab;
        InitMic();
        InitLeveling();
        InitSound();
        CueDev.SelectionChanged += (_, _) => { if (!_filling) UpdateCueNote(); };
        UpdateCueNote();
        OkBtn.Click += (_, _) => { Apply(); Accepted = true; Close(); };
        CancelBtn.Click += (_, _) => Close();
    }

    private bool _filling;

    // ---------------------------------------------------------------- microphone page

    private void InitMic()
    {
        var m = _s.Mic ??= new MicSettings();
        MicGainNum.Value = (decimal)m.InputGainDb; MicGateNum.Value = (decimal)m.GateDb;
        MicLowCutBox.IsChecked = m.LowCut; MicDuckBox.IsChecked = m.AutoDuck; MicDuckSpeakersBox.IsChecked = m.DuckSpeakers;
        MicDuckNum.Value = (decimal)m.DuckDb; MicHoldNum.Value = m.DuckHoldMs; MicReleaseNum.Value = m.DuckReleaseMs;
        MicToStreamBox.IsChecked = m.ToStream; MicToSpeakersBox.IsChecked = m.ToSpeakers; MicToCueBox.IsChecked = m.ToCue;
        _micTimer.Tick += (_, _) =>
        {
            if (_mic == null) return;
            double db = 20 * Math.Log10(Math.Max(_mic.Level, 1e-6));
            MicLevelBar.Value = Math.Clamp((db + 60) / 60, 0, 1);              // 0 .. -60 dB across the bar
        };
        _micTimer.Start();
        Closed += (_, _) => _micTimer.Stop();
    }

    /// <summary>Lists the input devices; the first entry (system default) is translated, so this is redone on a language change.</summary>
    private void FillMicDevices()
    {
        var keep = Chosen(MicDeviceBox, _micValues, _s.Mic?.Device ?? "");
        (_micValues, var labels) = DeviceChoices(MicCapture.ListDevices(), keep, Loc.T("MicDefaultDevice"));
        MicDeviceBox.ItemsSource = labels;
        MicDeviceBox.SelectedIndex = IndexOf(_micValues, keep);
    }

    private List<string> _mainValues = new(), _cueValues = new(), _micValues = new();

    /// <summary>
    /// The choices of a device list: the standard device (""), the connected devices, and the saved device when it is
    /// not connected right now. Returns the values to store and the texts to show, in the same order.
    /// </summary>
    private static (List<string> Values, List<string> Labels) DeviceChoices(IReadOnlyList<string> connected, string saved, string standardLabel, string? noneLabel = null)
    {
        var values = new List<string>(); var labels = new List<string>();
        if (noneLabel != null) { values.Add(AudioEngine.NoDevice); labels.Add(noneLabel); }   // the headphones can be "none"
        values.Add(""); labels.Add(standardLabel);
        values.AddRange(connected); labels.AddRange(connected);
        if (!string.IsNullOrWhiteSpace(saved) && saved != AudioEngine.NoDevice && !connected.Any(d => AudioEngine.SameDevice(saved, d)))
        {
            values.Add(saved); labels.Add(Loc.T("DeviceNotConnected", saved));
        }
        return (values, labels);
    }

    private static int IndexOf(List<string> values, string device) =>
        device == AudioEngine.NoDevice ? Math.Max(0, values.IndexOf(AudioEngine.NoDevice)) :
        string.IsNullOrWhiteSpace(device) ? Math.Max(0, values.IndexOf("")) :
        Math.Max(0, values.FindIndex(v => v != "" && v != AudioEngine.NoDevice && AudioEngine.SameDevice(device, v)));

    /// <summary>The device currently selected in a list (or the saved one before the list was filled).</summary>
    private static string Chosen(ComboBox box, List<string> values, string saved) =>
        box.SelectedIndex >= 0 && box.SelectedIndex < values.Count ? values[box.SelectedIndex] : saved;

    private void ApplyMic()
    {
        var m = _s.Mic ??= new MicSettings();
        m.Device = Chosen(MicDeviceBox, _micValues, m.Device ?? "");
        m.InputGainDb = (float)(MicGainNum.Value ?? 0);
        m.GateDb = (float)(MicGateNum.Value ?? -50);
        m.LowCut = MicLowCutBox.IsChecked == true;
        m.AutoDuck = MicDuckBox.IsChecked == true;
        m.DuckSpeakers = MicDuckSpeakersBox.IsChecked == true;
        m.DuckDb = (float)(MicDuckNum.Value ?? 12);
        m.DuckHoldMs = (int)(MicHoldNum.Value ?? 600);
        m.DuckReleaseMs = (int)(MicReleaseNum.Value ?? 800);
        m.ToStream = MicToStreamBox.IsChecked == true;
        m.ToSpeakers = MicToSpeakersBox.IsChecked == true;
        m.ToCue = MicToCueBox.IsChecked == true;
    }

    // ---------------------------------------------------------------- volume leveling page

    private void InitLeveling()
    {
        LevelBox.SelectionChanged += (_, _) =>
        {
            if (_filling) return;
            UpdateLevelTexts();
            if (_engine != null) _engine.Leveling = (LevelingMode)Math.Max(0, LevelBox.SelectedIndex);   // heard right away
        };
        MeasureBtn.Click += (_, _) => ToggleMeasuring();
        _levelTimer.Tick += (_, _) => UpdateLevelStatus();
        _levelTimer.Start();
        Closed += (_, _) => _levelTimer.Stop();       // the measuring itself keeps running without this window
        _filling = true;
        LevelBox.SelectedIndex = (int)_s.Leveling;
        RadioBox.SelectedIndex = (int)_s.RadioStrength;
        _filling = false;
        UpdateLevelTexts();
        RefreshLevelStats();
        UpdateLevelStatus();
    }

    // ---------------------------------------------------------------- sound page (EQ + the advanced radio values)

    private bool _fillingSound;
    private bool _radioCustom;      // the advanced sliders deviate from the chosen preset

    private void InitSound()
    {
        _fillingSound = true;
        EqLowSlider.Value = _s.Eq.LowDb; EqMidSlider.Value = _s.Eq.MidDb; EqHighSlider.Value = _s.Eq.HighDb;
        FillRadioSliders(_s.RadioCustom ?? RadioTuning.FromStrength(_s.RadioStrength));
        _radioCustom = _s.RadioCustom != null;
        RadioAdvancedBox.IsExpanded = _radioCustom;             // whoever tuned it will want to see it again
        _fillingSound = false;
        UpdateSoundTexts();

        foreach (var sl in new[] { EqLowSlider, EqMidSlider, EqHighSlider })
            sl.ValueChanged += (_, _) => { if (!_fillingSound) EqMoved(); };
        EqFlatBtn.Click += (_, _) => { EqLowSlider.Value = 0; EqMidSlider.Value = 0; EqHighSlider.Value = 0; };
        foreach (var sl in new[] { AgcSlider, BassThr, BassRatio, BassGain, MidThr, MidRatio, MidGain, TrebleThr, TrebleRatio, TrebleGain })
            sl.ValueChanged += (_, _) => { if (!_fillingSound) RadioMoved(); };
        RadioResetBtn.Click += (_, _) => LoadRadioPreset();
        RadioBox.SelectionChanged += (_, _) =>
        {
            if (_filling || _fillingSound) return;
            if (_engine != null) _engine.RadioStrength = (RadioStrength)Math.Max(0, RadioBox.SelectedIndex);
            LoadRadioPreset();                                  // choosing a strength means: that preset, not old tweaks
        };
    }

    /// <summary>The EQ is heard live while dragging; Cancel puts the saved values back.</summary>
    private void EqMoved()
    {
        UpdateSoundTexts();
        _engine?.SetEq(new EqSettings { LowDb = EqLowSlider.Value, MidDb = EqMidSlider.Value, HighDb = EqHighSlider.Value });
    }

    /// <summary>An advanced slider moved: decide honestly whether this still is the preset, and apply it live.</summary>
    private void RadioMoved()
    {
        var t = ReadRadioSliders();
        _radioCustom = !t.SameAs(RadioTuning.FromStrength((RadioStrength)Math.Max(0, RadioBox.SelectedIndex)));
        UpdateSoundTexts();
        if (_engine != null) _engine.RadioTuning = _radioCustom ? t : null;
    }

    private void LoadRadioPreset()
    {
        FillRadioSliders(RadioTuning.FromStrength((RadioStrength)Math.Max(0, RadioBox.SelectedIndex)));
        RadioMoved();
    }

    private void FillRadioSliders(RadioTuning t)
    {
        bool was = _fillingSound; _fillingSound = true;
        AgcSlider.Value = t.AgcTargetDb;
        BassThr.Value = t.BassThresholdDb; BassRatio.Value = t.BassRatio; BassGain.Value = t.BassGainDb;
        MidThr.Value = t.MidThresholdDb; MidRatio.Value = t.MidRatio; MidGain.Value = t.MidGainDb;
        TrebleThr.Value = t.TrebleThresholdDb; TrebleRatio.Value = t.TrebleRatio; TrebleGain.Value = t.TrebleGainDb;
        _fillingSound = was;
    }

    private RadioTuning ReadRadioSliders() => new()
    {
        AgcTargetDb = (float)AgcSlider.Value,
        BassThresholdDb = (float)BassThr.Value, BassRatio = (float)BassRatio.Value, BassGainDb = (float)BassGain.Value,
        MidThresholdDb = (float)MidThr.Value, MidRatio = (float)MidRatio.Value, MidGainDb = (float)MidGain.Value,
        TrebleThresholdDb = (float)TrebleThr.Value, TrebleRatio = (float)TrebleRatio.Value, TrebleGainDb = (float)TrebleGain.Value,
    };

    private void UpdateSoundTexts()
    {
        static string Db(double v) => (v > 0 ? "+" : "") + v.ToString("0.#") + " dB";
        EqLowValue.Text = Db(EqLowSlider.Value); EqMidValue.Text = Db(EqMidSlider.Value); EqHighValue.Text = Db(EqHighSlider.Value);
        AgcValue.Text = Db(AgcSlider.Value);
        BassThrValue.Text = Db(BassThr.Value); MidThrValue.Text = Db(MidThr.Value); TrebleThrValue.Text = Db(TrebleThr.Value);
        BassRatioValue.Text = BassRatio.Value.ToString("0.0") + " : 1";
        MidRatioValue.Text = MidRatio.Value.ToString("0.0") + " : 1";
        TrebleRatioValue.Text = TrebleRatio.Value.ToString("0.0") + " : 1";
        BassGainValue.Text = Db(BassGain.Value); MidGainValue.Text = Db(MidGain.Value); TrebleGainValue.Text = Db(TrebleGain.Value);
        RadioCustomNote.IsVisible = _radioCustom;
    }

    /// <summary>Explanation of the chosen method, and the intensity choice only where it matters.</summary>
    private void UpdateLevelTexts()
    {
        var mode = (LevelingMode)Math.Max(0, LevelBox.SelectedIndex);
        LevelDesc.Text = Loc.T(mode switch { LevelingMode.Off => "LevelDescOff", LevelingMode.Realtime => "LevelDescRealtime", _ => "LevelDescNormalize" });
        RadioRow.IsVisible = mode == LevelingMode.Realtime;
        MeasureBox.IsVisible = mode == LevelingMode.Normalize;      // measuring songs is only needed for per-song normalisation
    }

    private static string FormatDuration(TimeSpan t)
    {
        if (t.TotalHours >= 48) return Loc.T("DurDays", Math.Round(t.TotalDays));
        if (t.TotalHours >= 1)
        {
            int h = (int)t.TotalHours;
            return t.Minutes > 0 ? Loc.T("DurHours", h) + " " + Loc.T("DurMinutes", t.Minutes) : Loc.T("DurHours", h);
        }
        return t.TotalMinutes >= 1 ? Loc.T("DurMinutes", (int)Math.Round(t.TotalMinutes)) : Loc.T("DurLess");
    }

    /// <summary>How many songs still need measuring, how much music that is and a time estimate for this PC.</summary>
    private void RefreshLevelStats()
    {
        if (_db == null) return;
        var (measured, unmeasured, failed, seconds) = _db.LoudnessStats();
        LevelStats.Text = unmeasured == 0
            ? Loc.T("LevelAllMeasured")
            : Loc.T("LevelStats", unmeasured.ToString("N0"), (measured + unmeasured + failed).ToString("N0"),
                    FormatDuration(TimeSpan.FromSeconds(seconds)),
                    FormatDuration(LoudnessBatch.Estimate(seconds, _s.AnalysisSpeedX)), _s.AnalysisSpeedX.ToString("0"));
    }

    private void ToggleMeasuring()
    {
        if (_batch == null || _db == null) return;
        if (_batch.IsRunning) { _stopRequested = true; _batch.Stop(); UpdateLevelStatus(); return; }
        if (_db.LoudnessStats().Unmeasured == 0) { RefreshLevelStats(); return; }
        _stopRequested = false; _wasRunning = true;
        _batch.Start(_db);                                   // runs in the background; nothing restarts it later by itself
        UpdateLevelStatus();
    }

    private void UpdateLevelStatus()
    {
        var b = _batch;
        bool running = b?.IsRunning == true;
        MeasureBtn.Content = Loc.T(running ? "LevelStop" : "LevelStart");
        MeasureBtn.IsEnabled = b != null;
        LevelBar.IsVisible = running;
        if (b == null) return;
        if (running)
        {
            _wasRunning = true;
            int processed = b.Done + b.SkippedOffline + b.Failed;
            LevelBar.Value = b.Total > 0 ? Math.Min(1.0, (double)processed / b.Total) : 0;
            LevelStatus.Text = Loc.T("LevelRunning", processed.ToString("N0"), b.Total.ToString("N0"), b.SkippedOffline, b.Failed,
                                     FormatDuration(b.Remaining(_s.AnalysisSpeedX)));
        }
        else if (_wasRunning)                                // it just ended: say how
        {
            _wasRunning = false;
            LevelStatus.Text = _stopRequested ? Loc.T("LevelStopped", b.Done.ToString("N0"))
                                              : Loc.T("LevelFinished", b.Done.ToString("N0"), b.SkippedOffline, b.Failed);
            RefreshLevelStats();
        }
    }

    private void ShowPage(int index)
    {
        var pages = new Control[] { Page0, Page1, Page2, Page7, Page6, PageStations };   // same order as the navigation list
        for (int i = 0; i < pages.Length; i++) pages[i].IsVisible = i == index;
        UpdatePageTitle();
    }

    /// <summary>The title above the page: the name of the page, and for a station "Zender: Tirolia-Express".</summary>
    private void UpdatePageTitle()
    {
        if (PageStations.IsVisible && _shown >= 0 && _shown < _stations.Count) PageTitle.Text = Loc.T("StationPageTitle", Shown.Label(_shown));
        else PageTitle.Text = Nav.SelectedIndex >= 0 && Nav.SelectedIndex < NavKeys.Length ? Loc.T(NavKeys[Nav.SelectedIndex]) : "";
    }

    // ---------------------------------------------------------------- the list on the left

    /// <summary>The pages, in the order of the list; "Zenders" is the last and the stations follow it, a step inwards.</summary>
    private static readonly string[] NavKeys = { "NavGeneral", "MusicLibrary", "AudioOutput", "NavMic", "NavLeveling", "NavStations" };

    /// <summary>The place of a station in the list on the left.</summary>
    private static int NavOfStation(int station) => StationsPage + 1 + station;

    /// <summary>
    /// (Re)builds the list: the pages, then one line per station under "Zenders" (USER 25 nov: tabs across the top
    /// were not clear), then "+ Nieuwe zender". A station's line has a menu on the right mouse button.
    /// </summary>
    private void FillNav(int select)
    {
        bool was = _filling;
        _filling = true;
        try
        {
            Nav.SelectedIndex = -1;                 // first: taking the chosen line away under the list's feet makes it stumble
            Nav.Items.Clear();
            foreach (var key in NavKeys) Nav.Items.Add(new ListBoxItem { Content = Loc.T(key) });
            for (int i = 0; i < _stations.Count; i++) Nav.Items.Add(StationLine(i));
            Nav.Items.Add(new ListBoxItem { Content = Loc.T("StationNew"), Classes = { "navsub" }, Tag = "new" });
            Nav.SelectedIndex = Math.Clamp(select, 0, Nav.Items.Count - 2);
        }
        finally { _filling = was; }
    }

    private ListBoxItem StationLine(int index)
    {
        var copy = new MenuItem { Header = Loc.T("StationCopy") };
        var remove = new MenuItem { Header = Loc.T("StationDelete") };
        var station = _stations[index];
        copy.Click += (_, _) => { if (PickStationLine(station)) { StoreStation(); AddStation(Shown.Duplicate(_shown)); } };
        remove.Click += async (_, _) => { if (PickStationLine(station)) await DeleteStationAsync(); };
        var menu = new ContextMenu { ItemsSource = new[] { copy, remove } };
        // not the last station, and not the one that is on the air
        menu.Opening += (_, _) => remove.IsEnabled = _stations.Count > 1 && !(_onAir() && station.Id == _s.Station.Id);
        return new ListBoxItem { Content = TabLabel(index), Classes = { "navsub" }, ContextMenu = menu };
    }

    /// <summary>Puts a station on the boxes from its menu; false when it is gone meanwhile.</summary>
    private bool PickStationLine(StationProfile station)
    {
        int at = _stations.IndexOf(station);
        if (at < 0) return false;
        SelectStation(at);
        return true;
    }

    /// <summary>What the DJ picked in the list on the left.</summary>
    private void OnNavPicked()
    {
        int i = Nav.SelectedIndex;
        if (i < 0) return;
        if (i < StationsPage) { ShowPage(i); return; }
        int station = i - StationsPage - 1;
        if (station >= 0 && station < _stations.Count) { SelectStation(station); return; }
        // "Zenders" itself goes on to the station shown last, "+ Nieuwe zender" makes one. Both choose another line or
        // build the list again, and that must wait until the list is done with this click.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            if (station < 0) SelectStation(_shown >= 0 ? _shown : 0);
            else AddStation(new StationProfile { Name = Loc.T("StationN", _stations.Count + 1) });
        });
    }

    /// <summary>Shows a station: its line in the list is the chosen one, its settings are on the boxes.</summary>
    private void SelectStation(int station)
    {
        station = Math.Clamp(station, 0, _stations.Count - 1);
        bool was = _filling;
        _filling = true;
        try { Nav.SelectedIndex = NavOfStation(station); }
        finally { _filling = was; }
        ShowStation(station);
        ShowPage(StationsPage);
    }

    /// <summary>Icecast needs mountpoint + user; Shoutcast v1 needs neither; v2 adds the stream id.</summary>
    private void UpdateServerRows()
    {
        var kind = (ServerKind)Math.Max(0, Kind.SelectedIndex);
        RowMount.IsVisible = RowUser.IsVisible = kind == ServerKind.Icecast;
        RowSid.IsVisible = kind == ServerKind.Shoutcast2;
    }

    private void OnLanguageChanged()
    {
        FillLocalizedLists();
        UpdateCaptionPreview();
        UpdateListenersHint();
        UpdateWebsiteTexts();
        RefreshStationList(); UpdateStationTexts();
        UpdateLevelTexts(); RefreshLevelStats(); UpdateLevelStatus();
        RefreshDbInfo();           // also built in code, so a language change must rewrite it too
        UpdateCueNote();
    }

    /// <summary>"No headphones" chosen: say what that means, and grey out "microphone in the headphones".</summary>
    private void UpdateCueNote()
    {
        bool off = Chosen(CueDev, _cueValues, _s.CueDevice) == AudioEngine.NoDevice;
        CueOffNote.IsVisible = off;
        MicToCueBox.IsEnabled = !off;
    }

    /// <summary>(Re)builds the lists whose first entry is translated, keeping the current selections.</summary>
    private void FillLocalizedLists()
    {
        _filling = true;
        try
        {
            var devs = AudioEngine.ListOutputDevices();
            string main = Chosen(MainDev, _mainValues, _s.MainDevice), cue = Chosen(CueDev, _cueValues, _s.CueDevice);
            int lang = LangBox.SelectedIndex, nav = Nav.SelectedIndex, hover = HoverBox.SelectedIndex;
            HoverBox.ItemsSource = new[] { Loc.T("HoverOff"), Loc.T("HoverText"), Loc.T("HoverDetails") };
            HoverBox.SelectedIndex = hover < 0 ? (int)_s.HoverInfo : hover;
            FillMicDevices();
            int skin = SkinBox.SelectedIndex;
            SkinBox.ItemsSource = SkinManager.All.Select(p => Loc.T(p.NameKey)).ToList();
            SkinBox.SelectedIndex = skin < 0 ? Math.Max(0, SkinManager.All.ToList().FindIndex(p => p.Id == _s.Skin)) : skin;
            int icon = IconBox.SelectedIndex;
            // Data plus a template, not ready-made controls: a ComboBox shows a control item in its closed box only as a
            // faded picture of it. The template must take a null item: while the list is being replaced (language
            // change) the closed box is rebuilt with an empty selection first, and a throw here unwinds through
            // FillLocalizedLists and leaves the whole dialog half-filled.
            IconBox.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<AppIcons.Choice>((c, _) => c == null ? null : new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
                Children =
                {
                    new Image { Source = AppIcons.Picture(c.Id), Width = 20, Height = 20 },
                    new TextBlock { Text = Loc.T(c.NameKey), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center },
                },
            }, supportsRecycling: false);
            IconBox.ItemsSource = AppIcons.All.ToList();      // a new list each time, so a language change redraws the names
            IconBox.SelectedIndex = icon < 0 ? Math.Max(0, AppIcons.All.ToList().FindIndex(c => c.Id == _s.AppIcon)) : icon;
            int level = LevelBox.SelectedIndex, radio = RadioBox.SelectedIndex;
            LevelBox.ItemsSource = new[] { Loc.T("LevelOff"), Loc.T("LevelNormalize"), Loc.T("LevelRealtime") };
            RadioBox.ItemsSource = new[] { Loc.T("RadioMild"), Loc.T("RadioNormal"), Loc.T("RadioStrong") };
            LevelBox.SelectedIndex = level < 0 ? (int)_s.Leveling : level;
            RadioBox.SelectedIndex = radio < 0 ? (int)_s.RadioStrength : radio;
            FillNav(Math.Max(0, nav));
            ShowPage(Math.Min(Nav.SelectedIndex, StationsPage));
            (_mainValues, var mainLabels) = DeviceChoices(devs, main, Loc.T("DefaultDevice"));
            (_cueValues, var cueLabels) = DeviceChoices(devs, cue, Loc.T("DefaultDevice"), Loc.T("CueNone"));
            MainDev.ItemsSource = mainLabels;
            CueDev.ItemsSource = cueLabels;
            LangBox.ItemsSource = new[] { Loc.T("LangAuto") }.Concat(LanguageNames).ToList();
            MainDev.SelectedIndex = IndexOf(_mainValues, main);
            CueDev.SelectedIndex = IndexOf(_cueValues, cue);
            LangBox.SelectedIndex = Math.Max(0, lang);
        }
        finally { _filling = false; }
    }

    /// <summary>Under the address box: what an empty box means, that the address came from the website, or that the typed address cannot be used.</summary>
    private void UpdateListenersHint()
    {
        var typed = ListenersUrl.Text?.Trim() ?? "";
        bool bad = typed.Length > 0 && ListenerSource.NormalizeUrl(typed) == null;
        bool fromWebsite = typed.Length > 0 && _shown >= 0 && Shown.Listeners is { StatsUrlFromWebsite: true } l && typed == (l.StatsUrl ?? "");
        ListenersUrlHint.Text = Loc.T(bad ? "ListenersUrlBad" : fromWebsite ? "ListenersUrlFromWebsite" : "ListenersUrlHint");
    }

    // ---------------------------------------------------------------- website page

    private void InitWebsite()
    {
        WebsiteUrl.TextChanged += (_, _) => { if (_loadingStation) return; _websiteNote = null; _fetchNote = null; UpdateWebsiteTexts(); };
        WebsiteEnabledBox.IsCheckedChanged += (_, _) =>
        {
            // not a Tirolia-Express station: its tab goes, so another one is shown
            if (WebsiteEnabledBox.IsChecked != true && ReferenceEquals(StationPages.SelectedItem, TiroliaTab)) StationPages.SelectedItem = ServerTab;
            UpdateWebsiteTexts();
        };
        WebsiteLoginBtn.Click += async (_, _) => await LogInAsync();
        WebsiteLogoutBtn.Click += (_, _) => LogOut();
        FetchStationBtn.Click += async (_, _) => await FetchStationAsync();
        if (_website != null)
        {
            // the session reports on a background thread
            Action changed = () => Avalonia.Threading.Dispatcher.UIThread.Post(UpdateWebsiteTexts);
            _website.Changed += changed;
            Closed += (_, _) => _website.Changed -= changed;
        }
        UpdateWebsiteTexts();
    }

    private WebsiteSnapshot WebsiteNow => _demoWebsite ?? _website?.Snapshot ?? WebsiteSnapshot.Off;

    /// <summary>tools/SkinShots: the page as if the website had answered (nothing is asked).</summary>
    internal void DemoWebsite(WebsiteSnapshot snapshot) { _demoWebsite = snapshot; UpdateWebsiteTexts(); }

    /// <summary>
    /// The address hint, the line on where the link stands, and which buttons work. The session works with the
    /// confirmed settings; a ticked box or another address only counts after OK, and the line says so.
    /// </summary>
    private void UpdateWebsiteTexts()
    {
        if (_shown < 0) return;                           // still building the window
        var typed = WebsiteUrl.Text;
        bool bad = WebsiteAddress.Normalize(typed) == null;
        WebsiteUrlHint.Text = Loc.T(bad ? "WebUrlBad" : "WebUrlHint");
        var snap = WebsiteNow;
        var web = _s.Website;                             // what the session works with: the confirmed station in use
        var mine = Shown.Website;                         // the station on the boxes (names of its last login)
        bool on = WebsiteEnabledBox.IsChecked == true;
        bool sameSite = WebsiteAddress.Same(typed, web.BaseUrl);    // the login is the website's: shared by its stations
        string who = string.IsNullOrWhiteSpace(mine.DjName) ? mine.AccountName : mine.DjName;
        WebsiteStatus.Text = _websiteNote
            ?? (!on ? Loc.T(snap.HasLogin ? "WebStateOffLoggedIn" : "WebStateOff")
              : !web.Enabled || !sameSite ? (snap.HasLogin && sameSite && who.Length > 0 ? Loc.T("WebLoginDone", who) : Loc.T("WebStateNotLoggedIn"))
              : WebsiteTexts.StatusLine(snap));
        bool canTalk = _website != null || _demoWebsite != null;
        WebsiteLoginBtn.IsEnabled = canTalk && !bad;
        WebsiteLogoutBtn.IsEnabled = canTalk && snap.HasLogin;
        // fetching the station's settings: not during a broadcast with this station (a new server cuts off the listeners)
        bool liveHere = _onAir() && Shown.Id == _s.Station.Id;
        FetchStationBtn.IsEnabled = _website != null && !bad && !_fetching && !liveHere;
        var note = _fetching ? Loc.T("FetchStationBusy") : liveHere ? Loc.T("FetchStationLive") : _fetchNote ?? "";
        FetchStationNote.Text = note;
        FetchStationNote.IsVisible = note.Length > 0;
    }

    /// <summary>The login dialog. The login itself runs in the background and is kept at once (also when Settings is cancelled).</summary>
    private async Task LogInAsync()
    {
        if (_website == null || WebsiteAddress.Normalize(WebsiteUrl.Text) is not { } url) { UpdateWebsiteTexts(); return; }
        var session = _website;
        // the name of the last login of THIS station; a station that never logged in gets the one of the station in use
        var known = Shown.Website.AccountName is { Length: > 0 } own ? own : _s.Website.AccountName;
        var login = await LoginWindow.Ask(this, known, (user, password) => session.LoginAsync(url, user, password));
        if (login == null) return;
        if (WebsiteUrl.Text != url) WebsiteUrl.Text = url;
        // the names of the login are kept at once, like the login itself (also when Settings is cancelled)
        foreach (var web in LoginNames()) { web.AccountName = login.Name; web.DjName = login.DjName; web.Uid = login.Uid; }
        bool confirmed = WebsiteEnabledBox.IsChecked == true && _s.Website.Enabled && WebsiteAddress.Same(url, _s.Website.BaseUrl);
        var who = string.IsNullOrWhiteSpace(login.DjName) ? login.Name : login.DjName;
        _websiteNote = confirmed ? null : Loc.T("WebLoginDone", who);     // the session reports the rest
        UpdateWebsiteTexts();
    }

    private void LogOut()
    {
        _website?.Logout();
        foreach (var web in LoginNames()) { web.Uid = 0; web.DjName = ""; }
        _websiteNote = Loc.T("WebLogoutDone");
        UpdateWebsiteTexts();
        WebsiteLogoutBtn.IsEnabled = false;
    }

    /// <summary>Where the names of a login are kept: the station shown, and the same station in the saved settings.</summary>
    private IEnumerable<WebsiteSettings> LoginNames()
    {
        yield return Shown.Website;
        if (_s.Stations.Find(p => p.Id == Shown.Id) is { } saved) yield return saved.Website;
    }

    private void UpdateCaptionPreview()
    {
        var sample = new Track { Artist = "Jan Smit", Title = "Mijn lieve oma", Album = "Voorbeeld", Genre = "Pop" };
        CaptionPreview.Text = Loc.T("CaptionPreview", CaptionTemplate.Render(Caption.Text, sample));
        // a fixed name with letters outside Latin-1, so the DJ sees what the choice does
        var chars = new StreamSettings { TitleCharacters = ChosenTitleCharacters() };
        TitleCharsExample.Text = Loc.T("TitleCharsExample", SourceConnection.TitleText(chars, "Dvořák – Zečić’s Café"));
    }

    private TitleCharacters ChosenTitleCharacters() =>
        TitleCharsBox.SelectedIndex == 1 ? TitleCharacters.SimpleCharacters : TitleCharacters.AllCharacters;

    private CancellationTokenSource? _scanCts;
    private Task? _scanTask;
    /// <summary>The main window is scanning (started from the library's menu, or carrying on a scan of an earlier visit here).</summary>
    private readonly Func<bool> _scanElsewhere;
    private List<string> _scanFolders = new();

    private async Task ScanAsync()
    {
        if (_folders.Count == 0) { ScanText.Text = Loc.T("LibNoFolders"); return; }
        // never two scans at once (review 25 nov, 2.7): that is double work on the disk in the middle of a show
        if (_scanElsewhere()) { ScanText.Text = Loc.T("ScanElsewhere"); return; }
        ScanBtn.IsEnabled = false;
        var folders = _folders.ToList();
        _scanned.AddRange(folders.Where(f => !_scanned.Any(s => LibraryActions.Same(s, f))));   // noted before the scan starts
        _scanFolders = folders;
        _scanCts = new CancellationTokenSource();
        var scan = LibraryActions.ScanAsync(_db, folders, m => ScanText.Text = m, _scanCts.Token);
        _scanTask = scan;
        try { ScanText.Text = await scan; }
        catch (OperationCanceledException) { /* the dialog was closed during the scan; the caller takes over */ }
        finally
        {
            LibraryChanged = true;
            ScanBtn.IsEnabled = true; RefreshDbInfo();
        }
    }

    /// <summary>
    /// Stops a scan that is still running when the dialog has closed, and waits until it has really stopped, so the
    /// caller sees the final library. Returns the folders of the interrupted scan (empty when nothing was running).
    /// </summary>
    public async Task<IReadOnlyList<string>> StopScanAsync()
    {
        var scan = _scanTask;
        if (scan == null || scan.IsCompleted) return Array.Empty<string>();
        _scanCts?.Cancel();
        try { await scan; } catch (Exception) { /* cancelled or failed: either way it has stopped */ }
        return _scanFolders;
    }

    /// <summary>Shows which database file the app really uses and what is in it, so nobody has to guess where the library lives.</summary>
    private void RefreshDbInfo()
    {
        if (_db == null) { DbInfo.Text = ""; return; }
        var file = _db.FilePath;
        // with the write-ahead log, recent changes sit in library.db-wal until SQLite folds them into the file
        var stamps = new[] { file, file + "-wal" }.Where(File.Exists).Select(File.GetLastWriteTime).ToList();
        var changed = stamps.Count > 0 ? stamps.Max().ToString("g") : "-";
        var backup = LibraryFile.NewestBackup(file);
        DbInfo.Text = Loc.T("LibDbInfo", file, _db.Count(), changed) + "\n" +
                      (backup is { } b ? Loc.T("LibBackupInfo", b.Made.ToString("g")) : Loc.T("LibNoBackupYet"));
    }

    private void Apply()
    {
        _s.LibraryFolders = _folders.ToList();
        _s.LibraryFolder = "";
        _s.MainDevice = Chosen(MainDev, _mainValues, _s.MainDevice);
        _s.CueDevice = Chosen(CueDev, _cueValues, _s.CueDevice);
        _s.Language = LangBox.SelectedIndex > 0 ? Loc.Languages[LangBox.SelectedIndex - 1] : "";
        _s.HoverInfo = (HoverInfoMode)Math.Max(0, HoverBox.SelectedIndex);
        _s.PlayAtStart = PlayAtStartBox.IsChecked == true;
        _s.KeepMissingDays = (int)Math.Clamp(KeepMissingNum.Value ?? LibraryDb.DefaultKeepMissingDays, LibraryDb.MinKeepMissingDays, LibraryDb.MaxKeepMissingDays);
        _s.Skin = SkinManager.All[Math.Clamp(SkinBox.SelectedIndex, 0, SkinManager.All.Count - 1)].Id;
        _s.AppIcon = AppIcons.All[Math.Clamp(IconBox.SelectedIndex, 0, AppIcons.All.Count - 1)].Id;
        ApplyMic();
        _s.Leveling = (LevelingMode)Math.Max(0, LevelBox.SelectedIndex);
        _s.RadioStrength = (RadioStrength)Math.Max(0, RadioBox.SelectedIndex);
        _s.RadioCustom = _radioCustom ? ReadRadioSliders() : null;      // the preset itself is not saved as "custom"
        _s.Eq.LowDb = EqLowSlider.Value; _s.Eq.MidDb = EqMidSlider.Value; _s.Eq.HighDb = EqHighSlider.Value;
        _s.StopMusicWithStream = StopMusicBox.IsChecked == true;
        _s.StartMusicWithStream = StartMusicBox.IsChecked == true;
        StoreStation();                                   // the boxes of the station shown
        _s.Stations = _stations;                          // the copies become the stations, with what was added or removed
        _s.ActiveStation = _activeId;
    }

    // ---------------------------------------------------------------- the page "Zenders" (USER 24 nov)

    /// <summary>The station on the boxes.</summary>
    private StationProfile Shown => _stations[Math.Clamp(_shown, 0, _stations.Count - 1)];

    private void InitStations()
    {
        foreach (var p in _s.Stations) _stations.Add(p.Copy());
        if (_stations.Count == 0) _stations.Add(_s.Station.Copy());
        _activeId = _s.Station.Id;
        CopyStationBtn.Click += (_, _) => { StoreStation(); AddStation(Shown.Duplicate(_shown)); };
        DeleteStationBtn.Click += async (_, _) => await DeleteStationAsync();
        StationLabelBox.TextChanged += (_, _) =>
        {
            if (_loadingStation || _shown < 0) return;
            Shown.Name = StationLabelBox.Text?.Trim() ?? "";
            UpdateTabLabel();
        };
        StationName.TextChanged += (_, _) =>                  // a station without a name of its own is called after it
        {
            if (_loadingStation || _shown < 0) return;
            Shown.Stream.Name = StationName.Text ?? "";
            UpdateTabLabel();
        };
        ShowStation(Math.Max(0, _stations.FindIndex(p => p.Id == _activeId)));
        RefreshStationList();
    }

    private void UpdateTabLabel()
    {
        int line = NavOfStation(_shown);
        if (_shown >= 0 && line < Nav.Items.Count && Nav.Items[line] is ListBoxItem item) item.Content = TabLabel(_shown);
        StationLabelBox.PlaceholderText = Shown.DefaultLabel(_shown);
        UpdatePageTitle();
    }

    /// <summary>The text of a station's line in the list: its name, with a dot for the one the stream goes to.</summary>
    private string TabLabel(int i) => (_stations[i].Id == _activeId ? "● " : "") + _stations[i].Label(i);

    /// <summary>The stations in the list on the left again (one was added, removed or renamed, or the language changed); what is chosen stays chosen.</summary>
    private void RefreshStationList()
    {
        bool onStation = Nav.SelectedIndex > StationsPage || PageStations.IsVisible;
        FillNav(onStation && _shown >= 0 ? NavOfStation(_shown) : Math.Max(0, Nav.SelectedIndex));
        UpdatePageTitle();
    }

    /// <summary>Puts another station on the boxes; what was typed for the previous one is kept (until OK or Cancel).</summary>
    private void ShowStation(int index)
    {
        index = Math.Clamp(index, 0, _stations.Count - 1);
        if (_shown >= 0 && _shown < _stations.Count && _shown != index) StoreStation();
        _shown = index;
        LoadStation(_stations[index]);
        UpdateStationTexts();
        UpdatePageTitle();
    }

    private void LoadStation(StationProfile p)
    {
        _loadingStation = true;
        try
        {
            var st = p.Stream;
            StationLabelBox.Text = p.Name;
            StationLabelBox.PlaceholderText = p.DefaultLabel(Math.Max(0, _stations.IndexOf(p)));
            Kind.SelectedIndex = (int)st.Kind;
            Host.Text = st.Host; Port.Value = st.Port; Mount.Text = st.Mount;
            User.Text = st.User; Password.Text = st.Password;
            Sid.Value = st.StreamId;
            Bitrate.SelectedItem = Bitrates.Contains(st.Bitrate) ? st.Bitrate : 128;
            StationName.Text = st.Name; Genre.Text = st.Genre; Description.Text = st.Description; Website.Text = st.Url;
            PublicBox.IsChecked = st.Public;
            Caption.Text = st.CaptionTemplate;
            TitleCharsBox.SelectedIndex = (int)st.TitleCharacters;
            ListenersShowBox.IsChecked = p.Listeners.Show;
            ListenersUrl.Text = p.Listeners.StatsUrl;
            WebsiteEnabledBox.IsChecked = p.Website.Enabled;
            WebsiteNowPlayingBox.IsChecked = p.Website.SendNowPlaying;
            WebsiteUrl.Text = p.Website.BaseUrl;
        }
        finally { _loadingStation = false; }
        _websiteNote = null; _fetchNote = null;
        if (!p.IsTirolia && ReferenceEquals(StationPages.SelectedItem, TiroliaTab)) StationPages.SelectedItem = ServerTab;
        UpdateServerRows(); UpdateCaptionPreview(); UpdateListenersHint(); UpdateWebsiteTexts();
    }

    /// <summary>The boxes into the station shown (a copy; the settings change only at OK).</summary>
    private void StoreStation()
    {
        if (_shown < 0 || _shown >= _stations.Count) return;
        var p = _stations[_shown];
        p.Name = StationLabelBox.Text?.Trim() ?? "";
        var st = p.Stream;
        st.Kind = (ServerKind)Math.Max(0, Kind.SelectedIndex);
        st.Host = Host.Text?.Trim() ?? "localhost";
        st.Port = (int)(Port.Value ?? 8000);
        st.Mount = Mount.Text?.Trim() ?? "/stream";
        st.User = User.Text?.Trim() ?? "source";
        st.Password = Password.Text ?? "";
        st.Bitrate = Bitrate.SelectedItem is int b ? b : 128;
        st.Name = StationName.Text ?? "";
        st.StreamId = (int)(Sid.Value ?? 1);
        st.Genre = Genre.Text ?? ""; st.Description = Description.Text ?? ""; st.Url = Website.Text?.Trim() ?? "";
        st.Public = PublicBox.IsChecked == true;
        st.CaptionTemplate = string.IsNullOrWhiteSpace(Caption.Text) ? CaptionTemplate.Default : Caption.Text;
        st.TitleCharacters = ChosenTitleCharacters();
        p.Listeners.Show = ListenersShowBox.IsChecked == true;         // not in Stream: never a reason to reconnect
        p.Listeners.SetByHand(ListenersUrl.Text);
        var web = p.Website;                                          // not in Stream either
        web.Enabled = WebsiteEnabledBox.IsChecked == true;
        web.SendNowPlaying = WebsiteNowPlayingBox.IsChecked == true;
        var typedUrl = WebsiteUrl.Text?.Trim() ?? "";
        web.BaseUrl = WebsiteAddress.Normalize(typedUrl) ?? (typedUrl.Length == 0 ? WebsiteSettings.DefaultBaseUrl : typedUrl);
    }

    private void AddStation(StationProfile p)
    {
        StoreStation();
        _stations.Add(p);
        FillNav(NavOfStation(_stations.Count - 1));
        SelectStation(_stations.Count - 1);
        StationPages.SelectedItem = ServerTab;
    }

    /// <summary>
    /// "Deze zender verwijderen": never the last one, and not the one on the air. It asks first: a station holds the
    /// server and the DJ's own user name and password, and one click took all of it (review 25 nov, 1.5).
    /// </summary>
    private async Task DeleteStationAsync()
    {
        if (_stations.Count <= 1 || (_onAir() && Shown.Id == _s.Station.Id)) { UpdateStationTexts(); return; }
        var gone = Shown;
        if (!await ConfirmWindow.Ask(this, Loc.T("StationDelete"), Loc.T("StationDeleteAsk", gone.Label(_shown)), Loc.T("Remove"), Loc.T("JingleKeep"))) return;
        int at = _stations.IndexOf(gone);
        if (at < 0 || _stations.Count <= 1 || (_onAir() && gone.Id == _s.Station.Id)) { UpdateStationTexts(); return; }   // changed while the question was open
        if (at != _shown) ShowStation(at);
        _stations.RemoveAt(at);
        if (gone.Id == _activeId) _activeId = _stations[0].Id;
        _shown = -1;                                                  // nothing left to keep of the one that went
        FillNav(NavOfStation(Math.Min(at, _stations.Count - 1)));
        SelectStation(Math.Min(at, _stations.Count - 1));
    }

    /// <summary>Which station is the one to stream with, and what can be done with the one shown.</summary>
    private void UpdateStationTexts()
    {
        if (_shown < 0) return;
        bool live = _onAir();
        bool chosen = Shown.Id == _activeId;
        bool inUse = Shown.Id == _s.Station.Id;
        StationInUseText.Text = chosen ? Loc.T(inUse ? "StationInUse" : "StationUseAfterOk") : "";
        StationInUseText.IsVisible = chosen && _stations.Count > 1;
        // where the stream goes is chosen in the main window, at "Stream starten" (USER 25 nov): say so for the others
        StationPickHint.IsVisible = !chosen;
        DeleteStationBtn.IsEnabled = _stations.Count > 1 && !(live && inUse);
        UpdateWebsiteTexts();
    }

    /// <summary>
    /// "Instellingen ophalen van Tirolia-Express": asks the website for the station's defaults, shows what changes, and
    /// fills the boxes only after "Overnemen". Nothing is saved before OK. The user name and password are never touched.
    /// </summary>
    private async Task FetchStationAsync()
    {
        if (_website == null || WebsiteAddress.Normalize(WebsiteUrl.Text) is not { } url) { UpdateWebsiteTexts(); return; }
        if (_onAir() && Shown.Id == _s.Station.Id) { UpdateWebsiteTexts(); return; }
        StoreStation();                                               // the boxes as they are now are what "now" means
        var station = Shown;
        _fetching = true; _fetchNote = null;
        UpdateWebsiteTexts();
        WebsiteResult<WebsiteStation> r;
        try { r = await _website.FetchStationAsync(url); }
        finally { _fetching = false; }
        if (!IsVisible) return;                                       // the window was closed meanwhile
        if (!_stations.Contains(station)) { UpdateWebsiteTexts(); return; }   // the station was removed meanwhile: nothing to ask
        string note;
        if (!r.Ok) note = r.Error == WebsiteError.NotLoggedIn ? Loc.T("FetchStationLogin") : WebsiteTexts.Error(r.Error, r.RetryAfter);
        else if (r.Value!.IsEmpty) note = Loc.T("FetchStationEmpty");
        else
        {
            if (ReferenceEquals(station, Shown)) StoreStation();      // typed meanwhile
            var changes = StationDefaults.Changes(station, r.Value);
            if (changes.Count == 0) note = Loc.T("FetchStationSame");
            else
            {
                var lines = string.Join("\n", changes.Select(c => Loc.T("FetchStationLine", Loc.T(c.Field), c.Now, c.Becomes)));
                var name = station.Label(Math.Max(0, _stations.IndexOf(station)));
                bool yes = await ConfirmWindow.Ask(this, Loc.T("FetchStationAskTitle"), Loc.T("FetchStationAsk", name, lines),
                                                   Loc.T("FetchStationYes"), Loc.T("Cancel"));
                if (yes)
                {
                    if (ReferenceEquals(station, Shown)) StoreStation();
                    StationDefaults.Apply(station, r.Value);
                    if (ReferenceEquals(station, Shown)) LoadStation(station);
                    RefreshStationList();
                }
                note = Loc.T(yes ? "FetchStationDone" : "FetchStationKept");
            }
        }
        if (ReferenceEquals(station, Shown)) _fetchNote = note;
        UpdateWebsiteTexts();
    }
}
