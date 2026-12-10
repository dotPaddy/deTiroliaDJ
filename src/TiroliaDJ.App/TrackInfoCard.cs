using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TiroliaDJ.Core;
using TiroliaDJ.Core.Library;

namespace TiroliaDJ.App;

/// <summary>
/// Hover card: a table with the interesting details of a song and, across the full width at the bottom,
/// the complete file path (wrapping over several lines). File details are read lazily when the card is shown.
/// </summary>
public sealed class TrackInfoCard : Border
{
    private readonly Track _track;
    private readonly TextBlock _year = Value("…"), _format = Value("…"), _size = Value("…"), _status = Value(Loc.T("InfoChecking"));
    private bool _started;

    public TrackInfoCard(Track track)
    {
        _track = track;
        MaxWidth = 540;
        Padding = new Thickness(4);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowSpacing = 3 };
        int row = 0;
        void Add(string labelKey, TextBlock value)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = new TextBlock
            {
                Text = Loc.T(labelKey), FontWeight = FontWeight.SemiBold, Foreground = SkinManager.Brush("MutedBrush"),
                Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top,
            };
            Grid.SetRow(label, row); grid.Children.Add(label);
            Grid.SetRow(value, row); Grid.SetColumn(value, 1); grid.Children.Add(value);
            row++;
        }

        Add("ColArtist", Value(Or(track.Artist)));
        Add("ColTitle", Value(Or(track.Title)));
        Add("ColAlbum", Value(Or(track.Album)));
        Add("InfoGenre", Value(Or(track.Genre)));
        if (track.Year > 0) _year.Text = track.Year.ToString();
        Add("InfoYear", _year);
        Add("InfoLength", Value(TimeFormat.Mmss(track.DurationSeconds)));
        Add("InfoBpm", Value(track.Bpm > 0 ? track.Bpm.ToString("0.#") : "–"));
        Add("InfoFormat", _format);
        Add("InfoSize", _size);
        Add("InfoStatus", _status);

        // full path over the whole width, wrapping at folder boundaries
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        var pathBox = new Border
        {
            BorderBrush = SkinManager.Brush("FrameBrush"), BorderThickness = new Thickness(0, 1, 0, 0),
            Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(0, 6, 0, 0),
            Child = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = Loc.T("InfoPath"), FontWeight = FontWeight.SemiBold, Foreground = SkinManager.Brush("MutedBrush") },
                    new TextBlock { Text = TrackFileInfoReader.WrappablePath(track.Path), TextWrapping = TextWrapping.Wrap },
                },
            },
        };
        Grid.SetRow(pathBox, row); Grid.SetColumnSpan(pathBox, 2); grid.Children.Add(pathBox);

        Child = grid;
        AttachedToVisualTree += (_, _) => StartLoading();
    }

    private static TextBlock Value(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static string Or(string s) => string.IsNullOrWhiteSpace(s) ? "–" : s;

    private void StartLoading()
    {
        if (_started) return;
        _started = true;
        Task.Run(() => TrackFileInfoReader.Read(_track.Path)).ContinueWith(t =>
        {
            var info = t.IsCompletedSuccessfully ? t.Result : TrackFileInfo.Missing;
            Dispatcher.UIThread.Post(() => Apply(info));
        });
    }

    private void Apply(TrackFileInfo info)
    {
        if (!info.Exists)
        {
            if (_track.Year <= 0) _year.Text = "–";
            _format.Text = _size.Text = "–";
            _status.Text = Loc.T("InfoOffline");
            _status.Foreground = SkinManager.Brush("DangerBrush");
            return;
        }
        if (_track.Year <= 0) _year.Text = info.Year > 0 ? info.Year.ToString() : "–";
        var summary = TrackFileInfoReader.FormatSummary(info);
        _format.Text = summary.Length > 0 ? summary : "–";
        _size.Text = TrackFileInfoReader.FormatSize(info.SizeBytes);
        _status.Text = Loc.T("InfoAvailable");
        _status.Foreground = SkinManager.Brush("LiveBrush");
    }
}
