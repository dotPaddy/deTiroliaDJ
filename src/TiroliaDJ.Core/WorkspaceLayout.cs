using System.Text.Json;

namespace TiroliaDJ.Core;

public sealed class PanelLayout
{
    public string Id { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Visible { get; set; } = true;
    /// <summary>Stacking order; higher is in front.</summary>
    public int Z { get; set; }
}

/// <summary>Positions, sizes and visibility of the floating panels. Stored in settings and exportable as JSON.</summary>
public sealed class WorkspaceLayout
{
    public const string DeckA = "deckA", DeckB = "deckB", Master = "master",
        Library = "library", Queue = "queue", History = "history", Mic = "mic", Jingles = "jingles";
    public static readonly string[] AllIds = { DeckA, DeckB, Master, Library, Queue, History, Mic, Jingles };

    public const double MinWidth = 180, MinHeight = 90;
    private const int MaxFileBytes = 1_000_000;
    /// <summary>The highest stacking order a layout may hold; panels that come to the front count on from there.</summary>
    internal const int MaxZ = 1_000_000;

    public int Version { get; set; } = 1;
    public List<PanelLayout> Panels { get; set; } = new();

    public static WorkspaceLayout Default() => new()
    {
        Panels =
        {
            new() { Id = DeckA,   X = 0,   Y = 0,   Width = 430, Height = 200, Z = 1 },   // 200: room for the large remaining time and transport buttons
            new() { Id = DeckB,   X = 440, Y = 0,   Width = 430, Height = 200, Z = 2 },
            new() { Id = Master,  X = 880, Y = 0,   Width = 280, Height = 200, Z = 3 },
            new() { Id = Library, X = 0,   Y = 210, Width = 870, Height = 310, Z = 4 },
            new() { Id = Queue,   X = 880, Y = 210, Width = 280, Height = 170, Z = 5 },
            new() { Id = History, X = 0,   Y = 530, Width = 870, Height = 110, Z = 6 },
            new() { Id = Mic,     X = 880, Y = 390, Width = 280, Height = 250, Z = 7 },
            // the jingle board: switched on under Beeld when a DJ wants it; then it comes up over the library, in front
            new() { Id = Jingles, X = 255, Y = 210, Width = 360, Height = 300, Z = 8, Visible = false },
        }
    };

    /// <summary>The workspace size the standard layout was drawn for.</summary>
    public const double DesignWidth = 1160, DesignHeight = 640;

    /// <summary>
    /// The standard layout made to fill a larger workspace, so there is no empty band along the bottom or the right.
    /// The extra room goes to the panels with lists, which can use it: the library and history get the extra height on
    /// the left, the queue on the right, and the extra width is shared by the decks and the library (three quarters) and
    /// the right-hand column (a quarter). The decks, master and microphone keep their height, because their controls do
    /// not grow. Gaps stay 10 px. A smaller workspace keeps the design size (shrinking would cut off the deck
    /// controls); Normalized then keeps everything reachable.
    /// </summary>
    public static WorkspaceLayout Default(double canvasWidth, double canvasHeight)
    {
        var layout = Default();
        double extraW = Math.Max(0, Math.Floor(canvasWidth - DesignWidth));
        double extraH = Math.Max(0, Math.Floor(canvasHeight - DesignHeight));
        if (extraW == 0 && extraH == 0) return layout;

        double right = Math.Floor(extraW / 4), left = extraW - right, halfLeft = Math.Floor(left / 2);
        double library = Math.Floor(extraH * 0.7), history = extraH - library;
        var p = layout.Panels.ToDictionary(x => x.Id);

        p[DeckA].Width += halfLeft;
        p[DeckB].X += halfLeft; p[DeckB].Width += left - halfLeft;
        foreach (var id in new[] { Master, Queue, Mic }) { p[id].X += left; p[id].Width += right; }

        p[Library].Width += left; p[Library].Height += library;
        p[History].Width += left; p[History].Y += library; p[History].Height += history;
        p[Queue].Height += extraH;
        p[Mic].Y += extraH;
        // the jingle board (hidden until a DJ switches it on) comes up in the middle of the library
        p[Jingles].X = Math.Max(0, Math.Floor(p[Library].X + (p[Library].Width - p[Jingles].Width) / 2));
        return layout;
    }

    /// <summary>
    /// Room for the jingle board next to the library: the library keeps at least <see cref="LibraryRoomMin"/> (its song
    /// list then still shows artist and title), the board gets <see cref="JinglesWidth"/> (four columns of buttons),
    /// up to <see cref="JinglesMaxWidth"/> on a wide screen. On a small window both make do with less
    /// (<see cref="JinglesMinWidth"/>, <see cref="LibraryNarrowest"/>).
    /// </summary>
    public const double LibraryRoomMin = 520, JinglesWidth = 360, JinglesMaxWidth = 480, JinglesMinWidth = 280, LibraryNarrowest = 300;

    /// <summary>
    /// The jingle board is switched on (Beeld > Jingles). Where it would lie mostly over other panels - in the
    /// standard layout it would sit inside the library, and one click in the library would hide it completely - it
    /// takes the right-hand part of the library instead, as high as the library, and the library gets narrower. The
    /// panels to the right of the library (queue, microphone) are never covered: on a small window they may lie over
    /// the library's right edge, and the board then ends where they begin. Is there really no room, the board lies in
    /// front of the library, still clear of those panels. A place the DJ chose is left alone.
    /// </summary>
    public WorkspaceLayout WithJinglesShown()
    {
        var l = FromJson(ToJson()) ?? Default();
        var j = l.Panels.FirstOrDefault(p => p.Id == Jingles);
        if (j == null) { j = Default().Panels.First(p => p.Id == Jingles); l.Panels.Add(j); }
        j.Visible = true;
        j.Z = l.Panels.Max(p => p.Z) + 1;
        double covered = l.Panels.Where(p => p.Visible && p.Id != Jingles).Sum(p => Overlap(j, p));
        var lib = l.Panels.FirstOrDefault(p => p.Id == Library);
        if (covered <= 0.3 * j.Width * j.Height || lib is not { Visible: true }) return l;

        // where the library can be seen: a panel beside it that starts inside it (a small window) ends it
        double right = lib.X + lib.Width;
        foreach (var p in l.Panels)
            if (p.Visible && p.Id is not (Library or Jingles) && p.X > lib.X && p.X < right && Overlap1D(p.Y, p.Height, lib.Y, lib.Height) > 0)
                right = Math.Min(right, p.X - 10);
        double room = right - lib.X;
        double w = Math.Min(Math.Min(JinglesMaxWidth, Math.Max(JinglesWidth, Math.Floor(room / 3))), room - LibraryRoomMin - 10);
        if (w < JinglesMinWidth) w = Math.Min(JinglesMinWidth, room - LibraryNarrowest - 10);   // a small window: both a little tight
        if (w < JinglesMinWidth)
        {
            // no room beside it: in front of the library, but never over the queue or the microphone
            j.Width = Math.Max(MinWidth, Math.Min(JinglesWidth, room));
            j.X = Math.Max(lib.X, right - j.Width); j.Y = lib.Y; j.Height = lib.Height;
            return l;
        }
        j.X = right - w; j.Y = lib.Y; j.Width = w; j.Height = lib.Height;
        lib.Width = j.X - 10 - lib.X;
        return l;
    }

    /// <summary>
    /// The jingle board is switched off (Beeld > Jingles, or its ✕): where it took the right-hand part of the library,
    /// the library gets that room back - unless something else lies there by now.
    /// </summary>
    public WorkspaceLayout WithJinglesHidden()
    {
        var l = FromJson(ToJson()) ?? Default();
        var j = l.Panels.FirstOrDefault(p => p.Id == Jingles);
        var lib = l.Panels.FirstOrDefault(p => p.Id == Library);
        if (j == null) return l;
        j.Visible = false;
        if (lib is not { Visible: true }) return l;
        bool beside = Math.Abs(j.X - (lib.X + lib.Width + 10)) < 1 && Math.Abs(j.Y - lib.Y) < 1 && Math.Abs(j.Height - lib.Height) < 1;
        if (!beside) return l;
        var strip = new PanelLayout { X = lib.X + lib.Width, Y = lib.Y, Width = j.X + j.Width - (lib.X + lib.Width), Height = lib.Height };
        // (a panel that lies over the library as well, like the history on a low window, was there before the board)
        if (l.Panels.Any(p => p.Visible && p.Id is not (Library or Jingles) && Overlap(strip, p) > 0 && Overlap(lib, p) <= 0)) return l;
        lib.Width = j.X + j.Width - lib.X;
        return l;
    }

    private static double Overlap1D(double a, double aLength, double b, double bLength) => Math.Max(0, Math.Min(a + aLength, b + bLength) - Math.Max(a, b));

    private static double Overlap(PanelLayout a, PanelLayout b) => Overlap1D(a.X, a.Width, b.X, b.Width) * Overlap1D(a.Y, a.Height, b.Y, b.Height);

    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });

    /// <summary>Parses a layout file; returns null if it is not a usable layout.</summary>
    public static WorkspaceLayout? FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxFileBytes) return null;
        try
        {
            var l = JsonSerializer.Deserialize<WorkspaceLayout>(json);
            l?.Panels?.RemoveAll(p => p == null);        // "Panels": [null, ...] in a file edited by hand
            return l is { Panels.Count: > 0 } ? l : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Returns a safe layout: unknown panels dropped, missing ones added from the default, bad numbers replaced,
    /// sizes at least minimum and everything reachable inside the workspace (canvas size 0 = unknown, no clamping).
    /// </summary>
    public WorkspaceLayout Normalized(double canvasWidth = 0, double canvasHeight = 0)
    {
        var defaults = Default().Panels.ToDictionary(p => p.Id);
        var result = new WorkspaceLayout();
        // a file edited by hand may hold no list at all, or an empty place in it (review 25 nov, 3.6): before, that
        // threw here at every start and the DJ got a broken layout each time
        var own = (Panels ?? new()).Where(p => p != null).ToList();
        foreach (var id in AllIds)
        {
            var src = own.FirstOrDefault(p => p.Id == id);
            var d = defaults[id];
            var p = new PanelLayout
            {
                Id = id,
                X = Finite(src?.X, d.X), Y = Finite(src?.Y, d.Y),
                Width = Math.Max(MinWidth, Finite(src?.Width, d.Width)),
                Height = Math.Max(MinHeight, Finite(src?.Height, d.Height)),
                Visible = src?.Visible ?? d.Visible,          // a panel the layout does not know yet (newer app) keeps its default
                Z = Math.Clamp(src?.Z ?? d.Z, 0, MaxZ),         // a huge number would overflow when a panel comes to the front
            };
            if (canvasWidth > 0)
            {
                p.Width = Math.Min(p.Width, canvasWidth);
                p.X = Math.Clamp(p.X, 0, Math.Max(0, canvasWidth - p.Width));
            }
            if (canvasHeight > 0)
            {
                p.Height = Math.Min(p.Height, canvasHeight);
                p.Y = Math.Clamp(p.Y, 0, Math.Max(0, canvasHeight - p.Height));
            }
            result.Panels.Add(p);
        }
        return result;
    }

    private static double Finite(double? v, double fallback) => v is { } x && double.IsFinite(x) ? x : fallback;
}
