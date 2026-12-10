using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace TiroliaDJ.App;

/// <summary>
/// The colours and shapes of one look. Everything the screens use comes from these semantic names, so a skin is
/// just a different table; switching is a swap of resources (no restart, practically free for the processor).
/// </summary>
public sealed record SkinPalette(
    string Id, string NameKey, bool Dark,
    string Window1, string Window2,                 // window background (top, bottom)
    string Panel, string Deck, string Frame, double PanelRadius, double ControlRadius,
    string TitleA, string TitleB, string TitleText, // panel title bars
    string Lcd, string LcdBorder, string LcdText,   // readouts (clock, times, title)
    string Text, string Muted, string Accent,
    string ButtonA, string ButtonB, string ButtonHover, string ButtonPressed, string ButtonBorder, string ButtonText, string ButtonHoverText,
    string List, string Info, string InfoBorder, string Bar, string Header, string Cover, string Grip,
    string VuBack, string VuFill,
    string Play, string OnPlay, string Stop, string Danger, string Live, string Warn);

public static class SkinManager
{
    public static readonly IReadOnlyList<SkinPalette> All = new[]
    {
        // The look the program started with: warm beige panels and blue title bars.
        new SkinPalette("classic", "SkinClassic", Dark: false,
            "#F6F3E6", "#E0DCC8", "#ECE9D8", "#EDE9D0", "#0A246A", 4, 4,
            "#0A246A", "#3A78D8", "#FFFFFF",
            "#E9E4C0", "#8C8868", "#000000",
            "#000000", "#555555", "#1F6FD1",
            "#F2F8FF", "#BCD5F4", "#D9E9FB", "#A9C8EE", "#2A5CA8", "#000000", "#000000",
            "#FFFFFF", "#F4F1E0", "#8C8868", "#D8D4C0", "#E6E2D0", "#D8D4B8", "#6A6A58",
            "#2E2E2E", "#3CB043",
            "#1E8E3E", "#FFFFFF", "#B0302A", "#C0392B", "#2E8B57", "#F59E0B"),

        // Dark studio: calm dark greys, one blue accent, soft green readouts. Easy on the eyes in a dim room.
        new SkinPalette("dark", "SkinDark", Dark: true,
            "#171A20", "#0F1115", "#1F232A", "#242932", "#343B47", 8, 6,
            "#2C323C", "#252A32", "#E6E9EF",
            "#0C0F13", "#2B323C", "#8CF0B4",
            "#E6E9EF", "#8A94A3", "#2563EB",
            "#323945", "#2A2F39", "#3C4553", "#222730", "#404857", "#E6E9EF", "#FFFFFF",
            "#171A20", "#1A1E25", "#343B47", "#1A1D23", "#242932", "#12151A", "#6B7686",
            "#0C0F13", "#34D399",
            "#34D399", "#0F1115", "#F87171", "#DC2626", "#16A34A", "#F59E0B"),

        // Light and modern: white panels, thin grey lines, flat controls, blue accent.
        new SkinPalette("light", "SkinLight", Dark: false,
            "#F5F7FA", "#EBEFF4", "#FFFFFF", "#FAFBFD", "#D5DAE3", 8, 6,
            "#EEF1F6", "#EEF1F6", "#1F2937",
            "#EEF2F7", "#CBD2DC", "#0F2A43",
            "#1F2937", "#6B7280", "#2563EB",
            "#FFFFFF", "#F1F4F8", "#E6ECF4", "#D9E1EC", "#C9D1DD", "#1F2937", "#1F2937",
            "#FFFFFF", "#F3F6FA", "#D5DAE3", "#EDF0F5", "#F3F6FA", "#E9EDF3", "#9AA4B2",
            "#E3E8EF", "#16A34A",
            "#16A34A", "#FFFFFF", "#DC2626", "#DC2626", "#16A34A", "#F59E0B"),

        // High contrast: black and white with yellow, thick clear edges.
        new SkinPalette("contrast", "SkinContrast", Dark: true,
            "#000000", "#000000", "#000000", "#000000", "#FFFFFF", 2, 2,
            "#FFD400", "#FFD400", "#000000",
            "#000000", "#FFFFFF", "#FFD400",
            "#FFFFFF", "#D0D0D0", "#FFD400",
            "#000000", "#000000", "#FFD400", "#FFFFFF", "#FFFFFF", "#FFFFFF", "#000000",
            "#000000", "#000000", "#FFFFFF", "#000000", "#000000", "#1A1A1A", "#FFFFFF",
            "#1A1A1A", "#00FF66",
            "#00FF66", "#000000", "#FF4D4D", "#FF4D4D", "#00FF66", "#FFD400"),
    };

    public static string CurrentId { get; private set; } = "classic";
    /// <summary>Raised after the skin changed; code that sets colours itself should refresh.</summary>
    public static event Action? Changed;

    public static SkinPalette Find(string? id) => All.FirstOrDefault(s => s.Id == id) ?? All[0];

    /// <summary>Makes the skin current: swaps the resources and the light/dark base of the controls.</summary>
    public static void Apply(string? id)
    {
        var app = Application.Current ?? throw new InvalidOperationException("No application");
        var p = Find(id);
        CurrentId = p.Id;
        var dict = Build(p);
        app.Resources.MergedDictionaries.Clear();
        app.Resources.MergedDictionaries.Add(dict);
        app.RequestedThemeVariant = p.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
        Changed?.Invoke();
    }

    /// <summary>A brush of the current skin, for colours that code sets itself (state colours and so on).</summary>
    public static IBrush Brush(string key)
        => Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var v) && v is IBrush b
            ? b : Brushes.Gray;

    /// <summary>Black or white, whichever reads better on the given (solid) background.</summary>
    public static IBrush TextOn(IBrush background)
    {
        if (background is not ISolidColorBrush s) return Brushes.White;
        double l = (0.299 * s.Color.R + 0.587 * s.Color.G + 0.114 * s.Color.B) / 255.0;
        return l > 0.6 ? Brushes.Black : Brushes.White;
    }

    private static SolidColorBrush Solid(string hex) => new(Color.Parse(hex));

    /// <summary>
    /// One flat colour for what used to be a gradient: the middle of the two, so each skin keeps its
    /// character. Flat colours are also cheapest to draw on old PCs that render with the processor.
    /// </summary>
    private static IBrush Flat(string a, string b) => Solid(a == b ? a : Blend(a, b, 0.5));

    private static ResourceDictionary Build(SkinPalette p)
    {
        var d = new ResourceDictionary
        {
            // our own semantic names
            ["WindowBrush"] = Flat(p.Window1, p.Window2),
            ["PanelBrush"] = Solid(p.Panel), ["DeckBrush"] = Solid(p.Deck), ["FrameBrush"] = Solid(p.Frame),
            ["TitleBrush"] = Flat(p.TitleA, p.TitleB), ["TitleTextBrush"] = Solid(p.TitleText),
            ["LcdBrush"] = Solid(p.Lcd), ["LcdBorderBrush"] = Solid(p.LcdBorder), ["LcdTextBrush"] = Solid(p.LcdText),
            ["TextBrush"] = Solid(p.Text), ["MutedBrush"] = Solid(p.Muted), ["AccentBrush"] = Solid(p.Accent), ["OnAccentBrush"] = Solid(p.AccentText()),
            ["ButtonBrush"] = Flat(p.ButtonA, p.ButtonB),
            ["ButtonBorderBrush"] = Solid(p.ButtonBorder), ["ButtonTextBrush"] = Solid(p.ButtonText),
            ["ListBrush"] = Solid(p.List), ["InfoBrush"] = Solid(p.Info), ["InfoBorderBrush"] = Solid(p.InfoBorder),
            ["BarBrush"] = Solid(p.Bar), ["HeaderBrush"] = Solid(p.Header), ["CoverBrush"] = Solid(p.Cover), ["GripBrush"] = Solid(p.Grip),
            ["VuBackBrush"] = Solid(p.VuBack), ["VuFillBrush"] = Solid(p.VuFill),
            ["PlayBrush"] = Solid(p.Play), ["OnPlayBrush"] = Solid(p.OnPlay), ["StopBrush"] = Solid(p.Stop),
            ["DangerBrush"] = Solid(p.Danger), ["LiveBrush"] = Solid(p.Live), ["WarnBrush"] = Solid(p.Warn),
            // one colour rule: red = on air (stream and microphone), amber = warning, grey = off
            ["OnAirBrush"] = Solid(p.Danger), ["OnOnAirBrush"] = Solid(TextFor(p.Danger)), ["OnWarnBrush"] = Solid(TextFor(p.Warn)),
            ["PanelRadius"] = new CornerRadius(p.PanelRadius), ["ControlRadius"] = new CornerRadius(p.ControlRadius),
            // the outer corners of a group of connected buttons (play / pause / stop)
            ["ControlRadiusStart"] = new CornerRadius(p.ControlRadius, 0, 0, p.ControlRadius),
            ["ControlRadiusEnd"] = new CornerRadius(0, p.ControlRadius, p.ControlRadius, 0),

            // the main button of a dialog (OK, Save): accent colour; hover moves it a little towards the text colour
            ["AccentHoverBrush"] = Solid(Blend(p.Accent, p.Text, 0.2)),
            // outlined when it would otherwise look exactly like a normal button under the mouse (high contrast)
            ["PrimaryBorderBrush"] = Solid(SameColour(p.Accent, p.ButtonHover) ? p.Text : p.Accent),

            // on/off buttons (microphone routes): accent when on, with readable text in every skin
            ["ToggleButtonBackgroundChecked"] = Solid(p.Accent), ["ToggleButtonBackgroundCheckedPressed"] = Solid(p.Accent),
            ["ToggleButtonBackgroundCheckedPointerOver"] = Solid(Blend(p.Accent, p.Text, 0.2)),
            ["ToggleButtonForegroundChecked"] = Solid(p.AccentText()), ["ToggleButtonForegroundCheckedPointerOver"] = Solid(p.AccentText()),
            ["ToggleButtonForegroundCheckedPressed"] = Solid(p.AccentText()),
            ["ToggleButtonBorderBrushChecked"] = Solid(p.Accent), ["ToggleButtonBorderBrushCheckedPointerOver"] = Solid(p.Text),
            ["ToggleButtonBorderBrushCheckedPressed"] = Solid(p.Text),

            // base colour of the standard controls (focus, selection, sliders ...)
            ["SystemAccentColor"] = Color.Parse(p.Accent),

            // standard buttons: their hover and pressed looks come from these theme names
            ["ButtonBackgroundPointerOver"] = Solid(p.ButtonHover), ["ButtonBackgroundPressed"] = Solid(p.ButtonPressed),
            ["ButtonBorderBrush"] = Solid(p.ButtonBorder), ["ButtonBorderBrushPointerOver"] = Solid(p.Accent), ["ButtonBorderBrushPressed"] = Solid(p.Accent),
            ["ButtonForeground"] = Solid(p.ButtonText), ["ButtonForegroundPointerOver"] = Solid(p.ButtonHoverText), ["ButtonForegroundPressed"] = Solid(p.ButtonHoverText),

            // sliders
            ["SliderThumbBackground"] = Solid(p.Accent), ["SliderThumbBackgroundPointerOver"] = Solid(p.Accent), ["SliderThumbBackgroundPressed"] = Solid(p.Accent),
            ["SliderTrackFill"] = Solid(p.Frame), ["SliderTrackFillPointerOver"] = Solid(p.Frame), ["SliderTrackValueFill"] = Solid(p.Accent),
            ["SliderTrackValueFillPointerOver"] = Solid(p.Accent),

            // text boxes and drop-downs
            ["TextControlBackground"] = Solid(p.List), ["TextControlBackgroundPointerOver"] = Solid(p.List), ["TextControlBackgroundFocused"] = Solid(p.List),
            ["TextControlForeground"] = Solid(p.Text), ["TextControlBorderBrush"] = Solid(p.Frame), ["TextControlBorderBrushPointerOver"] = Solid(p.Accent),
            ["TextControlBorderBrushFocused"] = Solid(p.Accent), ["TextControlPlaceholderForeground"] = Solid(p.Muted),
            ["ComboBoxBackground"] = Solid(p.List), ["ComboBoxBackgroundPointerOver"] = Solid(p.List), ["ComboBoxBackgroundPressed"] = Solid(p.List),
            ["ComboBoxForeground"] = Solid(p.Text), ["ComboBoxBorderBrush"] = Solid(p.Frame), ["ComboBoxBorderBrushPointerOver"] = Solid(p.Accent),
            ["ComboBoxDropDownBackground"] = Solid(p.List), ["ComboBoxDropDownBorderBrush"] = Solid(p.Frame),

            // list rows
            ["ListBoxItemBackgroundSelected"] = Solid(p.Accent), ["ListBoxItemBackgroundSelectedPointerOver"] = Solid(p.Accent),
            ["ListBoxItemBackgroundSelectedPressed"] = Solid(p.Accent), ["ListBoxItemForegroundSelected"] = Solid(p.AccentText()),
            ["ListBoxItemForegroundSelectedPointerOver"] = Solid(p.AccentText()), ["ListBoxItemForegroundSelectedPressed"] = Solid(p.AccentText()),
            ["ListBoxItemBackgroundPointerOver"] = Solid(p.Header),

            // the parts of the standard controls that kept Fluent's own colours
            ["ButtonBackground"] = Flat(p.ButtonA, p.ButtonB), ["ButtonBackgroundDisabled"] = Solid(p.Bar),
            ["ButtonForegroundDisabled"] = Solid(p.Muted), ["ButtonBorderBrushDisabled"] = Solid(p.Frame),
            ["RepeatButtonBackground"] = Flat(p.ButtonA, p.ButtonB), ["RepeatButtonBackgroundPointerOver"] = Solid(p.ButtonHover),
            ["RepeatButtonBackgroundPressed"] = Solid(p.ButtonPressed), ["RepeatButtonForeground"] = Solid(p.ButtonText),
            ["RepeatButtonBorderBrush"] = Solid(p.ButtonBorder),
            ["ToggleButtonBackground"] = Flat(p.ButtonA, p.ButtonB), ["ToggleButtonBackgroundPointerOver"] = Solid(p.ButtonHover),
            ["ToggleButtonBackgroundPressed"] = Solid(p.ButtonPressed), ["ToggleButtonForeground"] = Solid(p.ButtonText),
            ["ToggleButtonForegroundPointerOver"] = Solid(p.ButtonHoverText), ["ToggleButtonBorderBrush"] = Solid(p.ButtonBorder),
            ["ToggleButtonBorderBrushPointerOver"] = Solid(p.Accent),
            ["MenuFlyoutPresenterBackground"] = Solid(p.List), ["MenuFlyoutPresenterBorderBrush"] = Solid(p.Frame),
            ["MenuFlyoutItemBackgroundPointerOver"] = Solid(p.Header), ["MenuFlyoutItemBackgroundPressed"] = Solid(p.Header),
            ["MenuFlyoutItemForeground"] = Solid(p.Text), ["MenuFlyoutItemForegroundPointerOver"] = Solid(p.Text),
            ["MenuFlyoutItemForegroundPressed"] = Solid(p.Text), ["MenuFlyoutItemForegroundDisabled"] = Solid(p.Muted),
            ["MenuFlyoutSeparatorBackground"] = Solid(p.Frame),
            ["MenuBarItemBackgroundPointerOver"] = Solid(p.Header), ["MenuBarItemBackgroundPressed"] = Solid(p.Header),
            ["MenuBarItemBackgroundSelected"] = Solid(p.Header),
            ["ToolTipBackground"] = Solid(p.List), ["ToolTipForeground"] = Solid(p.Text), ["ToolTipBorderBrush"] = Solid(p.Frame),
            ["ScrollBarThumbFill"] = Solid(p.Grip), ["ScrollBarThumbFillPointerOver"] = Solid(p.Muted),
            ["ScrollBarThumbFillPressed"] = Solid(p.Text), ["ScrollBarPanningThumbBackground"] = Solid(p.Grip),
            ["ScrollBarTrackFill"] = Solid(p.Bar), ["ScrollBarTrackFillPointerOver"] = Solid(p.Bar),
            ["ScrollBarButtonArrowForeground"] = Solid(p.Muted),
            ["CheckBoxCheckBackgroundFillChecked"] = Solid(p.Accent), ["CheckBoxCheckBackgroundFillCheckedPointerOver"] = Solid(p.Accent),
            ["CheckBoxCheckGlyphForegroundChecked"] = Solid(p.AccentText()),
            // one scale of corners: controls use the skin's radius, pop-ups and menus the same
            ["ControlCornerRadius"] = new CornerRadius(p.ControlRadius), ["OverlayCornerRadius"] = new CornerRadius(p.PanelRadius),
        };
        return d;
    }

    /// <summary>Text colour on the accent colour: black or white, whichever has the higher contrast (WCAG).</summary>
    private static string AccentText(this SkinPalette p) => TextFor(p.Accent);

    /// <summary>Black or white text on this background colour, whichever has the higher contrast (WCAG).</summary>
    private static string TextFor(string background)
    {
        double l = RelativeLuminance(Color.Parse(background));
        double onWhite = 1.05 / (l + 0.05), onBlack = (l + 0.05) / 0.05;
        return onBlack > onWhite ? "#000000" : "#FFFFFF";
    }

    /// <summary>WCAG relative luminance (0 = black, 1 = white).</summary>
    internal static double RelativeLuminance(Color c)
    {
        static double Lin(byte v) { double s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    /// <summary>Mixes <paramref name="amount"/> (0..1) of colour <paramref name="b"/> into colour <paramref name="a"/>.</summary>
    private static string Blend(string a, string b, double amount)
    {
        Color x = Color.Parse(a), y = Color.Parse(b);
        byte Mix(byte p, byte q) => (byte)Math.Round(p + (q - p) * amount);
        return $"#{Mix(x.R, y.R):X2}{Mix(x.G, y.G):X2}{Mix(x.B, y.B):X2}";
    }

    private static bool SameColour(string a, string b) => Color.Parse(a) == Color.Parse(b);
}
