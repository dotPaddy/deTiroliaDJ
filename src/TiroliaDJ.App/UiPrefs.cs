using System.ComponentModel;
using TiroliaDJ.Core;

namespace TiroliaDJ.App;

/// <summary>Display preferences that XAML bindings can follow live (hover tooltips react as soon as the setting changes).</summary>
public sealed class UiPrefs : INotifyPropertyChanged
{
    public static UiPrefs I { get; } = new();

    private HoverInfoMode _hover = HoverInfoMode.Text;
    public event PropertyChangedEventHandler? PropertyChanged;

    public HoverInfoMode HoverMode
    {
        get => _hover;
        set
        {
            if (_hover == value) return;
            _hover = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HoverMode)));
        }
    }
}

/// <summary>
/// One line of the play history; keeps the track so the hover card can show its details. A jingle (from the board, or a
/// song of the category Jingles on a deck) is marked: it gets a small note in the list, and a "now playing" push to the
/// website must skip it.
/// </summary>
public sealed record HistoryEntry(DateTime Time, Track Track, bool IsJingle = false)
{
    public string Text => $"{Time:HH:mm:ss}  {Track.Display}";
    // the panel shows these two apart, with equal-width digits, so every title starts in the same column
    public string TimeText => Time.ToString("HH:mm:ss");
    public string TitleText => Track.Display;
}
