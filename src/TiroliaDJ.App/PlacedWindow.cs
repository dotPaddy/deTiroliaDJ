using Avalonia;
using Avalonia.Controls;
using TiroliaDJ.Core;

namespace TiroliaDJ.App;

/// <summary>
/// A window of its own that comes back where the DJ left it, also on a second screen (the windows "Verzoekjes" and
/// "Jingles"): <see cref="Place"/> before showing, <see cref="Spot"/> when it closes or the app does. The placing rules
/// themselves are in <see cref="WindowPlacer"/> (tested without screens).
/// </summary>
public abstract class PlacedWindow : Window
{
    private readonly double _defaultWidth, _defaultHeight;
    private PixelPoint _normalPos;
    private Size _normalSize;

    protected PlacedWindow(double defaultWidth, double defaultHeight)
    {
        _defaultWidth = defaultWidth; _defaultHeight = defaultHeight;
        Width = defaultWidth; Height = defaultHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        PositionChanged += (_, _) => RememberNormal();
        Resized += (_, _) => RememberNormal();
    }

    /// <summary>
    /// Before showing: where it was (also on a second screen), pulled inside a screen that exists; when that screen is
    /// gone, in the middle of the main window's screen.
    /// </summary>
    internal void Place(WindowSpot? saved, Window owner)
    {
        static ScreenArea Area(Avalonia.Platform.Screen s) =>
            new(s.WorkingArea.X, s.WorkingArea.Y, s.WorkingArea.Width, s.WorkingArea.Height, s.Scaling, s.IsPrimary);
        var screens = Screens.All.Select(Area).ToList();
        var ownerScreen = owner.Screens.ScreenFromWindow(owner);
        var r = WindowPlacer.Place(saved, screens, ownerScreen == null ? null : Area(ownerScreen), _defaultWidth, _defaultHeight, MinWidth, MinHeight);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint(r.X, r.Y);
        Width = r.Width; Height = r.Height;
        _normalPos = Position; _normalSize = new Size(r.Width, r.Height);
        if (saved?.Maximized == true) WindowState = WindowState.Maximized;
    }

    private void RememberNormal()
    {
        if (WindowState != WindowState.Normal || !IsVisible) return;
        _normalPos = Position;
        _normalSize = ClientSize;
    }

    /// <summary>Where it is now (the normal place and size, also while maximised), for the settings.</summary>
    internal WindowSpot Spot(bool open)
    {
        RememberNormal();
        var screen = Screens.ScreenFromPoint(new PixelPoint(_normalPos.X + 40, _normalPos.Y + 10)) ?? Screens.ScreenFromWindow(this);
        return new WindowSpot
        {
            X = _normalPos.X, Y = _normalPos.Y, Width = _normalSize.Width, Height = _normalSize.Height,
            Maximized = WindowState == WindowState.Maximized, Open = open,
            ScreenX = screen?.WorkingArea.X ?? 0, ScreenY = screen?.WorkingArea.Y ?? 0,
        };
    }
}
