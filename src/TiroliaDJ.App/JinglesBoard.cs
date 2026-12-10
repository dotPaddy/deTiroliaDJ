using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TiroliaDJ.Core;
using TiroliaDJ.Core.Audio;
using TiroliaDJ.Core.Jingles;
using TiroliaDJ.Core.Library;
using Track = TiroliaDJ.Core.Track;

namespace TiroliaDJ.App;

/// <summary>
/// The jingle board (SAM calls it "Sound FX"): sets as tabs, a grid of buttons, the jingle volume, "music softer" and
/// the button to put it in a window of its own. It lives in ONE place at a time - the panel "Jingles" in the main
/// window, or the window <see cref="JinglesWindow"/> - and is moved between them as a whole. Everything a DJ does here
/// changes <see cref="AppSettings.Jingles"/> and is saved at once (the volume a moment after the slider stops).
/// <para>
/// A click plays the button's jingle at once; a second click on the playing button fades it out. A song from the
/// library (or the queue or the history) dropped on a button goes on it; dropping several fills the next empty buttons
/// too. The right-click menu: choose a jingle, change the text, a symbol, a colour, preview it, clear the button.
/// Ctrl+1 .. Ctrl+9 play the first nine buttons (<see cref="PlayShortcut"/>; the windows pass the keys on).
/// </para>
/// </summary>
public sealed class JinglesBoard : UserControl
{
    private readonly AudioEngine _engine;
    private readonly JingleSettings _s;
    private readonly LibraryDb _db;
    private readonly Action _save;
    private readonly Func<bool> _canPreview;
    // the set tabs wrap onto a second row when there are many: every set and the "+" stay in sight
    private readonly WrapPanel _sets = new() { ItemSpacing = 3, LineSpacing = 3, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _addSet = new() { Name = "JingleSetAdd", Padding = new Thickness(8, 0), MinHeight = 0, Height = 28, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _pop = new() { Name = "JinglePopBtn", Height = 28, MinHeight = 0, Padding = new Thickness(8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _popText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly UniformGrid _grid = new() { Margin = new Thickness(3, 2) };
    private readonly TextBlock _volumeLabel = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Slider _volume = new() { Name = "JingleVolume", Minimum = 0, Maximum = 1, Width = 100, VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _duck = new() { Name = "JingleDuckBox", VerticalAlignment = VerticalAlignment.Center, MinHeight = 0 };
    private readonly Button _gridBtn = new() { Name = "JingleGridBtn", MinHeight = 0, Height = 28, Padding = new Thickness(10, 0), VerticalAlignment = VerticalAlignment.Center };
    // while a jingle plays: stop it from here too (its button may be in another set, or out of sight). Its place is kept
    // when nothing plays (invisible and greyed out), so the buttons never jump when a jingle starts
    private readonly Button _stop = new() { Name = "JingleStopBtn", MinHeight = 0, Height = 28, Padding = new Thickness(10, 0), VerticalAlignment = VerticalAlignment.Center, IsEnabled = false, Opacity = 0 };
    private readonly Avalonia.Controls.Shapes.Path _volumeIcon = new() { Width = 14, Height = 14, Stretch = Stretch.None, StrokeThickness = 1.4, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round, VerticalAlignment = VerticalAlignment.Center };
    private readonly List<JingleButtonView> _buttons = new();
    private readonly Dictionary<string, Track> _tracks = new(JingleCache.PathComparer);
    private readonly DispatcherTimer _saveSoon = new() { Interval = TimeSpan.FromMilliseconds(800) };
    private int _playingSet = -1, _playingIndex = -1;           // the button the jingle on air was started from
    private int _markedSet = -1;                                // the set whose tab carries the "plays" note
    // more sets than fit on two rows of tabs: a drop-down list of the sets instead (the buttons keep their room)
    private readonly ComboBox _setBox = new() { Name = "JingleSetBox", MinHeight = 0, Height = 28, FontSize = 13, MinWidth = 150, MaxWidth = 260, VerticalAlignment = VerticalAlignment.Center };
    private bool _compactSets;
    internal const int MaxTabRows = 2;
    private bool _inWindow, _syncing, _detached;
    private int _resolveVersion;

    /// <summary>The DJ asked to put the board in a window of its own (pressed in the panel).</summary>
    public event Action? PopOutRequested;
    /// <summary>The DJ asked to put the board back in the main window (pressed in the window).</summary>
    public event Action? PopInRequested;

    /// <param name="canPreview">A headphones device is set (the default "Geen" means no previewing at all).</param>
    internal JinglesBoard(AudioEngine engine, JingleSettings settings, LibraryDb db, Action save, Func<bool>? canPreview = null)
    {
        _engine = engine; _s = settings; _db = db; _save = save;
        _canPreview = canPreview ?? (() => !engine.CueOff);
        Name = "JinglesBoard";

        _addSet.Content = new Avalonia.Controls.Shapes.Path { Classes = { "line" }, Data = Res("IconPlus") };
        _addSet.Click += (_, _) => AddSet();
        _setBox.SelectionChanged += (_, _) => { if (!_syncing && _setBox.SelectedIndex >= 0) SelectSet(_setBox.SelectedIndex); };
        _setBox.ContextMenu = SetMenu(() => _s.ActiveSet);
        _sets.SizeChanged += (_, e) =>
        {
            if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < 0.5) return;
            Dispatcher.UIThread.Post(() => { if (!_detached && NeedsCompactSets() != _compactSets) BuildSetTabs(); });
        };
        _pop.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new Avalonia.Controls.Shapes.Path { Classes = { "line" }, VerticalAlignment = VerticalAlignment.Center }, _popText } };
        _pop.Click += (_, _) => { if (_inWindow) PopInRequested?.Invoke(); else PopOutRequested?.Invoke(); };
        _stop.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { new Avalonia.Controls.Shapes.Path { Data = Res("IconStop"), Width = 12, Height = 12, Stretch = Stretch.Uniform, Classes = { "icon" }, VerticalAlignment = VerticalAlignment.Center }, new TextBlock { VerticalAlignment = VerticalAlignment.Center } },
        };
        _stop.Click += (_, _) => StopJingle();
        _volumeIcon.Data = Res("IconVolume");
        _volume.ValueChanged += (_, _) =>
        {
            if (_syncing) return;
            _s.Volume = Math.Round(_volume.Value, 3);
            _engine.Jingles.Volume = (float)_s.Volume;
            _saveSoon.Stop(); _saveSoon.Start();                  // saved once the slider stops moving
        };
        _duck.IsCheckedChanged += (_, _) =>
        {
            if (_syncing) return;
            _s.DuckMusic = _duck.IsChecked == true;
            _engine.Jingles.SetDucking(_s.DuckMusic, _s.DuckDb);
            _save();
        };
        _gridBtn.Click += async (_, _) => await ChangeGrid();
        _saveSoon.Tick += (_, _) => { _saveSoon.Stop(); _save(); };

        var top = new DockPanel { Margin = new Thickness(6, 5, 6, 0) };
        DockPanel.SetDock(_pop, Dock.Right);
        _pop.Margin = new Thickness(8, 0, 0, 0);
        _pop.VerticalAlignment = VerticalAlignment.Top;
        top.Children.Add(_pop);
        top.Children.Add(_sets);
        DockPanel.SetDock(top, Dock.Top);

        var bottom = new WrapPanel { Margin = new Thickness(8, 0, 8, 6), ItemSpacing = 12, LineSpacing = 4 };
        bottom.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _volumeIcon, _volumeLabel, _volume } });
        bottom.Children.Add(_stop);                                               // (next to the volume: in the row that has room)
        bottom.Children.Add(_duck);
        bottom.Children.Add(_gridBtn);
        DockPanel.SetDock(bottom, Dock.Bottom);

        Content = new DockPanel { Children = { top, bottom, _grid } };

        _engine.Jingles.Volume = (float)_s.Volume;
        _engine.Jingles.SetDucking(_s.DuckMusic, _s.DuckDb);
        _engine.Jingles.Cache.Changed += OnFilesChanged;
        Loc.I.LanguageChanged += OnLanguageChanged;
        SkinManager.Changed += OnSkinChanged;
        UiPrefs.I.PropertyChanged += OnHoverModeChanged;
        Rebuild();
    }

    private static Geometry? Res(string key) =>
        Application.Current is { } app && app.TryGetResource(key, null, out var g) ? g as Geometry : null;

    /// <summary>Stops following the app's events (the main window closes).</summary>
    internal void Detach()
    {
        if (_detached) return;
        _detached = true;
        _saveSoon.Stop();
        _engine.Jingles.Cache.Changed -= OnFilesChanged;
        Loc.I.LanguageChanged -= OnLanguageChanged;
        SkinManager.Changed -= OnSkinChanged;
        UiPrefs.I.PropertyChanged -= OnHoverModeChanged;
    }

    /// <summary>A volume change that was not saved yet is saved now (the app closes).</summary>
    internal void SaveNow() { if (_saveSoon.IsEnabled) { _saveSoon.Stop(); _save(); } }

    /// <summary>In the window the round button puts the board back; in the panel it puts it in a window.</summary>
    public bool InWindow
    {
        get => _inWindow;
        set { _inWindow = value; UpdateTexts(); }
    }

    internal IReadOnlyList<JingleButtonView> Buttons => _buttons;

    // ------------------------------------------------------------------ building

    /// <summary>Sets, grid and texts from the settings (after a change of set, size or language).</summary>
    private void Rebuild()
    {
        _s.Repair();
        BuildSetTabs();
        if (_grid.Rows != _s.Rows || _grid.Columns != _s.Columns || _buttons.Count != _s.Size)
        {
            _grid.Children.Clear();
            _buttons.Clear();
            _grid.Rows = _s.Rows; _grid.Columns = _s.Columns;
            for (int i = 0; i < _s.Size; i++)
            {
                var b = new JingleButtonView(i);
                b.Clicked += v => OnClick(v.Index);
                b.TextCutChanged += v => ToolTip.SetTip(v, TipFor(v));
                b.ContextMenu = ButtonMenu(b);
                DragDrop.SetAllowDrop(b, true);
                b.AddHandler(DragDrop.DragOverEvent, (_, e) => { e.DragEffects = TrackDrag.Current != null ? DragDropEffects.Copy : DragDropEffects.None; b.DropTarget = TrackDrag.Current != null; });
                b.AddHandler(DragDrop.DragLeaveEvent, (_, _) => b.DropTarget = false);
                b.AddHandler(DragDrop.DropEvent, (_, _) => { b.DropTarget = false; OnDrop(b.Index); });
                _buttons.Add(b);
                _grid.Children.Add(b);
            }
        }
        _syncing = true;
        try { _volume.Value = _s.Volume; _duck.IsChecked = _s.DuckMusic; }
        finally { _syncing = false; }
        UpdateTexts();
        foreach (var b in _buttons) b.Show(LookOf(b.Index), force: true);
        UpdateTips();
        WantClips();
        ResolveTracks();
    }

    /// <summary>
    /// The sets: as tabs while they fit on <see cref="MaxTabRows"/> rows (the "+" last), otherwise as a drop-down list
    /// with the "+" next to it, so a DJ with many sets per programme keeps buttons of a usable size. The set a jingle on
    /// air came from carries a note.
    /// </summary>
    private void BuildSetTabs()
    {
        _sets.Children.Clear();
        _compactSets = NeedsCompactSets();
        if (_compactSets)
        {
            _syncing = true;
            try
            {
                _setBox.ItemsSource = _s.Sets.Select((set, i) => (i == _markedSet ? "♪ " : "") + SetName(set)).ToList();
                _setBox.SelectedIndex = _s.ActiveSet;
            }
            finally { _syncing = false; }
            ToolTip.SetTip(_setBox, Loc.T("JingleSetBoxHint"));
            _sets.Children.Add(_setBox);
            _sets.Children.Add(_addSet);
            return;
        }
        for (int i = 0; i < _s.Sets.Count; i++)
        {
            int index = i;
            bool active = i == _s.ActiveSet;
            var name = new TextBlock { Text = SetName(_s.Sets[i]), FontWeight = active ? FontWeight.Bold : FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center };
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            if (i == _markedSet)                                                  // a jingle of this set is playing
                content.Children.Add(new Avalonia.Controls.Shapes.Path
                {
                    Name = "JingleSetPlaying", Data = Res("JingleIcon-note"), Width = 12, Height = 12, Stretch = Stretch.Uniform,
                    Fill = SkinManager.Brush(active ? "OnAccentBrush" : "AccentBrush"), VerticalAlignment = VerticalAlignment.Center,
                });
            content.Children.Add(name);
            var tab = new Button
            {
                Name = $"JingleSet{i + 1}", MinHeight = 0, Height = 28, Padding = new Thickness(TabPadding, 0), FontSize = TabFont,
                VerticalAlignment = VerticalAlignment.Center, Content = content,
            };
            if (active) tab.Classes.Add("primary");
            ToolTip.SetTip(tab, Loc.T("JingleSetHint"));
            tab.Click += (_, _) => SelectSet(index);
            tab.DoubleTapped += async (_, _) => await RenameSet(index);
            tab.ContextMenu = SetMenu(() => index);
            _sets.Children.Add(tab);
        }
        _sets.Children.Add(_addSet);                                              // always last, on the last row
    }

    private const double TabFont = 13, TabPadding = 10;

    /// <summary>The right-click menu of a set: rename it, remove it.</summary>
    private ContextMenu SetMenu(Func<int> which)
    {
        var menu = new ContextMenu();
        menu.Opening += (_, _) =>
        {
            int index = which();
            var rename = new MenuItem { Header = Loc.T("JingleSetRename") };
            rename.Click += async (_, _) => await RenameSet(index);
            var remove = new MenuItem { Header = Loc.T("JingleSetRemove"), IsEnabled = _s.Sets.Count > 1 };
            remove.Click += async (_, _) => await RemoveSet(index);
            menu.ItemsSource = new[] { rename, remove };
        };
        return menu;
    }

    /// <summary>
    /// The tabs would need more than <see cref="MaxTabRows"/> rows in the width there is: worked out from the width of
    /// their names, as the tabs lay them out (unknown width: tabs).
    /// </summary>
    private bool NeedsCompactSets()
    {
        double width = _sets.Bounds.Width;
        if (width <= 0) return false;
        var normal = new Typeface(FontFamily, FontStyle.Normal, FontWeight.Normal);
        var bold = new Typeface(FontFamily, FontStyle.Normal, FontWeight.Bold);
        const double spacing = 3, frame = 2 * TabPadding + 4, note = 17, plus = 34;
        int rows = 1;
        double x = 0;
        void Place(double w)
        {
            if (x > 0 && x + spacing + w > width) { rows++; x = 0; }
            x += (x > 0 ? spacing : 0) + w;
        }
        for (int i = 0; i < _s.Sets.Count; i++)
        {
            var face = i == _s.ActiveSet ? bold : normal;
            Place(new Avalonia.Media.TextFormatting.TextLayout(SetName(_s.Sets[i]), face, TabFont, null).WidthIncludingTrailingWhitespace + frame + (i == _markedSet ? note : 0));
        }
        Place(plus);
        return rows > MaxTabRows;
    }

    /// <summary>Automatic names ("2") read "Set 2"; the DJ's own names are shown as typed.</summary>
    internal static string SetName(JingleSet set) =>
        set.Name.Length > 0 && set.Name.All(char.IsDigit) ? Loc.T("JingleSetDefault", set.Name) : set.Name;

    private void UpdateTexts()
    {
        ToolTip.SetTip(_addSet, Loc.T("JingleSetAdd"));
        if (_pop.Content is StackPanel { Children: [Avalonia.Controls.Shapes.Path p, ..] }) p.Data = Res(_inWindow ? "IconPopIn" : "IconPopOut");
        _popText.Text = Loc.T(_inWindow ? "JinglePopInShort" : "JinglePopOutShort");
        ToolTip.SetTip(_pop, Loc.T(_inWindow ? "JinglePopIn" : "JinglePopOut"));
        _volumeLabel.Text = Loc.T("JingleVolumeLabel");
        ToolTip.SetTip(_volume, Loc.T("JingleVolumeTip"));
        _duck.Content = Loc.T("JingleDuck");
        ToolTip.SetTip(_duck, Loc.T("JingleDuckTip"));
        _gridBtn.Content = Loc.T("JingleGridBtn");
        ToolTip.SetTip(_gridBtn, Loc.T("JingleGridTip"));
        if (_stop.Content is StackPanel { Children: [_, TextBlock stopText] }) stopText.Text = Loc.T("JingleStop");
        ToolTip.SetTip(_stop, Loc.T("JingleStopTip"));
        _volumeIcon.Stroke = SkinManager.Brush("MutedBrush");
        _volumeIcon.Fill = SkinManager.Brush("MutedBrush");
    }

    private void OnLanguageChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_detached) return;
        BuildSetTabs();
        UpdateTexts();
        foreach (var b in _buttons) b.Show(LookOf(b.Index), force: true);     // the hint on empty buttons
        UpdateTips();
    });

    private void OnSkinChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_detached) return;
        BuildSetTabs();                                                          // (the note on the tab of the set that plays)
        UpdateTexts();
        foreach (var b in _buttons) b.Repaint();
    });

    private void OnHoverModeChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Dispatcher.UIThread.Post(() => { if (!_detached) UpdateTips(); });

    /// <summary>A button's file was read, found missing, or came back: its colour and tip follow (raised on the cache's thread).</summary>
    private void OnFilesChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_detached) return;
        Refresh();
        UpdateTips();
    });

    // ------------------------------------------------------------------ what each button shows

    private JingleSet Set => _s.Active;
    private JingleButton? ButtonAt(int index) => Set.Peek(index);

    /// <summary>
    /// Tags were edited (F2): the buttons of those songs show the new text at once, not after a restart (review 25 nov,
    /// 2.4). The board keeps its own copies of the songs.
    /// </summary>
    internal void TagsEdited(Func<Track, bool> edited, TagEdit edit)
    {
        if (_detached) return;
        foreach (var t in _tracks.Values) if (edited(t)) edit.ApplyTo(t);
        foreach (var b in _buttons) b.Show(LookOf(b.Index));
        UpdateTips();
    }

    private Track TrackFor(string path)
    {
        if (_tracks.TryGetValue(path, out var t)) return t;
        t = new Track { Path = path };                            // not looked up in the library yet: the file name stands in
        _tracks[path] = t;
        return t;
    }

    private JingleButtonLook LookOf(int index) => LookOf(index, _engine.Jingles.Now);

    private JingleButtonLook LookOf(int index, JingleNow now)
    {
        var b = ButtonAt(index);
        if (b == null || b.IsEmpty) return new JingleButtonLook(JingleButtonKind.Empty, Loc.T("JingleEmptyHint"), "", "", 0, "");
        var track = TrackFor(b.Path);
        string text = b.Label.Length > 0 ? b.Label : track.TitleShown;
        bool mine = _playingSet == _s.ActiveSet && _playingIndex == index;
        if (mine && now.Playing is { } on && JingleCache.PathComparer.Equals(on.Path, b.Path))
        {
            double progress = now.Duration > 0 ? now.Position / now.Duration : 0;
            return new JingleButtonLook(JingleButtonKind.Playing, text, b.Icon, b.Color, Math.Round(progress, 3), "-" + TimeFormat.Mmss(Math.Ceiling(now.Remaining)));
        }
        // a missing file stays grey also while a click tries it once more in the background (it plays if it is back)
        var state = _engine.Jingles.Cache.StateOf(b.Path);
        if (state is JingleFileState.Missing or JingleFileState.Unreadable) return new JingleButtonLook(JingleButtonKind.Missing, text, b.Icon, b.Color, 0, "");
        if (mine && now.Opening is { } opening && JingleCache.PathComparer.Equals(opening.Path, b.Path))
            return new JingleButtonLook(JingleButtonKind.Opening, text, b.Icon, b.Color, 0, "…");
        return new JingleButtonLook(JingleButtonKind.Ready, text, b.Icon, b.Color, 0, "");
    }

    /// <summary>
    /// The tips: the song as the library shows it (following the hover setting), or why a button is grey or empty. A
    /// button too small for its whole text has the text on top of the tip.
    /// </summary>
    private void UpdateTips()
    {
        foreach (var v in _buttons) ToolTip.SetTip(v, TipFor(v));
    }

    private object? TipFor(JingleButtonView v)
    {
        var b = ButtonAt(v.Index);
        if (b == null || b.IsEmpty) return Loc.T("JingleEmptyTip");
        object? tip = _engine.Jingles.Cache.StateOf(b.Path) switch
        {
            JingleFileState.Missing => Loc.T("JingleMissingTip", b.Path),
            JingleFileState.Unreadable => Loc.T("JingleUnreadableTip", b.Path),
            _ => TrackTipConverter.Instance.Convert(new object?[] { TrackFor(b.Path), UiPrefs.I.HoverMode }, typeof(object), "Display", System.Globalization.CultureInfo.CurrentCulture),
        };
        if (!v.TextCut || v.Text.Length == 0) return tip;
        return tip switch
        {
            null => v.Text,
            string s => v.Text + '\n' + s,
            Control c => new StackPanel { Spacing = 6, Children = { new TextBlock { Text = v.Text, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap, MaxWidth = 360 }, c } },
            _ => v.Text,
        };
    }

    /// <summary>
    /// A dozen times a second: progress and remaining time of the playing button; the others only when they change. While
    /// a jingle plays, "Stop jingle" shows, and the tab of its set has a note - also when another set is shown.
    /// </summary>
    internal void Refresh()
    {
        if (_detached) return;
        var now = _engine.Jingles.Now;
        bool on = now.Playing != null || now.Opening != null;
        if (!on) { _playingSet = -1; _playingIndex = -1; }
        foreach (var b in _buttons) b.Show(LookOf(b.Index, now));             // one look at the player for the whole board
        _stop.IsEnabled = on;
        _stop.Opacity = on ? 1 : 0;
        int marked = on ? _playingSet : -1;
        if (marked != _markedSet) { _markedSet = marked; BuildSetTabs(); }
    }

    /// <summary>"Stop jingle": the jingle on air fades out, as the second click on its button does.</summary>
    private void StopJingle()
    {
        _engine.Jingles.Stop();
        _playingSet = _playingIndex = -1;
        Refresh();
    }

    // ------------------------------------------------------------------ playing

    private void OnClick(int index)
    {
        var b = ButtonAt(index);
        if (b == null || b.IsEmpty) { _ = ChooseJingle(index); return; }        // an empty button: choose what goes on it
        var track = TrackFor(b.Path);
        var now = _engine.Jingles.Now;
        bool mine = _playingSet == _s.ActiveSet && _playingIndex == index;
        bool on = mine && (now.Playing is { } p && JingleCache.PathComparer.Equals(p.Path, b.Path) ||
                           now.Opening is { } o && JingleCache.PathComparer.Equals(o.Path, b.Path));
        if (on)
        {
            _engine.Jingles.Stop();                                              // the second click: it fades out
            _playingSet = _playingIndex = -1;
        }
        else
        {
            _playingSet = _s.ActiveSet; _playingIndex = index;
            _engine.Jingles.Play(track);
        }
        Refresh();
    }

    /// <summary>Ctrl+1 .. Ctrl+9: the first nine buttons of the set that is shown (as a click: a second press fades it out).</summary>
    internal void PlayShortcut(int index)
    {
        if (index < 0 || index >= _buttons.Count) return;
        var b = ButtonAt(index);
        if (b == null || b.IsEmpty) return;                                      // a key never opens a dialog
        OnClick(index);
    }

    // ------------------------------------------------------------------ putting jingles on buttons

    /// <summary>
    /// Songs dropped on a button: the first goes on it, more songs go on the next EMPTY buttons (never over another
    /// jingle). A button that already has a jingle asks first, in plain words: every drag from the library to the queue
    /// passes over the board, and a song let go a moment too early must not silently replace a jingle.
    /// </summary>
    private void OnDrop(int index)
    {
        if (TrackDrag.CurrentTracks is not { Count: > 0 } dropped) return;
        var tracks = dropped.ToList();                                            // (the drag is over once the question is up)
        if (ButtonAt(index) is { IsEmpty: false } there)
        {
            if (JingleCache.PathComparer.Equals(there.Path, tracks[0].Path) && tracks.Count == 1) return;   // the same jingle again: nothing changes
            int set = _s.ActiveSet;
            string was = there.Label.Length > 0 ? there.Label : TrackFor(there.Path).TitleShown;
            // asked once the drop is over (a window in the middle of the system's drag-and-drop is asking for trouble)
            Dispatcher.UIThread.Post(async () =>
            {
                if (Owner() is not { } owner || _detached) return;
                bool yes;
                try
                {
                    yes = await ConfirmWindow.Ask(owner, Loc.T("JingleReplaceTitle"), Loc.T("JingleReplaceAsk", was, tracks[0].TitleShown),
                                                  Loc.T("JingleReplaceYes"), Loc.T("JingleKeep"));
                }
                catch (Exception ex) { Log.Warn("Jingle board: the question could not be shown: " + ex.Message); return; }
                if (!yes || _detached || set != _s.ActiveSet) return;
                PutOn(index, tracks);
            });
            return;
        }
        PutOn(index, tracks);
    }

    private void PutOn(int index, List<Track> tracks)
    {
        int at = index;
        foreach (var t in tracks)
        {
            if (at >= _s.Size) break;
            Assign(at, t);
            // more songs at once: the next EMPTY buttons, never over another jingle
            do at++; while (at < _s.Size && ButtonAt(at) is { IsEmpty: false });
        }
        AfterAssign();
    }

    private void Assign(int index, Track t)
    {
        Set.At(index).Assign(t.Path);
        _tracks[t.Path] = t;                                                     // the library's own copy: tags, loudness
        if (_playingSet == _s.ActiveSet && _playingIndex == index) _playingIndex = -1;
    }

    private void AfterAssign()
    {
        _save();
        foreach (var b in _buttons) b.Show(LookOf(b.Index));
        UpdateTips();
        WantClips();
        ResolveTracks();
    }

    private async Task ChooseJingle(int index)
    {
        if (Owner() is not { } owner) return;
        var t = await JinglePickerWindow.Pick(owner, _db);
        if (t == null || _detached) return;
        Assign(index, t);
        AfterAssign();
    }

    private Window? Owner() => TopLevel.GetTopLevel(this) as Window;

    /// <summary>The clips of the set that is shown go into memory (button order = priority); the rest is let go.</summary>
    private void WantClips()
    {
        var paths = new List<string>();
        for (int i = 0; i < _s.Size; i++) if (ButtonAt(i) is { IsEmpty: false } b) paths.Add(b.Path);
        _engine.Jingles.Cache.Want(paths);
    }

    /// <summary>
    /// Looks the buttons' files up in the library (in the background): their tags for the text and the tip, their
    /// loudness for the levelling. A jingle that was never measured is measured now, well before its first click.
    /// </summary>
    private async void ResolveTracks()
    {
        var paths = Set.Buttons.Where(b => !b.IsEmpty).Select(b => b.Path).Where(p => !_tracks.TryGetValue(p, out var t) || t.Id == 0).Distinct(JingleCache.PathComparer).ToList();
        if (paths.Count == 0) return;
        int version = ++_resolveVersion;
        Dictionary<string, Track> found;
        try { found = await Task.Run(() => _db.TracksByPath(paths)); }
        catch (Exception ex) { Log.Warn("Jingle board: looking the songs up failed: " + ex.Message); return; }
        if (_detached || version != _resolveVersion) return;
        foreach (var (path, t) in found) _tracks[path] = t;
        if (_engine.Leveling != LevelingMode.Off && _engine.Normalizer is { } n)
            foreach (var t in found.Values) if (t.Lufs == null) n.Request(t, _ => { });
        foreach (var b in _buttons) b.Show(LookOf(b.Index));
        UpdateTips();
    }

    // ------------------------------------------------------------------ the right-click menu of a button

    private ContextMenu ButtonMenu(JingleButtonView view)
    {
        var menu = new ContextMenu();
        menu.Opening += (_, _) =>
        {
            int index = view.Index;
            var b = ButtonAt(index);
            bool has = b is { IsEmpty: false };
            var choose = new MenuItem { Header = Loc.T("JingleChoose") };
            choose.Click += async (_, _) => await ChooseJingle(index);
            var text = new MenuItem { Header = Loc.T("JingleEditText"), IsEnabled = has };
            text.Click += async (_, _) => await EditText(index);
            var symbol = new MenuItem { Header = Loc.T("JingleChooseSymbol"), IsEnabled = has };
            symbol.Click += async (_, _) => await ChooseSymbol(index);
            var color = new MenuItem { Header = Loc.T("JingleColor"), IsEnabled = has };
            var colors = new List<MenuItem>();
            foreach (var id in new[] { "" }.Concat(JingleLooks.Colors))
            {
                var c = new MenuItem
                {
                    Header = Loc.T(id.Length == 0 ? "JingleColorNone" : "JingleColor_" + id),
                    Icon = new Border
                    {
                        Width = 14, Height = 14, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1),
                        BorderBrush = SkinManager.Brush("FrameBrush"), Background = JingleLook.Background(id) ?? SkinManager.Brush("ButtonBrush"),
                    },
                    ToggleType = MenuItemToggleType.Radio, IsChecked = has && b!.Color == id,
                };
                c.Click += (_, _) => SetColor(index, id);
                colors.Add(c);
            }
            color.ItemsSource = colors;
            bool previewing = has && _engine.Cue.State == DeckState.Playing && _engine.Cue.Track is { } cue && JingleCache.PathComparer.Equals(cue.Path, b!.Path);
            var preview = new MenuItem { Header = Loc.T(previewing ? "PreviewStop" : "JinglePreview"), IsEnabled = has && _canPreview() };
            if (!_canPreview()) ToolTip.SetTip(preview, Loc.T("CueOffHint"));
            ToolTip.SetShowOnDisabled(preview, true);
            preview.Click += async (_, _) => await Preview(index);
            var clear = new MenuItem { Header = Loc.T("JingleClear"), IsEnabled = has };
            clear.Click += async (_, _) => await Clear(index);
            menu.ItemsSource = new Control[] { choose, text, symbol, color, preview, new Separator(), clear };
        };
        return menu;
    }

    private async Task EditText(int index)
    {
        if (Owner() is not { } owner || ButtonAt(index) is not { IsEmpty: false } b) return;
        var shown = b.Label.Length > 0 ? b.Label : TrackFor(b.Path).TitleShown;
        var typed = await PromptWindow.Ask(owner, Loc.T("JingleTextTitle"), shown, JingleSettings.MaxLabel);
        if (typed == null || _detached || ButtonAt(index) is not { IsEmpty: false } still) return;   // cancelled
        var label = JingleSettings.CleanName(typed, JingleSettings.MaxLabel) ?? "";
        still.Label = label == TrackFor(still.Path).TitleShown ? "" : label;   // the title itself is not a label of its own
        _save();
        _buttons[index].Show(LookOf(index));
    }

    private async Task ChooseSymbol(int index)
    {
        if (Owner() is not { } owner || ButtonAt(index) is not { IsEmpty: false } b) return;
        var icon = await JingleSymbolWindow.Ask(owner, b.Icon);
        if (icon == null || _detached || ButtonAt(index) is not { IsEmpty: false } still) return;
        still.Icon = icon;
        _save();
        _buttons[index].Show(LookOf(index));
    }

    private void SetColor(int index, string color)
    {
        if (ButtonAt(index) is not { IsEmpty: false } b) return;
        b.Color = color;
        _save();
        _buttons[index].Show(LookOf(index));
    }

    private async Task Preview(int index)
    {
        if (ButtonAt(index) is not { IsEmpty: false } b || !_canPreview()) return;
        var t = TrackFor(b.Path);
        if (_engine.Cue.State == DeckState.Playing && _engine.Cue.Track is { } cue && JingleCache.PathComparer.Equals(cue.Path, b.Path)) { _engine.StopCue(); return; }
        try { await _engine.PreviewOnCueAsync(t); }                             // opened in the background, never on air
        catch (Exception ex) { Log.Warn("Jingle preview failed: " + ex.Message); }
    }

    private async Task Clear(int index)
    {
        if (Owner() is not { } owner || ButtonAt(index) is not { IsEmpty: false } b) return;
        var name = b.Label.Length > 0 ? b.Label : TrackFor(b.Path).TitleShown;
        bool yes;
        try { yes = await ConfirmWindow.Ask(owner, Loc.T("JingleClearTitle"), Loc.T("JingleClearAsk", name), Loc.T("JingleClearYes"), Loc.T("JingleKeep")); }
        catch (Exception ex) { Log.Warn("Jingle board: the question could not be shown: " + ex.Message); return; }
        if (!yes || _detached || ButtonAt(index) is not { } still) return;
        still.Clear();
        if (_playingSet == _s.ActiveSet && _playingIndex == index) _playingIndex = -1;
        AfterAssign();
    }

    // ------------------------------------------------------------------ sets and size

    private void SelectSet(int index)
    {
        if (index < 0 || index >= _s.Sets.Count || index == _s.ActiveSet) return;
        _s.ActiveSet = index;
        _save();
        Rebuild();
    }

    private void AddSet()
    {
        if (_s.Sets.Count >= JingleSettings.MaxSets)
        {
            ToolTip.SetTip(_addSet, Loc.T("JingleSetLimit", JingleSettings.MaxSets));
            ToolTip.SetIsOpen(_addSet, true);
            return;
        }
        _s.Sets.Add(new JingleSet { Name = _s.NextSetName() });
        _s.ActiveSet = _s.Sets.Count - 1;
        _save();
        Rebuild();
    }

    private async Task RenameSet(int index)
    {
        if (Owner() is not { } owner || index < 0 || index >= _s.Sets.Count) return;
        var typed = await PromptWindow.Ask(owner, Loc.T("JingleSetNameTitle"), SetName(_s.Sets[index]), JingleSettings.MaxSetName);
        var name = JingleSettings.CleanName(typed, JingleSettings.MaxSetName);
        if (name == null || _detached || index >= _s.Sets.Count) return;
        _s.Sets[index].Name = name;
        _save();
        BuildSetTabs();
    }

    private async Task RemoveSet(int index)
    {
        if (Owner() is not { } owner || index < 0 || index >= _s.Sets.Count || _s.Sets.Count <= 1) return;
        var set = _s.Sets[index];
        if (set.HasJingles)
        {
            bool yes;
            try
            {
                int count = set.Buttons.Count(b => !b.IsEmpty);
                yes = await ConfirmWindow.Ask(owner, Loc.T("JingleSetRemoveTitle"),
                    count == 1 ? Loc.T("JingleSetRemoveAskOne", SetName(set)) : Loc.T("JingleSetRemoveAsk", SetName(set), count),
                    Loc.T("JingleSetRemoveYes"), Loc.T("JingleKeep"));
            }
            catch (Exception ex) { Log.Warn("Jingle board: the question could not be shown: " + ex.Message); return; }
            if (!yes || _detached || !_s.Sets.Contains(set)) return;
            index = _s.Sets.IndexOf(set);
        }
        _s.Sets.RemoveAt(index);
        _s.ActiveSet = index == _s.ActiveSet ? Math.Max(0, index - 1) : index < _s.ActiveSet ? _s.ActiveSet - 1 : _s.ActiveSet;
        _playingSet = PlayingSetAfterRemoval(_playingSet, index);
        if (_playingSet < 0) _playingIndex = -1;
        _save();
        Rebuild();
    }

    /// <summary>
    /// The set of the jingle that plays, after the set <paramref name="removed"/> is gone: -1 when it was that set, one
    /// place down when an earlier set went, else the same. Before 25 nov removing any set forgot the playing button, so
    /// its progress and its mark disappeared while the jingle played on (review 2.7).
    /// </summary>
    internal static int PlayingSetAfterRemoval(int playingSet, int removed) =>
        playingSet == removed ? -1 : playingSet > removed ? playingSet - 1 : playingSet;

    private async Task ChangeGrid()
    {
        if (Owner() is not { } owner) return;
        var size = await JingleGridWindow.Ask(owner, _s.Rows, _s.Columns, _grid.Bounds.Size);
        if (size is not { } s || _detached) return;
        _s.Rows = s.Rows; _s.Columns = s.Columns;
        if (_playingIndex >= _s.Size) _playingIndex = -1;
        _save();
        Rebuild();
    }
}
