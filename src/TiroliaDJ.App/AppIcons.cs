using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace TiroliaDJ.App;

/// <summary>
/// The app icon the DJ chose (Settings > General). It is the icon of the windows, so also of the taskbar button.
/// The icon of the exe file itself (Explorer, shortcuts) is fixed when it is built: <c>Assets/dj.ico</c>, the first
/// one. All three are drawn by <c>tools/IconMaker</c>.
/// </summary>
public static class AppIcons
{
    public sealed record Choice(string Id, string NameKey);

    public static readonly IReadOnlyList<Choice> All =
    [
        new("record-waves", "IconRecordWaves"),
        new("microphone", "IconMicrophone"),
        new("record-mountain", "IconRecordMountain"),
    ];

    private static readonly Dictionary<string, WindowIcon> Loaded = new();

    public static string CurrentId { get; private set; } = All[0].Id;

    public static WindowIcon Current => Icon(CurrentId);

    /// <summary>The icon for an id; an unknown id (an old or hand-edited settings file) gives the first one.</summary>
    public static WindowIcon Icon(string id)
    {
        if (All.All(c => c.Id != id)) id = All[0].Id;
        if (!Loaded.TryGetValue(id, out var icon))
        {
            using var s = AssetLoader.Open(new Uri($"avares://TiroliaDJ.App/Assets/Icons/{id}.png"));
            Loaded[id] = icon = new WindowIcon(s);
        }
        return icon;
    }

    private static readonly Dictionary<string, Bitmap> Pictures = new();

    /// <summary>The icon as a picture, for the list in the settings.</summary>
    public static Bitmap Picture(string id)
    {
        if (!Pictures.TryGetValue(id, out var bmp))
        {
            using var s = AssetLoader.Open(new Uri($"avares://TiroliaDJ.App/Assets/Icons/{id}.png"));
            Pictures[id] = bmp = Bitmap.DecodeToWidth(s, 40);     // 20 px on screen, sharp up to 200 % scaling
        }
        return bmp;
    }

    /// <summary>Makes <paramref name="id"/> the icon, also of the windows that are already open.</summary>
    public static void Apply(string id)
    {
        CurrentId = All.Any(c => c.Id == id) ? id : All[0].Id;
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        foreach (var w in desktop.Windows)
            if (w.Icon != null) w.Icon = Current;     // dialogs without an icon (they show none in their title bar) stay so
    }
}
