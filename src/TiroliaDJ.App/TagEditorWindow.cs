using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TiroliaDJ.Core;
using TiroliaDJ.Core.Library;

namespace TiroliaDJ.App;

/// <summary>
/// Edits the tags of one or more tracks. Two ways to save: "Save" changes the library only, "Save, also in MP3"
/// writes the tags into the audio files as well. Fields left blank on a multi-selection keep each track's own value.
/// </summary>
public sealed class TagEditorWindow : Window
{
    private readonly TagForm _form;
    private readonly TextBox _artist = new(), _title = new(), _album = new(), _genre = new(), _year = new(), _bpm = new();
    private readonly TextBlock _error = new() { Foreground = SkinManager.Brush("DangerBrush"), TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private (TagEdit Edit, bool WriteFiles)? _result;

    internal TagEditorWindow(IReadOnlyList<Track> tracks)   // internal: tools/SkinShots renders it
    {
        _form = TagForm.Of(tracks);
        Title = Loc.T("EditTagsTitle");
        Width = 520; SizeToContent = SizeToContent.Height;
        CanResize = false; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Icon = null;

        var differs = Loc.T("EditDifferent");
        void Fill(TextBox box, string? common) { box.Text = common ?? ""; box.PlaceholderText = common == null ? differs : ""; }
        Fill(_artist, _form.Artist); Fill(_title, _form.Title); Fill(_album, _form.Album); Fill(_genre, _form.Genre);
        _year.Text = _form.Year is > 0 ? _form.Year.ToString() : ""; _year.PlaceholderText = _form.Year == null ? differs : "";
        _bpm.Text = _form.Bpm is > 0 ? _form.Bpm.Value.ToString("0.##") : ""; _bpm.PlaceholderText = _form.Bpm == null ? differs : "";

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("110,*"), RowSpacing = 8 };
        int row = 0;
        void Add(string labelKey, TextBox box)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var l = new TextBlock { Text = Loc.T(labelKey), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(l, row); grid.Children.Add(l);
            Grid.SetRow(box, row); Grid.SetColumn(box, 1); grid.Children.Add(box);
            row++;
        }
        Add("ColArtist", _artist); Add("ColTitle", _title); Add("ColAlbum", _album);
        Add("InfoGenre", _genre); Add("InfoYear", _year); Add("InfoBpm", _bpm);

        var save = new Button { Content = Loc.T("EditSave"), IsDefault = true, Classes = { "primary" } };
        var saveFile = new Button { Content = Loc.T("EditSaveFile") };
        var cancel = new Button { Content = Loc.T("Cancel"), IsCancel = true };
        save.Click += (_, _) => Finish(writeFiles: false);
        saveFile.Click += (_, _) => Finish(writeFiles: true);
        cancel.Click += (_, _) => Close();

        var header = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = SkinManager.Brush("MutedBrush") };
        header.Text = tracks.Count == 1
            ? TrackInfoPath(tracks[0])
            : Loc.T("EditSelected", tracks.Count);

        // same button bar as the other dialogs (style "dialogbar" in App.axaml)
        var bar = new Border
        {
            Classes = { "dialogbar" },
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
                Children = { save, saveFile, cancel },
            },
        };
        DockPanel.SetDock(bar, Dock.Bottom);
        Content = new DockPanel
        {
            Children =
            {
                bar,
                new StackPanel { Margin = new Thickness(16), Spacing = 12, Children = { header, grid, _error } },
            },
        };
        Opened += (_, _) => { (string.IsNullOrEmpty(_artist.Text) ? _artist : string.IsNullOrEmpty(_title.Text) ? _title : _artist).Focus(); };
    }

    /// <summary>File path of a single track, breakable at folder boundaries.</summary>
    private static string TrackInfoPath(Track t) => TrackFileInfoReader.WrappablePath(t.Path);

    private void Finish(bool writeFiles)
    {
        var edit = _form.ToEdit(_artist.Text ?? "", _title.Text ?? "", _album.Text ?? "", _genre.Text ?? "",
                                _year.Text ?? "", _bpm.Text ?? "", out bool invalid);
        if (invalid) { _error.Text = Loc.T("EditInvalid"); _error.IsVisible = true; return; }
        if (!edit.IsEmpty) _result = (edit, writeFiles);
        Close();
    }

    /// <summary>Shows the editor; null when cancelled or nothing was changed.</summary>
    public static async Task<(TagEdit Edit, bool WriteFiles)?> Ask(Window owner, IReadOnlyList<Track> tracks)
    {
        var w = new TagEditorWindow(tracks);
        await w.ShowDialog(owner);
        return w._result;
    }
}
