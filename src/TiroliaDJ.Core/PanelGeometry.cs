namespace TiroliaDJ.Core;

/// <summary>Position and size of a panel in the workspace.</summary>
public readonly record struct PanelBox(double X, double Y, double W, double H)
{
    public double Right => X + W;
    public double Bottom => Y + H;
    public bool Overlaps(PanelBox o) => X < o.Right && o.X < Right && Y < o.Bottom && o.Y < Bottom;

    public double OverlapArea(PanelBox o) =>
        Math.Max(0, Math.Min(Right, o.Right) - Math.Max(X, o.X)) * Math.Max(0, Math.Min(Bottom, o.Bottom) - Math.Max(Y, o.Y));
}

/// <summary>
/// Keeps the floating panels tidy while the DJ moves and resizes them: a panel that is made bigger stops at its
/// neighbours instead of sliding over them (which used to hide, for example, the buttons of the microphone panel), and
/// a panel that is dragged close to a neighbour or the workspace edge snaps into line with it.
/// </summary>
public static class PanelGeometry
{
    /// <summary>Space kept between panels; the same as in the standard layout.</summary>
    public const double Gap = 10;
    /// <summary>How close (in pixels) an edge must come before it snaps.</summary>
    public const double SnapDistance = 8;
    /// <summary>How far the mouse must move before a click on a title bar becomes a move (steadies shaky hands).</summary>
    public const double MoveThreshold = 4;

    /// <summary>
    /// The size a panel gets while being resized from its bottom-right corner. It never grows beyond the workspace or
    /// over a panel that was beside or below it when the resize began, and keeps the standard gap to it (or the smaller
    /// gap it already had). Panels it already overlapped do not limit it. Making it smaller is never prevented.
    /// </summary>
    public static (double W, double H) Resize(PanelBox start, double wantW, double wantH, IEnumerable<PanelBox> others,
        double canvasW, double canvasH, double minW, double minH)
    {
        double w = Math.Max(minW, wantW), h = Math.Max(minH, wantH);
        if (canvasW > 0) w = Math.Min(w, Math.Max(minW, Math.Max(start.W, canvasW - start.X)));
        if (canvasH > 0) h = Math.Min(h, Math.Max(minH, Math.Max(start.H, canvasH - start.Y)));

        var neighbours = others.Where(o => o.W > 0 && o.H > 0 && !o.Overlaps(start)).ToList();
        var diagonal = new List<PanelBox>();
        foreach (var o in neighbours)
        {
            bool beside = o.X >= start.Right - 0.5, below = o.Y >= start.Bottom - 0.5;
            if (beside && below) { diagonal.Add(o); continue; }
            // straight beside: it shares rows with the panel, whatever the new height (only its own rows count)
            if (beside && o.Y < start.Bottom && o.Bottom > start.Y) w = Math.Min(w, o.X - GapTo(o.X - start.Right) - start.X);
            // straight below: it shares columns with the panel
            if (below && o.X < start.Right && o.Right > start.X) h = Math.Min(h, o.Y - GapTo(o.Y - start.Bottom) - start.Y);
        }
        // a panel diagonally below-right only matters if the new size reaches it on both axes; then give way on the
        // axis where the panel would intrude least
        foreach (var o in diagonal)
        {
            double gx = GapTo(o.X - start.Right), gy = GapTo(o.Y - start.Bottom);
            double overX = start.X + w + gx - o.X, overY = start.Y + h + gy - o.Y;
            if (overX <= 0 || overY <= 0) continue;
            if (overX <= overY) w = o.X - gx - start.X; else h = o.Y - gy - start.Y;
        }
        return (Math.Max(minW, w), Math.Max(minH, h));
    }

    /// <summary>The gap to keep to a neighbour: the standard one, or the smaller one the panels already had.</summary>
    private static double GapTo(double distance) => Math.Clamp(distance, 0, Gap);

    /// <summary>
    /// Snaps a panel that is being dragged to <paramref name="x"/>, <paramref name="y"/> into line with the workspace
    /// edges and with its neighbours when it comes within <see cref="SnapDistance"/>: edges aligned, or side by side
    /// with the standard gap (only next to panels it is actually beside). A snap that would cover a neighbour more than
    /// the panel already does is not made.
    /// </summary>
    public static (double X, double Y) Snap(double x, double y, double w, double h, IEnumerable<PanelBox> others,
        double canvasW, double canvasH)
    {
        var list = others.Where(o => o.W > 0 && o.H > 0).ToList();
        var xs = new List<double> { 0 }; var ys = new List<double> { 0 };
        if (canvasW > 0) xs.Add(canvasW - w);
        if (canvasH > 0) ys.Add(canvasH - h);
        foreach (var o in list)
        {
            xs.Add(o.X); xs.Add(o.Right - w);                                   // edges in line (columns)
            ys.Add(o.Y); ys.Add(o.Bottom - h);                                  // edges in line (rows)
            if (y < o.Bottom + SnapDistance && o.Y < y + h + SnapDistance)       // in the same rows: side by side
            { xs.Add(o.Right + Gap); xs.Add(o.X - Gap - w); }
            if (x < o.Right + SnapDistance && o.X < x + w + SnapDistance)        // in the same columns: one above the other
            { ys.Add(o.Bottom + Gap); ys.Add(o.Y - Gap - h); }
        }
        double sx = Nearest(x, xs), sy = Nearest(y, ys);

        double Covered(double px, double py) => list.Sum(o => new PanelBox(px, py, w, h).OverlapArea(o));
        double raw = Covered(x, y);
        if (Covered(sx, sy) <= raw) return (sx, sy);
        if (Covered(sx, y) <= raw) return (sx, y);
        if (Covered(x, sy) <= raw) return (x, sy);
        return (x, y);
    }

    private static double Nearest(double value, IEnumerable<double> candidates)
    {
        double best = value, distance = SnapDistance + 0.001;
        foreach (var c in candidates)
        {
            var d = Math.Abs(value - c);
            if (d < distance) { distance = d; best = c; }
        }
        return best;
    }
}
