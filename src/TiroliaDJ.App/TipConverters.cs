using System.Globalization;
using Avalonia.Data.Converters;
using TiroliaDJ.Core;

namespace TiroliaDJ.App;

/// <summary>
/// Chooses the tooltip for a track cell: nothing, the full text of that cell, or the details card.
/// Bound together with <see cref="UiPrefs.HoverMode"/> so it follows the setting live.
/// ConverterParameter: Artist, Title, Album, Time or Display (default).
/// </summary>
public sealed class TrackTipConverter : IMultiValueConverter
{
    public static readonly TrackTipConverter Instance = new();

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Count < 2 || values[0] is not Track track) return null;
        var mode = values[1] is HoverInfoMode m ? m : HoverInfoMode.Text;
        switch (mode)
        {
            case HoverInfoMode.Off: return null;
            case HoverInfoMode.Details: return new TrackInfoCard(track);
            default:
                var text = (parameter as string) switch
                {
                    "Artist" => track.Artist, "Title" => track.TitleShown, "Album" => track.Album,
                    "Time" => track.DurationText, _ => track.Display,
                };
                return string.IsNullOrWhiteSpace(text) ? null : text;
        }
    }
}
