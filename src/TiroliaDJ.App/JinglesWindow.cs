using Avalonia.Controls;
using TiroliaDJ.Core;

namespace TiroliaDJ.App;

/// <summary>
/// The jingle board in a window of its own, for example on a second screen: the same board as in the panel (it is
/// moved here as a whole, so it is never in two places). It comes back where it was (<see cref="PlacedWindow"/>),
/// opens again at the next start without taking the focus, and the microphone keys F8/F9 and Ctrl+1 .. Ctrl+9 work
/// in it (the main window hooks them). Closing it puts the board back in the main window.
/// </summary>
public sealed class JinglesWindow : PlacedWindow
{
    public const double DefaultWidth = 560, DefaultHeight = 380;

    internal JinglesWindow() : base(DefaultWidth, DefaultHeight)
    {
        Title = Loc.T("Jingles");
        Icon = AppIcons.Current;
        MinWidth = 320; MinHeight = 220;
        Loc.I.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) => Loc.I.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() => Title = Loc.T("Jingles"));

    /// <summary>The board this window shows (taken over from the panel).</summary>
    internal JinglesBoard? Board
    {
        get => Content as JinglesBoard;
        set => Content = value;
    }
}
