using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TiroliaDJ.Core;
using TiroliaDJ.Core.Website;

namespace TiroliaDJ.App;

/// <summary>
/// Logging in to the website: user name and password, in the style of <see cref="PromptWindow"/>. The password goes only
/// into the login request (on a background task); it is never stored or logged, and the box is emptied when the window
/// closes. What went wrong is said in plain words in the window itself.
/// </summary>
public sealed class LoginWindow : Window
{
    private readonly TextBox _user = new();
    private readonly TextBox _password = new() { PasswordChar = '●' };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Button _ok = new() { IsDefault = true, Classes = { "primary" } };
    private readonly Func<string, string, Task<WebsiteResult<WebsiteLogin>>>? _login;
    private bool _busy;

    /// <summary>The login, after a successful one.</summary>
    public WebsiteLogin? Result { get; private set; }

    /// <param name="login">Does the login (null for screenshots).</param>
    internal LoginWindow(string userName, Func<string, string, Task<WebsiteResult<WebsiteLogin>>>? login)
    {
        _login = login;
        Title = Loc.T("WebLoginTitle"); Width = 420; SizeToContent = SizeToContent.Height;
        CanResize = false; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Icon = AppIcons.Current;
        _user.Text = userName;
        _user.MaxLength = 100; _password.MaxLength = 200;
        _ok.Content = Loc.T("WebLoginGo");
        var cancel = new Button { Content = Loc.T("Cancel"), IsCancel = true };
        _ok.Click += (_, _) => Go();
        cancel.Click += (_, _) => Close();
        // same button bar as the other dialogs (style "dialogbar" in App.axaml)
        var bar = new Border
        {
            Classes = { "dialogbar" },
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { _ok, cancel } },
        };
        DockPanel.SetDock(bar, Dock.Bottom);
        var form = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = Loc.T("WebUser") }, _user,
                new TextBlock { Text = Loc.T("WebPassword"), Margin = new Avalonia.Thickness(0, 6, 0, 0) }, _password,
                _message,
                new TextBlock { Text = Loc.T("WebLoginNote"), TextWrapping = TextWrapping.Wrap, FontSize = 12, Classes = { "muted" }, Margin = new Avalonia.Thickness(0, 6, 0, 0) },
            },
        };
        Content = new DockPanel { Children = { bar, new Border { Padding = new Avalonia.Thickness(16), Child = form } } };
        Opened += (_, _) => { if (string.IsNullOrEmpty(_user.Text)) _user.Focus(); else _password.Focus(); };
        Closed += (_, _) => _password.Text = "";
    }

    /// <summary>Shows a text under the boxes (tools/SkinShots shows an error this way).</summary>
    internal void Say(string text)
    {
        _message.Text = text;
        _message.IsVisible = text.Length > 0;
    }

    private void Go()
    {
        if (_busy) return;
        var user = _user.Text?.Trim() ?? "";
        var password = _password.Text ?? "";
        if (user.Length == 0 || password.Length == 0) { Say(Loc.T("WebLoginEmpty")); return; }
        if (_login == null) return;
        SetBusy(true);
        Say(Loc.T("WebLoginBusy"));
        var login = _login;
        _ = Task.Run(async () =>
        {
            WebsiteResult<WebsiteLogin> r;
            try { r = await login(user, password).ConfigureAwait(false); }
            catch (Exception ex) { r = new WebsiteResult<WebsiteLogin>(null, WebsiteError.Unreachable, 0, "", ex.Message); }
            Dispatcher.UIThread.Post(() => Done(r));
        });
    }

    private void Done(WebsiteResult<WebsiteLogin> r)
    {
        SetBusy(false);
        if (!IsVisible) return;                                // closed meanwhile: the session has the result anyway
        if (r.Ok) { Result = r.Value; Close(); return; }
        Say(WebsiteTexts.Error(r.Error, r.RetryAfter));
        _password.SelectAll();
        _password.Focus();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _ok.IsEnabled = !busy; _user.IsEnabled = !busy; _password.IsEnabled = !busy;
    }

    public static async Task<WebsiteLogin?> Ask(Window owner, string userName, Func<string, string, Task<WebsiteResult<WebsiteLogin>>> login)
    {
        var w = new LoginWindow(userName, login);
        await w.ShowDialog(owner);
        return w.Result;
    }
}
