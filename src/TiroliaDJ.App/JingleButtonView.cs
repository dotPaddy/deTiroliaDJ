using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using TiroliaDJ.Core;
using TiroliaDJ.Core.Jingles;

namespace TiroliaDJ.App;

internal enum JingleButtonKind { Empty, Ready, Missing, Playing, Opening }

/// <summary>Everything one jingle button shows; the board works it out a dozen times a second, the button redraws only on a change.</summary>
internal readonly record struct JingleButtonLook(JingleButtonKind Kind, string Text, string Icon, string Color, double Progress, string Remaining);

/// <summary>The symbols and colours of jingle buttons as this skin draws them.</summary>
internal static class JingleLook
{
    public static Geometry? Icon(string id) =>
        id.Length > 0 && Application.Current is { } app && app.TryGetResource("JingleIcon-" + id, null, out var g) ? g as Geometry : null;

    /// <summary>
    /// A colour a DJ gave a button, in a shade that reads well in this skin: soft pastels on the light skins with dark
    /// text, deep shades on the dark ones with white text. Never red or amber: those mean "on air" and "warning"; and
    /// no grey, which means "file missing" (an old "grey" from a settings file becomes the normal colour). Pink is a
    /// violet pink on the dark skins, so it is never mistaken for the red of "on air".
    /// </summary>
    public static IBrush? Background(string color)
    {
        bool dark = SkinManager.Find(SkinManager.CurrentId).Dark;
        string? hex = color switch
        {
            "blue" => dark ? "#1E3A8A" : "#CFE0FB",
            "green" => dark ? "#14532D" : "#CDEFD9",
            "purple" => dark ? "#4C1D95" : "#E4D7F7",
            "teal" => dark ? "#134E4A" : "#C9F0EC",
            "pink" => dark ? "#86198F" : "#F8D5E6",
            _ => null,
        };
        return hex == null ? null : new SolidColorBrush(Color.Parse(hex));
    }
}

/// <summary>
/// One button of the jingle board. Its own small control rather than a standard Button, so its colours (the DJ's colour,
/// accent while playing, grey when the file is missing) stay what they are under the mouse. A click plays (or stops),
/// a right-click opens its menu, a song from the library can be dropped on it.
/// </summary>
internal sealed class JingleButtonView : Border
{
    public int Index { get; }

    /// <summary>A left click: pressed and let go on the button.</summary>
    public event Action<JingleButtonView>? Clicked;

    /// <summary>The text on a button: as large as fits, never smaller than <see cref="MinFont"/>; the hint on an empty one a little smaller.</summary>
    internal const double MaxFont = 14, MinFont = 11, HintFont = 12, MinHintFont = 10.5;
    private readonly TextBlock _label = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, FontWeight = FontWeight.SemiBold, FontSize = MaxFont };
    private readonly Avalonia.Controls.Shapes.Path _icon = new() { Width = 20, Height = 20, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 3) };
    private readonly TextBlock _number = new() { FontSize = 12, Margin = new Thickness(5, 2, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
    // while it plays: a strip along the bottom with the progress and the time left, under the text (never over it)
    private readonly TextBlock _remaining = new() { FontSize = 11, FontWeight = FontWeight.Bold, FontFeatures = FontFeatureCollection.Parse("+tnum"), Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _track = new() { Height = 4, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _progress = new() { Height = 4, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(2) };
    private readonly DockPanel _strip = new() { Height = 13, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(6, 0, 6, 3), IsHitTestVisible = false };
    private readonly Rectangle _dash = new() { StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 4, 3 }, StrokeThickness = 1.2, RadiusX = 4, RadiusY = 4, IsHitTestVisible = false };
    private readonly Viewbox _fit;
    private readonly StackPanel _stack;
    private JingleButtonLook? _shown;
    private bool _pressed, _hover, _dropTarget, _textCut;
    private IReadOnlyList<string> _lines = Array.Empty<string>();      // the text as it is shown, line by line

    /// <summary>The text no longer fits in full (a very small button), or fits again. The board then puts the text in the tip.</summary>
    public event Action<JingleButtonView>? TextCutChanged;

    public JingleButtonView(int index)
    {
        Index = index;
        Name = $"Jingle{index + 1}";
        Margin = new Thickness(3);
        MinHeight = 16; MinWidth = 24;                                       // (the board's grid decides: never over the next row)
        CornerRadius = new CornerRadius(6);
        Cursor = new Cursor(StandardCursorType.Hand);
        Focusable = false;
        _number.Text = index < 9 ? (index + 1).ToString() : "";
        _stack = new StackPanel { Children = { _icon, _label }, VerticalAlignment = VerticalAlignment.Center };
        _fit = new Viewbox
        {
            Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(6, 5),
            Child = _stack,
        };
        DockPanel.SetDock(_remaining, Dock.Right);
        _strip.Children.Add(_remaining);
        _strip.Children.Add(new Grid { Children = { _track, _progress } });
        Child = new Grid { Children = { _dash, _fit, _number, _strip } };

        SizeChanged += (_, _) => { Fit(); DrawProgress(); };
        PointerEntered += (_, _) => { _hover = true; Paint(); };
        PointerExited += (_, _) => { _hover = false; Paint(); };      // (not the press: taking the mouse can raise this, the release decides)
        PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _pressed = true; e.Pointer.Capture(this); Paint();
            e.Handled = true;
        };
        PointerReleased += (_, e) =>
        {
            if (!_pressed || e.InitialPressMouseButton != MouseButton.Left) return;
            _pressed = false; e.Pointer.Capture(null); Paint();
            var p = e.GetPosition(this);
            if (p.X >= 0 && p.Y >= 0 && p.X <= Bounds.Width && p.Y <= Bounds.Height) Clicked?.Invoke(this);
        };
        PointerCaptureLost += (_, _) => { if (_pressed) { _pressed = false; Paint(); } };    // after the release, or taken away mid-press
    }

    /// <summary>The text the DJ reads on it (the label, the title, or the hint on an empty button), as one line.</summary>
    public string Text => _shown?.Text ?? "";
    /// <summary>The text does not fit in full: it is cut short with "…", or not shown at all (see <see cref="TextCutChanged"/>).</summary>
    public bool TextCut => _textCut;
    /// <summary>The lines the text is shown in (see <see cref="LabelLines"/>); empty when only the symbol shows.</summary>
    internal IReadOnlyList<string> TextLines => _label.IsVisible ? _lines : Array.Empty<string>();
    /// <summary>The size the text is drawn at on the screen: its font size times what the box around it does to it.</summary>
    internal double ShownFontSize => _label.FontSize * (_label.TransformToVisual(this)?.M11 ?? 1);
    public JingleButtonKind Kind => _shown?.Kind ?? JingleButtonKind.Empty;
    public string IconId => _shown?.Icon ?? "";
    public string ColorId => _shown?.Color ?? "";
    /// <summary>The remaining time while it plays ("-0:07"), else empty.</summary>
    public string RemainingText => _remaining.IsVisible ? _remaining.Text ?? "" : "";
    public double Progress => _shown?.Progress ?? 0;

    /// <summary>A song is dragged over it: a thick accent edge says "drop here".</summary>
    public bool DropTarget { get => _dropTarget; set { if (_dropTarget == value) return; _dropTarget = value; Paint(); } }

    public void Show(JingleButtonLook look, bool force = false)
    {
        if (!force && _shown is { } old && old == look) return;
        bool textChanged = _shown is not { } prev || prev.Text != look.Text || prev.Kind != look.Kind || prev.Icon != look.Icon;
        _shown = look;
        if (textChanged) _label.Text = look.Text;                            // (Fit puts it in lines)
        _icon.Data = look.Kind == JingleButtonKind.Empty ? null : JingleLook.Icon(look.Icon);
        _icon.IsVisible = _icon.Data != null;
        bool empty = look.Kind == JingleButtonKind.Empty;
        _dash.IsVisible = empty;
        _number.IsVisible = !empty && _number.Text!.Length > 0;
        _label.FontWeight = empty ? FontWeight.Normal : FontWeight.SemiBold;
        _remaining.Text = look.Remaining;
        _remaining.IsVisible = look.Remaining.Length > 0;
        _strip.IsVisible = look.Remaining.Length > 0;
        _track.IsVisible = _progress.IsVisible = look.Kind == JingleButtonKind.Playing;
        if (textChanged) Fit();                                              // also when it starts or stops playing (the kind), or gets a symbol
        DrawProgress();
        Paint();
    }

    /// <summary>The skin changed: the same look in the new colours.</summary>
    public void Repaint() => Paint();

    /// <summary>
    /// Makes the text fit, as large as it can (<see cref="MaxFont"/> down to <see cref="MinFont"/>). Lines break between
    /// words; a word too long for the button is split at a syllable with a hyphen ("Goede-" / "morgen", see
    /// <see cref="LabelLines"/>), never just anywhere in the middle. Each such split costs a little: whole words at a
    /// slightly smaller size win over a split at the largest size. When nothing fits, the symbol makes way for the text
    /// first; then, at the smallest size, the lines there is room for, the last one ending in "…" (the tip then has the
    /// whole text). A low, wide button puts the symbol next to the text instead of above it.
    /// </summary>
    private void Fit()
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        bool empty = _shown is not { } look || look.Kind == JingleButtonKind.Empty;
        bool icon = _icon.Data != null;
        bool beside = Bounds.Height < 72 && Bounds.Width > Bounds.Height * 1.5;
        _stack.Orientation = beside ? Orientation.Horizontal : Orientation.Vertical;
        _icon.Margin = beside ? new Thickness(0, 0, 6, 0) : new Thickness(0, 0, 0, 3);
        _icon.VerticalAlignment = _label.VerticalAlignment = VerticalAlignment.Center;
        double padX = Bounds.Width < 70 ? 2 : 6;                             // a small button needs every pixel for its text
        double bottom = _strip.IsVisible ? 16 : 5;
        string text = Text;
        var typeface = new Typeface(_label.FontFamily, _label.FontStyle, _label.FontWeight);
        double largest = empty ? HintFont : MaxFont, smallest = empty ? MinHintFont : MinFont;

        (LabelFit Fit, bool Icon, Thickness Margin) Try(double top)
        {
            var m = new Thickness(padX, top, padX, bottom);
            const double edges = 2 * 2.5;                                    // the thickest edge a button can get, on both sides
            double roomW = Bounds.Width - m.Left - m.Right - edges, roomH = Bounds.Height - m.Top - m.Bottom - edges;
            var f = Layout(text, typeface, largest, smallest, roomW - (beside && icon ? 26 : 0), roomH - (!beside && icon ? 23 : 0), roomW);
            if (f.Cut && icon && text.Length > 0)
            {
                var without = Layout(text, typeface, largest, smallest, roomW, roomH, roomW);
                if (!without.Cut) return (without, false, m);                // the text says what the jingle is: it goes first
            }
            return (f, icon, m);
        }

        var (fit, showIcon, margin) = Try(_strip.IsVisible ? 3 : 5);
        // the shortcut number sits in the top left corner: a first line that would run into it moves down below it
        if (_number.IsVisible && fit.Lines.Count > 0 && !(showIcon && !beside))
        {
            double numberRight = _number.Margin.Left + Measure(_number.Text ?? "", typeface, _number.FontSize) + 3;
            double numberBottom = _number.Margin.Top + LineHeight(typeface, _number.FontSize);
            double blockH = fit.Lines.Count * LineHeight(typeface, fit.Size);
            double firstTop = margin.Top + (Bounds.Height - margin.Top - margin.Bottom - blockH) / 2;
            double blockW = fit.Lines.Max(l => Measure(l, typeface, fit.Size)), iconW = beside && showIcon ? 26 : 0;
            double firstLeft = (Bounds.Width - blockW - iconW) / 2 + iconW + (blockW - Measure(fit.Lines[0], typeface, fit.Size)) / 2;
            if (firstTop < numberBottom && firstLeft < numberRight)
            {
                var below = Try(numberBottom);
                if (!below.Fit.Cut || fit.Cut) (fit, showIcon, margin) = below;
            }
        }
        _fit.Margin = margin;
        if (empty && fit.Cut) fit = fit with { Lines = new List<string>() };   // an empty button too small for its hint: the dashed edge and the tip say it
        _icon.IsVisible = showIcon;
        _label.IsVisible = fit.Lines.Count > 0;
        _label.FontSize = fit.Size;
        _label.TextWrapping = TextWrapping.NoWrap;
        _label.TextTrimming = fit.TrimByBox ? TextTrimming.CharacterEllipsis : TextTrimming.None;
        _label.MaxWidth = fit.TrimByBox ? Math.Max(1, fit.Width) : double.PositiveInfinity;
        _lines = fit.Lines;
        _label.Text = string.Join("\n", _lines);
        bool cut = fit.Cut && text.Length > 0;
        if (cut != _textCut) { _textCut = cut; TextCutChanged?.Invoke(this); }
    }

    /// <summary>How the text goes on the button: its lines, their size, and whether it had to be cut short.</summary>
    private readonly record struct LabelFit(List<string> Lines, double Size, bool Cut, bool TrimByBox, double Width);

    /// <summary>What a split word costs, in font size: whole words 1.5 px smaller still win.</summary>
    private const double SplitCost = 1.5;

    private static LabelFit Layout(string text, Typeface typeface, double largest, double smallest, double roomW, double roomH, double boxW)
    {
        List<string>? best = null;
        double bestSize = smallest, bestScore = double.NegativeInfinity;
        if (roomW > 0 && roomH > 0)
            for (double s = largest; s >= smallest - 0.01; s -= 0.5)
            {
                double size = s;
                var lines = LabelLines.Break(text, t => Measure(t, typeface, size), roomW, hyphenate: true, out int splits);
                if (lines == null || lines.Count * LineHeight(typeface, s) > roomH + 0.5) continue;
                double score = s - splits * (SplitCost + 0.01);                // (on a tie, whole words)
                if (score > bestScore) { best = lines; bestSize = s; bestScore = score; }
            }
        if (best != null) return new LabelFit(best, bestSize, false, false, boxW);
        if (text.Length == 0) return new LabelFit(new List<string>(), smallest, false, false, boxW);

        // it does not fit: at the smallest size, the lines there is room for, the last one ending in "…"
        double sz = smallest;
        int room = (int)Math.Floor((roomH + 0.5) / LineHeight(typeface, sz));
        if (room < 1 || roomW < 2.2 * sz) return new LabelFit(new List<string>(), sz, true, false, boxW);   // only the symbol and the number
        var all = LabelLines.Break(text, t => Measure(t, typeface, sz), roomW, hyphenate: true);
        if (all == null) return new LabelFit(new List<string> { text }, sz, true, true, roomW);              // one line, cut short by the text box
        var shown = all.Take(room).ToList();
        string last = shown[^1].TrimEnd('-');
        while (last.Length > 1 && Measure(last + "…", typeface, sz) > roomW) last = last[..^1];
        shown[^1] = last.TrimEnd(' ', '-', ',') + "…";
        return new LabelFit(shown, sz, true, false, boxW);
    }

    // text widths, measured once (the board fits its buttons again whenever its size changes)
    private static readonly Dictionary<(string, Typeface, double), double> Widths = new();
    private static readonly Dictionary<(Typeface, double), double> Heights = new();

    private static double Measure(string text, Typeface typeface, double size)
    {
        if (Widths.TryGetValue((text, typeface, size), out var w)) return w;
        if (Widths.Count > 20_000) Widths.Clear();
        return Widths[(text, typeface, size)] = new TextLayout(text, typeface, size, null).WidthIncludingTrailingWhitespace;
    }

    private static double LineHeight(Typeface typeface, double size)
    {
        if (Heights.TryGetValue((typeface, size), out var h)) return h;
        return Heights[(typeface, size)] = new TextLayout("Ag", typeface, size, null).Height;
    }

    private void DrawProgress()
    {
        if (_shown is not { Kind: JingleButtonKind.Playing } look) return;
        double room = Math.Max(0, Bounds.Width - 12 - (_remaining.IsVisible ? _remaining.DesiredSize.Width + 5 : 0));
        _progress.Width = room * Math.Clamp(look.Progress, 0, 1);
    }

    private void Paint()
    {
        var look = _shown ?? new JingleButtonLook(JingleButtonKind.Empty, "", "", "", 0, "");
        IBrush back, text, edge;
        double edgeWidth = 1;
        switch (look.Kind)
        {
            case JingleButtonKind.Empty:
                back = Brushes.Transparent; text = SkinManager.Brush("MutedBrush"); edge = Brushes.Transparent; edgeWidth = 0;
                _dash.Stroke = _hover || _dropTarget ? SkinManager.Brush("AccentBrush") : SkinManager.Brush("MutedBrush");
                break;
            case JingleButtonKind.Missing:
                back = SkinManager.Brush("BarBrush"); text = SkinManager.Brush("MutedBrush"); edge = SkinManager.Brush("FrameBrush");
                break;
            case JingleButtonKind.Playing:
                // accent with a heavy edge in the text colour: never mistaken for a button the DJ coloured blue
                back = SkinManager.Brush("AccentBrush"); text = SkinManager.Brush("OnAccentBrush"); edge = SkinManager.Brush("TextBrush"); edgeWidth = 2.5;
                break;
            default:
                var own = JingleLook.Background(look.Color);
                back = own ?? SkinManager.Brush("ButtonBrush");
                text = own != null ? SkinManager.TextOn(own) : SkinManager.Brush("ButtonTextBrush");
                edge = SkinManager.Brush("ButtonBorderBrush");
                if (look.Kind == JingleButtonKind.Opening) { edge = SkinManager.Brush("AccentBrush"); edgeWidth = 2; }
                break;
        }
        if (_dropTarget) { edge = SkinManager.Brush("AccentBrush"); edgeWidth = 2; }
        else if (_hover && look.Kind is not (JingleButtonKind.Empty or JingleButtonKind.Playing)) { edge = SkinManager.Brush("AccentBrush"); edgeWidth = Math.Max(edgeWidth, 1.5); }
        Background = back;
        BorderBrush = edge;
        BorderThickness = new Thickness(edgeWidth);
        _label.Foreground = text; _icon.Fill = text; _number.Foreground = text; _remaining.Foreground = text;
        _progress.Background = text;
        _track.Background = text;
        _track.Opacity = 0.3;
        _fit.Opacity = look.Kind == JingleButtonKind.Missing ? 0.75 : 1;
        Opacity = _pressed ? 0.8 : 1;
    }
}
