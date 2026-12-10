using Avalonia.Controls;
using Avalonia.Layout;
using TiroliaDJ.Core;

namespace TiroliaDJ.App;

/// <summary>
/// Small modal message. With two buttons it asks a question; the safe answer is the default (Enter and Escape both pick
/// it), so a stray key press never confirms something that cannot be undone. With one button it only informs. With
/// more (<see cref="Choose"/>) it offers a choice.
/// </summary>
public sealed class ConfirmWindow : Window
{
    private bool _yes;
    private int _chosen = -1;

    internal ConfirmWindow(string title, string message, string? yesText, string noText)   // internal: tools/SkinShots renders it
    {
        var buttons = new List<Button>();
        if (yesText != null)
        {
            var yes = new Button { Content = yesText };
            yes.Click += (_, _) => { _yes = true; Close(); };
            buttons.Add(yes);
        }
        var no = new Button { Content = noText, IsDefault = true, IsCancel = true, Classes = { "primary" } };
        no.Click += (_, _) => Close();
        buttons.Add(no);
        Build(title, message, buttons, no);
    }

    /// <summary>Several answers. <paramref name="primary"/> is the default (Enter); <paramref name="cancel"/> is picked by Escape or by closing the window.</summary>
    internal ConfirmWindow(string title, string message, IReadOnlyList<string> choices, int primary, int cancel)
    {
        _chosen = cancel;
        var buttons = new List<Button>();
        for (int i = 0; i < choices.Count; i++)
        {
            int k = i;
            var b = new Button { Content = choices[i], IsDefault = i == primary, IsCancel = i == cancel };
            if (i == primary) b.Classes.Add("primary");
            b.Click += (_, _) => { _chosen = k; Close(); };
            buttons.Add(b);
        }
        Build(title, message, buttons, buttons[primary]);
    }

    private void Build(string title, string message, List<Button> buttons, Button focus)
    {
        Title = title; Width = 460; SizeToContent = SizeToContent.Height;
        CanResize = false; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var b in buttons) row.Children.Add(b);
        // same button bar as the other dialogs (style "dialogbar" in App.axaml)
        var bar = new Border { Classes = { "dialogbar" }, Child = row };
        DockPanel.SetDock(bar, Dock.Bottom);
        Content = new DockPanel
        {
            Children =
            {
                bar,
                new Border { Padding = new Avalonia.Thickness(16), Child = new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap } },
            },
        };
        Opened += (_, _) => focus.Focus();
    }

    /// <summary>Asks a yes/no question; returns true only when <paramref name="yesText"/> was clicked.</summary>
    public static async Task<bool> Ask(Window owner, string title, string message, string yesText, string noText)
    {
        var w = new ConfirmWindow(title, message, yesText, noText);
        await w.ShowDialog(owner);
        return w._yes;
    }

    /// <summary>Shows a message with a single OK button.</summary>
    public static Task Inform(Window owner, string title, string message) =>
        new ConfirmWindow(title, message, null, Loc.T("Ok")).ShowDialog(owner);

    /// <summary>
    /// Offers a choice and returns the index of the answer. Without an <paramref name="owner"/> (before the main window
    /// exists) it is a window of its own in the middle of the screen.
    /// </summary>
    public static async Task<int> Choose(Window? owner, string title, string message, IReadOnlyList<string> choices, int primary, int cancel)
    {
        var w = new ConfirmWindow(title, message, choices, primary, cancel);
        if (owner != null) await w.ShowDialog(owner);
        else
        {
            var closed = new TaskCompletionSource();
            w.Closed += (_, _) => closed.TrySetResult();
            w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            w.Show();
            await closed.Task;
        }
        return w._chosen;
    }
}
