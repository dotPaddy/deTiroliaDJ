using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TiroliaDJ.Core;
using TiroliaDJ.Core.Jingles;
using TiroliaDJ.Core.Library;
using Track = TiroliaDJ.Core.Track;

namespace TiroliaDJ.App;

/// <summary>The button bar every dialog of the app has: OK in the accent colour, Cancel next to it.</summary>
internal static class DialogBar
{
    public static Border Make(Control? left, params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var b in buttons) row.Children.Add(b);
        var dock = new DockPanel();
        DockPanel.SetDock(row, Dock.Right);
        dock.Children.Add(row);
        if (left != null) dock.Children.Add(left);
        return new Border { Classes = { "dialogbar" }, Child = dock };
    }
}

/// <summary>
/// "Jingle kiezen…": the songs of the category Jingles, with a search box. Without a Jingles folder it says in plain words
/// how to make one, and offers the whole library meanwhile. The search runs in the background (a huge library never
/// freezes the window), only the newest search is shown.
/// </summary>
public sealed class JinglePickerWindow : Window
{
    private const int Limit = 500;
    private readonly LibraryDb _db;
    private readonly TextBox _search = new() { Name = "PickerSearch", PlaceholderText = Loc.T("JinglePickerSearch") };
    private readonly CheckBox _all = new() { Name = "PickerAll", Content = Loc.T("JinglePickerAll") };
    private readonly TextBlock _noFolder = new() { Name = "PickerNoFolder", Text = Loc.T("JinglePickerNoFolder"), TextWrapping = TextWrapping.Wrap, IsVisible = false, Classes = { "muted" } };
    private readonly ListBox _list = new() { Name = "PickerList" };
    private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" } };
    private readonly Button _ok = new() { Name = "OkBtn", Content = Loc.T("Ok"), IsDefault = true, Classes = { "primary" }, IsEnabled = false };
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private int _version;
    private bool? _hasJingles;
    private Track? _result;

    internal JinglePickerWindow(LibraryDb db)
    {
        _db = db;
        Title = Loc.T("JinglePickerTitle");
        Icon = AppIcons.Current;
        Width = 560; Height = 520; MinWidth = 380; MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _list.ItemTemplate = new FuncDataTemplate<Track>((t, _) => t == null ? new TextBlock() : new DockPanel
        {
            Children =
            {
                // dimmed, but in the row's own colour: readable on a selected (accent) row too
                Docked(new TextBlock { Text = t.DurationText, Margin = new Thickness(12, 0, 0, 0), FontFeatures = FontFeatureCollection.Parse("+tnum"), Opacity = 0.7 }, Dock.Right),
                new TextBlock { Text = t.Display, TextTrimming = TextTrimming.CharacterEllipsis },
            },
        });
        _list.SelectionChanged += (_, _) => _ok.IsEnabled = _list.SelectedItem is Track;
        _list.DoubleTapped += (_, _) => { if (_list.SelectedItem is Track t) { _result = t; Close(); } };
        _ok.Click += (_, _) => { _result = _list.SelectedItem as Track; Close(); };
        var cancel = new Button { Name = "CancelBtn", Content = Loc.T("Cancel"), IsCancel = true };
        cancel.Click += (_, _) => Close();
        _search.TextChanged += (_, _) => { _debounce.Stop(); _debounce.Start(); };
        _debounce.Tick += (_, _) => { _debounce.Stop(); Search(); };
        _all.IsCheckedChanged += (_, _) => Search();

        var top = new StackPanel { Spacing = 8, Margin = new Thickness(14, 14, 14, 8), Children = { _noFolder, _search, _all } };
        DockPanel.SetDock(top, Dock.Top);
        var bar = DialogBar.Make(_count, _ok, cancel);
        DockPanel.SetDock(bar, Dock.Bottom);
        Content = new DockPanel { Children = { top, bar, new Border { Margin = new Thickness(14, 0, 14, 10), Child = _list } } };
        Opened += async (_, _) =>
        {
            _search.Focus();
            bool hasMusic = true;
            try { (_hasJingles, hasMusic) = await Task.Run(() => (_db.HasJingles(), _db.Count() > 0)); }
            catch (Exception ex) { Log.Warn("Jingle picker: " + ex.Message); _hasJingles = false; }
            if (_hasJingles == false)
            {
                // no jingles yet: say how (an empty library first needs its music folder), and search everything meanwhile
                _noFolder.Text = Loc.T(hasMusic ? "JinglePickerNoFolder" : "JinglePickerNoMusic");
                _noFolder.IsVisible = true;
                _all.IsChecked = true; _all.IsEnabled = false;
            }
            Search();
        };
    }

    private static Control Docked(Control c, Dock dock) { DockPanel.SetDock(c, dock); return c; }

    private async void Search()
    {
        if (_hasJingles == null) return;                          // still finding out whether there is a Jingles folder
        int version = ++_version;
        var query = _search.Text;
        bool onlyJingles = _all.IsChecked != true;
        try
        {
            var list = await Task.Run(() => _db.Search(query, null, Limit, onlyJingles: onlyJingles));
            if (version != _version) return;
            _list.ItemsSource = list;
            _count.Text = list.Count == 0 ? Loc.T("JinglePickerNothing") : Loc.T("JinglePickerCount", list.Count);
            if (list.Count > 0 && _list.SelectedIndex < 0) _list.SelectedIndex = 0;
        }
        catch (Exception ex) { if (version == _version) { Log.Warn("Jingle picker search failed: " + ex.Message); _count.Text = ex.Message; } }
    }

    /// <summary>The chosen song, or null when the DJ cancelled.</summary>
    public static async Task<Track?> Pick(Window owner, LibraryDb db)
    {
        var w = new JinglePickerWindow(db);
        await w.ShowDialog(owner);
        return w._result;
    }
}

/// <summary>"Knoppen…": how many rows and columns of buttons the board has (1-8 each).</summary>
public sealed class JingleGridWindow : Window
{
    private readonly NumericUpDown _rows, _columns;
    private readonly TextBlock _small = new() { Name = "GridSmallNote", TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Size _room;
    private (int Rows, int Columns)? _result;

    /// <summary>Smaller than this, a button is hard to read and to hit: the window says so (it still allows it).</summary>
    internal const double SmallButtonWidth = 70, SmallButtonHeight = 40;

    /// <param name="room">The room the buttons have now (the board's grid); empty = unknown, no note.</param>
    internal JingleGridWindow(int rows, int columns, Size room = default)
    {
        _room = room;
        Title = Loc.T("JingleGridTitle");
        Icon = AppIcons.Current;
        Width = 380; SizeToContent = SizeToContent.Height; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        NumericUpDown Number(string name, int value) => new()
        {
            Name = name, Minimum = JingleSettings.MinSize, Maximum = JingleSettings.MaxSize, Increment = 1, Value = value,
            FormatString = "0", Width = 130, HorizontalAlignment = HorizontalAlignment.Left,
        };
        _rows = Number("RowsBox", rows);
        _columns = Number("ColumnsBox", columns);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowDefinitions = new RowDefinitions("Auto,Auto"), RowSpacing = 8, ColumnSpacing = 14 };
        void Row(int r, string key, Control box)
        {
            var label = new TextBlock { Text = Loc.T(key), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(label, r); Grid.SetRow(box, r); Grid.SetColumn(box, 1);
            grid.Children.Add(label); grid.Children.Add(box);
        }
        Row(0, "JingleRows", _rows);
        Row(1, "JingleColumns", _columns);
        _small.Text = Loc.T("JingleGridSmall");
        _rows.ValueChanged += (_, _) => UpdateSmall();
        _columns.ValueChanged += (_, _) => UpdateSmall();
        UpdateSmall();
        var ok = new Button { Name = "OkBtn", Content = Loc.T("Ok"), IsDefault = true, Classes = { "primary" } };
        var cancel = new Button { Name = "CancelBtn", Content = Loc.T("Cancel"), IsCancel = true };
        ok.Click += (_, _) =>
        {
            _result = ((int)Math.Clamp(_rows.Value ?? 3, JingleSettings.MinSize, JingleSettings.MaxSize),
                       (int)Math.Clamp(_columns.Value ?? 4, JingleSettings.MinSize, JingleSettings.MaxSize));
            Close();
        };
        cancel.Click += (_, _) => Close();
        var bar = DialogBar.Make(null, ok, cancel);
        DockPanel.SetDock(bar, Dock.Bottom);
        Content = new DockPanel
        {
            Children =
            {
                bar,
                new StackPanel
                {
                    Margin = new Thickness(16), Spacing = 12,
                    Children = { grid, _small, new TextBlock { Text = Loc.T("JingleGridNote"), TextWrapping = TextWrapping.Wrap, Classes = { "muted" } } },
                },
            },
        };
    }

    /// <summary>
    /// The buttons would get smaller than a DJ can comfortably read and hit in the room the board has now: a plain note
    /// says what helps (a window of their own, or a larger panel).
    /// </summary>
    private void UpdateSmall()
    {
        if (_room.Width <= 0 || _room.Height <= 0) { _small.IsVisible = false; return; }
        double rows = Math.Clamp((double)(_rows.Value ?? 3), JingleSettings.MinSize, JingleSettings.MaxSize);
        double columns = Math.Clamp((double)(_columns.Value ?? 4), JingleSettings.MinSize, JingleSettings.MaxSize);
        _small.IsVisible = _room.Width / columns - 6 < SmallButtonWidth || _room.Height / rows - 6 < SmallButtonHeight;
    }

    public static async Task<(int Rows, int Columns)?> Ask(Window owner, int rows, int columns, Size room = default)
    {
        var w = new JingleGridWindow(rows, columns, room);
        await w.ShowDialog(owner);
        return w._result;
    }
}

/// <summary>"Symbool kiezen…": large buttons with the app's own symbols (and "no symbol"); one click picks.</summary>
public sealed class JingleSymbolWindow : Window
{
    private string? _result;

    internal JingleSymbolWindow(string current)
    {
        Title = Loc.T("JingleSymbolTitle");
        Icon = AppIcons.Current;
        Width = 540; SizeToContent = SizeToContent.Height; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var grid = new UniformGrid { Columns = 5 };
        Button Choice(string id)
        {
            var b = new Button
            {
                Name = "Symbol_" + (id.Length == 0 ? "none" : id), Margin = new Thickness(4), Padding = new Thickness(4, 8),
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                Content = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        id.Length == 0
                            ? new TextBlock { Text = "–", FontSize = 22, HorizontalAlignment = HorizontalAlignment.Center, Height = 24 }
                            : new Avalonia.Controls.Shapes.Path { Data = JingleLook.Icon(id), Width = 24, Height = 24, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, Fill = SkinManager.Brush(id == current ? "OnAccentBrush" : "ButtonTextBrush") },
                        new TextBlock { Text = Loc.T(id.Length == 0 ? "JingleSymbolNone" : "JingleIcon_" + id), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
                    },
                },
            };
            if (id == current) b.Classes.Add("primary");
            ToolTip.SetTip(b, Loc.T(id.Length == 0 ? "JingleSymbolNone" : "JingleIcon_" + id));
            b.Click += (_, _) => { _result = id; Close(); };
            return b;
        }
        foreach (var id in JingleLooks.Icons) grid.Children.Add(Choice(id));
        grid.Children.Add(Choice(""));
        var cancel = new Button { Name = "CancelBtn", Content = Loc.T("Cancel"), IsCancel = true, IsDefault = true };
        cancel.Click += (_, _) => Close();
        var bar = DialogBar.Make(null, cancel);
        DockPanel.SetDock(bar, Dock.Bottom);
        Content = new DockPanel { Children = { bar, new Border { Padding = new Thickness(10), Child = grid } } };
    }

    /// <summary>The chosen symbol ("" = none), or null when the DJ cancelled.</summary>
    public static async Task<string?> Ask(Window owner, string current)
    {
        var w = new JingleSymbolWindow(current);
        await w.ShowDialog(owner);
        return w._result;
    }
}
