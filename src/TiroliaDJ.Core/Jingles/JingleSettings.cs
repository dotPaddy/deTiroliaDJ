using System.Text.Json.Serialization;

namespace TiroliaDJ.Core.Jingles;

/// <summary>
/// The jingle board (SAM calls it "Sound FX"): sets of buttons, each holding a short sound file that plays at once on
/// its own player, mixed into what the listeners hear. Saved in <see cref="AppSettings.Jingles"/>, NOT inside the
/// stream settings: changing a button must never reconnect the stream. <see cref="Repair"/> makes any file usable.
/// </summary>
public sealed class JingleSettings
{
    public const int MinSize = 1, MaxSize = 8, DefaultRows = 3, DefaultColumns = 4;
    public const int MaxSets = 12, MaxSetName = 24, MaxLabel = 24;
    /// <summary>The music goes down a little while a jingle plays: milder than the microphone (12 dB).</summary>
    public const float DefaultDuckDb = 6, MaxDuckDb = 20;

    public int Rows { get; set; } = DefaultRows;
    public int Columns { get; set; } = DefaultColumns;
    /// <summary>The sets (tabs), e.g. one per programme. Never empty after <see cref="Repair"/>.</summary>
    public List<JingleSet> Sets { get; set; } = new() { new JingleSet { Name = "1" } };
    public int ActiveSet { get; set; }
    /// <summary>Volume of the jingles, 0..1 (on top of their loudness levelling and the master volume).</summary>
    public double Volume { get; set; } = 1.0;
    /// <summary>The music goes a bit softer while a jingle plays, then comes back by itself.</summary>
    public bool DuckMusic { get; set; } = true;
    /// <summary>How far: 0 .. <see cref="MaxDuckDb"/> dB. Not on the screen; the panel only switches it on and off.</summary>
    public float DuckDb { get; set; } = DefaultDuckDb;
    /// <summary>The board is in its own window instead of the panel in the main window.</summary>
    public bool PoppedOut { get; set; }
    /// <summary>Where the jingle window was (also on a second screen).</summary>
    public WindowSpot? Window { get; set; }

    [JsonIgnore] public int Size => Rows * Columns;
    [JsonIgnore] public JingleSet Active => Sets[Math.Clamp(ActiveSet, 0, Sets.Count - 1)];

    /// <summary>Repairs a hand-edited or older file: sizes in range, at least one set, no nulls, known looks only.</summary>
    public JingleSettings Repair()
    {
        Rows = Math.Clamp(Rows, MinSize, MaxSize);
        Columns = Math.Clamp(Columns, MinSize, MaxSize);
        Sets ??= new();
        Sets.RemoveAll(s => s == null);
        if (Sets.Count > MaxSets) Sets.RemoveRange(MaxSets, Sets.Count - MaxSets);
        if (Sets.Count == 0) Sets.Add(new JingleSet { Name = "1" });
        foreach (var s in Sets) s.Repair();
        ActiveSet = Math.Clamp(ActiveSet, 0, Sets.Count - 1);
        Volume = double.IsFinite(Volume) ? Math.Clamp(Volume, 0, 1) : 1.0;
        DuckDb = float.IsFinite(DuckDb) ? Math.Clamp(DuckDb, 0, MaxDuckDb) : DefaultDuckDb;
        return this;
    }

    /// <summary>A free automatic name for a new set ("2", shown as "Set 2").</summary>
    public string NextSetName()
    {
        int n = 1;
        while (Sets.Any(s => s.Name == n.ToString())) n++;
        return n.ToString();
    }

    /// <summary>Long names are cut to <see cref="MaxSetName"/>; an empty name is not a name.</summary>
    public static string? CleanName(string? name, int max)
    {
        var t = name?.Trim();
        if (string.IsNullOrEmpty(t)) return null;
        return t.Length > max ? t[..max].TrimEnd() : t;
    }
}

/// <summary>One set of buttons (a tab of the board). Buttons are kept in reading order; index 0 is top left.</summary>
public sealed class JingleSet
{
    public string Name { get; set; } = "";
    /// <summary>
    /// The buttons in reading order. A smaller board hides the buttons past its end, but keeps them: they come back
    /// when the board grows again. Shorter than the board means the rest is empty.
    /// </summary>
    public List<JingleButton> Buttons { get; set; } = new();

    /// <summary>The button at this place, created (empty) when the list was shorter.</summary>
    public JingleButton At(int index)
    {
        while (Buttons.Count <= index) Buttons.Add(new JingleButton());
        return Buttons[index];
    }

    /// <summary>The button at this place, or null when there is none (an empty place).</summary>
    public JingleButton? Peek(int index) => index >= 0 && index < Buttons.Count ? Buttons[index] : null;

    /// <summary>The set holds at least one jingle (removing it asks first).</summary>
    [JsonIgnore] public bool HasJingles => Buttons.Any(b => !b.IsEmpty);

    /// <summary>Jingles that sit past the end of a board of this size (kept, but not shown).</summary>
    public int HiddenBeyond(int size) => Buttons.Skip(size).Count(b => !b.IsEmpty);

    internal void Repair()
    {
        Name = JingleSettings.CleanName(Name, JingleSettings.MaxSetName) ?? "1";
        Buttons ??= new();
        for (int i = 0; i < Buttons.Count; i++) (Buttons[i] ??= new JingleButton()).Repair();
        // nothing past the last jingle: an old file with hundreds of empty entries stays small
        int last = Buttons.FindLastIndex(b => !b.IsEmpty);
        if (last + 1 < Buttons.Count) Buttons.RemoveRange(last + 1, Buttons.Count - last - 1);
    }
}

/// <summary>One button: the file behind it and how it looks. An empty <see cref="Path"/> is an empty button.</summary>
public sealed class JingleButton
{
    public string Path { get; set; } = "";
    /// <summary>The DJ's own short text; empty = the song's title.</summary>
    public string Label { get; set; } = "";
    /// <summary>One of <see cref="JingleLooks.Icons"/>, or empty.</summary>
    public string Icon { get; set; } = "";
    /// <summary>One of <see cref="JingleLooks.Colors"/>, or empty (the normal button colour).</summary>
    public string Color { get; set; } = "";

    [JsonIgnore] public bool IsEmpty => string.IsNullOrWhiteSpace(Path);

    /// <summary>"Knop leegmaken": the whole button, also its text, symbol and colour.</summary>
    public void Clear() { Path = ""; Label = ""; Icon = ""; Color = ""; }

    /// <summary>
    /// A new jingle on this button (dragged onto it or picked): the old text belonged to the old jingle and goes; the
    /// symbol and colour belong to the place on the board and stay.
    /// </summary>
    public void Assign(string path) { Path = path ?? ""; Label = ""; }

    internal void Repair()
    {
        Path ??= "";
        Label = JingleSettings.CleanName(Label, JingleSettings.MaxLabel) ?? "";
        Icon = JingleLooks.Icons.Contains(Icon) ? Icon : "";
        Color = JingleLooks.Colors.Contains(Color) ? Color : "";
        if (IsEmpty) Clear();                    // an empty button has no text, symbol or colour of its own
    }
}

/// <summary>The symbols and colours a DJ can give a button (own drawings and colours that read well in every skin).</summary>
public static class JingleLooks
{
    public static readonly string[] Icons = { "star", "heart", "note", "bell", "mic", "speaker", "smile", "clock", "play" };
    /// <summary>No grey (it means "file missing" on the board), no red or amber ("on air", "warning").</summary>
    public static readonly string[] Colors = { "blue", "green", "purple", "teal", "pink" };
}
