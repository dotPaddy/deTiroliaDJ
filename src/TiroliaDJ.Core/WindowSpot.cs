namespace TiroliaDJ.Core;

/// <summary>
/// Where a separate window was (the window "Verzoekjes"): its position in screen pixels, its normal size in DIPs, the
/// working area of the screen it was on, and whether it was maximised or still open when the app closed.
/// </summary>
public sealed class WindowSpot
{
    public int X { get; set; }
    public int Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
    /// <summary>The window was open when TiroliaDJ closed; it opens again at the next start.</summary>
    public bool Open { get; set; }
    /// <summary>The top left corner of the screen it was on (to find the same screen back after its resolution changed).</summary>
    public int ScreenX { get; set; }
    public int ScreenY { get; set; }
}

/// <summary>One screen's working area (without the taskbar) in pixels, and its scaling (1.25 at 125 %).</summary>
public readonly record struct ScreenArea(int X, int Y, int Width, int Height, double Scaling = 1, bool Primary = false)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool Contains(int x, int y) => x >= X && x < Right && y >= Y && y < Bottom;

    public long Overlap(int x, int y, int w, int h) =>
        (long)Math.Max(0, Math.Min(Right, x + w) - Math.Max(X, x)) * Math.Max(0, Math.Min(Bottom, y + h) - Math.Max(Y, y));
}

/// <summary>Where a window opens: position in pixels, size in DIPs (as Avalonia's Position and Width/Height).</summary>
public readonly record struct WindowRect(int X, int Y, double Width, double Height);

/// <summary>
/// Puts a separate window back where the DJ left it, also on a second monitor, without ever opening it where it cannot
/// be seen. Pure, so it can be tested without screens.
/// </summary>
public static class WindowPlacer
{
    /// <summary>
    /// The screen the window was on is found back by its title bar (the window opens there again, at the same place),
    /// else by the corner of that screen (the same monitor with another resolution), else by the largest overlap. Its size
    /// never exceeds that screen and the whole window is pulled inside it. When that screen is gone (a second monitor
    /// unplugged, a laptop on its own), it opens in the middle of <paramref name="fallback"/> (the main window's screen).
    /// </summary>
    public static WindowRect Place(WindowSpot? saved, IReadOnlyList<ScreenArea> screens, ScreenArea? fallback,
        double defaultWidth, double defaultHeight, double minWidth, double minHeight)
    {
        if (screens.Count == 0)                                        // no screen information at all (headless)
            return saved == null ? new WindowRect(100, 100, defaultWidth, defaultHeight)
                                 : new WindowRect(saved.X, saved.Y, Math.Max(minWidth, Sane(saved.Width, defaultWidth)), Math.Max(minHeight, Sane(saved.Height, defaultHeight)));
        var home = fallback is { Width: > 0, Height: > 0 } f && screens.Contains(f) ? f
                 : screens.FirstOrDefault(s => s.Primary) is { Width: > 0 } p ? p : screens[0];

        if (saved == null) return Centered(home, defaultWidth, defaultHeight, minWidth, minHeight);

        double w = Sane(saved.Width, defaultWidth), h = Sane(saved.Height, defaultHeight);
        var screen = FindScreen(saved, w, h, screens);
        if (screen == null) return Centered(home, w, h, minWidth, minHeight);
        var s = screen.Value;
        double scale = s.Scaling > 0 ? s.Scaling : 1;
        w = Fit(w, minWidth, s.Width / scale);
        h = Fit(h, minHeight, s.Height / scale);
        int pw = (int)Math.Ceiling(w * scale), ph = (int)Math.Ceiling(h * scale);
        int x = Math.Clamp(saved.X, s.X, Math.Max(s.X, s.Right - pw));
        int y = Math.Clamp(saved.Y, s.Y, Math.Max(s.Y, s.Bottom - ph));
        return new WindowRect(x, y, w, h);
    }

    private static ScreenArea? FindScreen(WindowSpot saved, double w, double h, IReadOnlyList<ScreenArea> screens)
    {
        // a point in the title bar: that is what the DJ needs to see to move the window
        int titleX = saved.X + 40, titleY = saved.Y + 10;
        foreach (var s in screens) if (s.Contains(titleX, titleY)) return s;
        foreach (var s in screens) if (s.X == saved.ScreenX && s.Y == saved.ScreenY) return s;
        ScreenArea? best = null; long most = 0;
        foreach (var s in screens)
        {
            double scale = s.Scaling > 0 ? s.Scaling : 1;
            long o = s.Overlap(saved.X, saved.Y, (int)(w * scale), (int)(h * scale));
            if (o > most) { most = o; best = s; }
        }
        return best;
    }

    private static WindowRect Centered(ScreenArea s, double w, double h, double minW, double minH)
    {
        double scale = s.Scaling > 0 ? s.Scaling : 1;
        w = Fit(w, minW, s.Width / scale);
        h = Fit(h, minH, s.Height / scale);
        int pw = (int)Math.Ceiling(w * scale), ph = (int)Math.Ceiling(h * scale);
        return new WindowRect(s.X + Math.Max(0, (s.Width - pw) / 2), s.Y + Math.Max(0, (s.Height - ph) / 2), w, h);
    }

    /// <summary>At least the minimum, at most the screen (a screen smaller than the minimum wins).</summary>
    private static double Fit(double v, double min, double max) => Math.Min(Math.Max(v, min), Math.Max(1, max));

    private static double Sane(double v, double fallback) => double.IsFinite(v) && v > 0 ? v : fallback;
}
