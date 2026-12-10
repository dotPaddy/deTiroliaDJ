using Avalonia.Controls;
using Avalonia.Layout;
using TiroliaDJ.Core;

namespace TiroliaDJ.App;

/// <summary>Small modal dialog asking for one line of text.</summary>
public sealed class PromptWindow : Window
{
    private readonly TextBox _box = new();
    private string? _result;

    internal PromptWindow(string title, string initial, int maxLength = WorkspaceSet.MaxNameLength)   // internal: tools/SkinShots renders it
    {
        Title = title; Width = 340; SizeToContent = SizeToContent.Height;
        CanResize = false; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _box.Name = "PromptBox";
        _box.Text = initial; _box.MaxLength = maxLength;
        var ok = new Button { Name = "OkBtn", Content = Loc.T("Ok"), IsDefault = true, Classes = { "primary" } };
        var cancel = new Button { Name = "CancelBtn", Content = Loc.T("Cancel"), IsCancel = true };
        ok.Click += (_, _) => { _result = _box.Text; Close(); };
        cancel.Click += (_, _) => Close();
        // same button bar as the other dialogs (style "dialogbar" in App.axaml)
        var bar = new Border
        {
            Classes = { "dialogbar" },
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } },
        };
        DockPanel.SetDock(bar, Dock.Bottom);
        Content = new DockPanel { Children = { bar, new Border { Padding = new Avalonia.Thickness(14), Child = _box } } };
        Opened += (_, _) => { _box.Focus(); _box.SelectAll(); };
    }

    public static async Task<string?> Ask(Window owner, string title, string initial, int maxLength = WorkspaceSet.MaxNameLength)
    {
        var w = new PromptWindow(title, initial, maxLength);
        await w.ShowDialog(owner);
        return w._result;
    }
}
