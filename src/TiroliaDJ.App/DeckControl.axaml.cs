using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using TiroliaDJ.Core;
using TiroliaDJ.Core.Audio;
using TiroliaDJ.Core.Library;

namespace TiroliaDJ.App;

public partial class DeckControl : UserControl
{
    private AudioEngine? _engine;
    private DeckPlayer? _deck;
    private string? _cueTipLanguage;    // language the Cue tooltip was last written in (it is set from code)
    private Track? _shownTrack;
    private bool _dragging;

    /// <summary>A track was dropped on this deck: (deck, track, came from the queue).</summary>
    public event Action<DeckPlayer, Track, bool>? TrackDropped;

    public DeckControl()
    {
        InitializeComponent();
        UiPrefs.I.PropertyChanged += (_, _) => ApplyTitleTip();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = TrackDrag.Current != null ? DragDropEffects.Copy : DragDropEffects.None;
        });
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (_deck != null && TrackDrag.Current is { } t)
                TrackDropped?.Invoke(_deck, t, TrackDrag.CurrentFromQueue);
        });
        PosSlider.AddHandler(PointerPressedEvent, (_, _) => _dragging = true, handledEventsToo: true);
        PosSlider.AddHandler(PointerReleasedEvent, (_, _) =>
        {
            if (_deck != null && _deck.Duration > 0) _deck.Seek(PosSlider.Value / 1000.0 * _deck.Duration);
            _dragging = false;
        }, handledEventsToo: true);
        VolSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == Slider.ValueProperty && _deck != null) _deck.Volume = (float)VolSlider.Value;
        };
        PlayBtn.Click += (_, _) =>
        {
            if (_deck == null || _engine == null) return;
            if (_deck.State == DeckState.Paused) _engine.UserResume(_deck); else _engine.PlayDeck(_deck);
        };
        PauseBtn.Click += (_, _) => { if (_deck != null) _engine?.UserPause(_deck); };
        StopBtn.Click += async (_, _) =>
        {
            if (_deck == null || _engine == null) return;
            if (RiskyActions.StopNeedsConfirm(_deck.State, IsLive?.Invoke() == true) && !await SureToTakeOffAir("AskStopDeck", "AskStopDeckYes")) return;
            _engine.UserStop(_deck);
        };
        EjectBtn.Click += async (_, _) =>
        {
            if (_deck == null || _engine == null) return;
            if (RiskyActions.EjectNeedsConfirm(_deck.State, IsLive?.Invoke() == true) && !await SureToTakeOffAir("AskEject", "AskEjectYes")) return;
            _engine.UserEject(_deck);
        };
        CueBtn.Click += async (_, _) =>
        {
            if (_engine == null || _deck?.Track == null) return;
            if (_engine.Cue.State == DeckState.Playing && _engine.Cue.Track == _deck.Track) { _engine.StopCue(); return; }
            try { await _engine.PreviewOnCueAsync(_deck.Track); }       // the file opens in the background (K5)
            catch (Exception ex) { Log.Warn("Preview failed", ex); }
        };
    }

    /// <summary>The loaded track's tags changed: redraw title and cover on the next refresh.</summary>
    public void Invalidate() => _shownTrack = null;

    private void ApplyTitleTip()
        => ToolTip.SetTip(TitleText, UiPrefs.I.HoverMode == HoverInfoMode.Off ? null : (object?)_shownTrack?.Display);

    /// <summary>
    /// The deck is on the air (H11): asks before stopping or ejecting it. False also when the song ended while the
    /// question was open and another one was loaded: that one was never meant.
    /// </summary>
    /// <summary>The stream is up right now; set by the main window. Without it, stop and eject do not ask at all.</summary>
    public Func<bool>? IsLive { get; set; }

    private async Task<bool> SureToTakeOffAir(string messageKey, string yesKey)
    {
        if (_deck == null || TopLevel.GetTopLevel(this) is not Window owner) return false;
        var track = _deck.Track;
        try
        {
            bool sure = await ConfirmWindow.Ask(owner, Loc.T("AskEjectTitle"), Loc.T(messageKey, track?.Display ?? "", _deck.Name),
                                                Loc.T(yesKey), Loc.T("AskEjectNo"));
            return sure && ReferenceEquals(_deck.Track, track);
        }
        catch (Exception ex) { Log.Error("A confirmation could not be shown", ex); return false; }
    }

    public void Bind(AudioEngine engine, DeckPlayer deck)
    {
        _engine = engine; _deck = deck;

    }

    private readonly VuMeter _vuL = new(), _vuR = new();
    private readonly System.Diagnostics.Stopwatch _sinceRefresh = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>A level meter in dB, coloured by zone (green, amber from -9 dB, red from -3 dB).</summary>
    internal static void Show(ProgressBar bar, VuMeter meter, float peak, double seconds)
    {
        meter.Update(peak, seconds);
        bar.Value = meter.Fraction;
        bar.Classes.Set("amber", meter.Zone == VuZone.Amber);
        bar.Classes.Set("red", meter.Zone == VuZone.Red);
    }

    /// <summary>The cover is shown 76 pixels wide; this leaves room for a screen at 300 % scaling.</summary>
    private const int CoverPixels = 256;

    /// <summary>Shows another cover (or none) and gives the memory of the previous picture back.</summary>
    private void ShowCover(Bitmap? image)
    {
        var old = Cover.Source as Bitmap;
        Cover.Source = image;
        if (!ReferenceEquals(old, image)) old?.Dispose();
    }

    /// <summary>Called by the main window's UI timer.</summary>
    public void Refresh()
    {
        var d = _deck; if (d == null) return;
        if (!ReferenceEquals(d.Track, _shownTrack))
        {
            _shownTrack = d.Track;
            TitleText.Text = d.Track?.Display ?? Loc.T("Empty");
            ApplyTitleTip();
            TotText.Text = TimeFormat.Mmss(d.Duration);
            ShowCover(null);
            var path = d.Track?.Path;
            if (path != null)
                Task.Run(() => TagReader.ReadCover(path)).ContinueWith(t =>
                {
                    if (!t.IsCompletedSuccessfully || t.Result is not { Length: > 0 } bytes) return;
                    // Decoded small and off the window's thread (review 25 nov, 2.7): a cover of 3000 x 3000 pixels took
                    // some 36 MB per deck at full size, and the picture of the previous song was never given back.
                    Bitmap small;
                    try { using var ms = new MemoryStream(bytes); small = Bitmap.DecodeToWidth(ms, CoverPixels); }
                    catch (Exception) { return; }
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (d.Track?.Path != path || !ReferenceEquals(d, _deck)) { small.Dispose(); return; }
                        ShowCover(small);
                    });
                });
        }
        if (d.Track == null) TitleText.Text = Loc.T("Empty");
        CurText.Text = TimeFormat.Mmss(d.Position);
        double remaining = d.Remaining;
        RemText.Text = "-" + TimeFormat.Mmss(remaining);
        bool playing = d.State == DeckState.Playing;
        bool ending = playing && d.Duration > 0;
        RemBox.Classes.Set("soon", ending && remaining < 20 && remaining >= 10);
        RemBox.Classes.Set("end", ending && remaining < 10);
        if (!_dragging && d.Duration > 0) PosSlider.Value = d.Position / d.Duration * 1000.0;
        var (l, r) = d.Peak;
        double dt = _sinceRefresh.Elapsed.TotalSeconds; _sinceRefresh.Restart();
        Show(VuL, _vuL, l, dt); Show(VuR, _vuR, r, dt);
        PlayBtn.Background = SkinManager.Brush(playing ? "PlayBrush" : "ButtonBrush");
        PlayBtn.Foreground = SkinManager.Brush(playing ? "OnPlayBrush" : "PlayBrush");
        var cue = _engine?.Cue;
        CueBtn.Classes.Set("on", cue != null && cue.State == DeckState.Playing && d.Track != null && ReferenceEquals(cue.Track, d.Track));
        bool cueOff = _engine?.CueOff == true;                   // "no headphones" chosen: previewing is off
        if (CueBtn.IsEnabled == cueOff || _cueTipLanguage != Loc.I.Language)
        {
            CueBtn.IsEnabled = !cueOff;
            // set from code (the XAML binding is overridden from here on), so a language change must re-set it too
            ToolTip.SetTip(CueBtn, cueOff ? Loc.T("CueOffHint") : Loc.T("CueTip"));
            _cueTipLanguage = Loc.I.Language;
        }
    }
}
