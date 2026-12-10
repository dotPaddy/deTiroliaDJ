using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using TiroliaDJ.Core;
using TiroliaDJ.Core.Library;

namespace TiroliaDJ.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var settings = AppSettings.Load();
        SkinManager.Apply(settings.Skin);
        AppIcons.Apply(settings.AppIcon);
        Loc.I.SetLanguage(settings.Language);                              // the library question below may come first
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // a second start of TiroliaDJ asks this one to come to the front (H12)
            if (SingleInstance.Current is { } instance)
                instance.ShowRequested += () => Dispatcher.UIThread.Post(() => BringToFront(desktop));

            var path = LibraryFile.DefaultPath;
            LibraryDb? db = null; Exception? error = null;
            try { db = new LibraryDb(path); } catch (Exception ex) { error = ex; }
            if (db != null) desktop.MainWindow = new MainWindow(db);
            else
            {
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;      // closing the question must not end the app by itself
                _ = SolveLibraryProblem(desktop, path, error!);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Shows the main window (or the question that comes before it) on top, also when it was minimised.</summary>
    private static void BringToFront(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var w = desktop.MainWindow ?? desktop.Windows.LastOrDefault();
        if (w == null) return;                                            // still starting: nothing to show yet
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Show();
        w.Activate();
        w.Topmost = true; w.Topmost = false;                              // on top of other programs, then back to normal
    }

    /// <summary>
    /// The library could not be opened: explain why and let the DJ choose, instead of a program that
    /// does not start. A library file is never deleted, only set aside next to the original. Whatever goes wrong in
    /// here ends the app: a process without a window would keep the single-instance lock (H12), and every later start
    /// would only "bring it to the front".
    /// </summary>
    private static async Task SolveLibraryProblem(IClassicDesktopStyleApplicationLifetime desktop, string path, Exception error)
    {
        try { await AskUntilSolved(desktop, path, error); }
        catch (Exception ex)
        {
            Log.Error("Solving the library problem failed; TiroliaDJ closes", ex);
            Log.Flush();
            desktop.Shutdown();
        }
    }

    private static async Task AskUntilSolved(IClassicDesktopStyleApplicationLifetime desktop, string path, Exception error)
    {
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // a backup that did not open is not offered again
        while (true)
        {
            var problem = LibraryFile.Classify(error);
            Log.Error($"The library {path} could not be opened ({problem})", error);
            (string Path, DateTime Made)? backup = problem == LibraryProblem.Locked ? null
                : LibraryFile.Backups(path).Where(b => !tried.Contains(b.Path)).Select(b => ((string, DateTime)?)b).FirstOrDefault();

            // Locked: wait for the other program. Anything else: there is always a way out (a backup, or start empty).
            var choices = new List<(string Text, string Id)>();
            string message;
            if (problem == LibraryProblem.Locked)
            {
                message = Loc.T("LibLocked", path, error.Message);
                choices.Add((Loc.T("TryAgain"), "retry"));
            }
            else
            {
                message = (problem == LibraryProblem.Damaged ? Loc.T("LibDamaged", path) : Loc.T("LibUnreadable", path, error.Message)) + "\n\n" +
                          (backup is { } b ? Loc.T("LibDamagedBackup", b.Made.ToString("g")) : Loc.T("LibDamagedNoBackup"));
                if (problem == LibraryProblem.Unreadable) choices.Add((Loc.T("TryAgain"), "retry"));   // e.g. a network folder that comes back
                if (backup != null) choices.Add((Loc.T("LibRestoreBackup"), "restore"));
                choices.Add((Loc.T("LibStartEmpty"), "empty"));
            }
            choices.Add((Loc.T("Quit"), "quit"));

            int pick = await ConfirmWindow.Choose(null, Loc.T("LibProblemTitle"), message,
                                                  choices.Select(c => c.Text).ToList(), primary: 0, cancel: choices.Count - 1);
            var choice = choices[pick].Id;
            if (choice == "quit") { desktop.Shutdown(); return; }

            LibraryDb db;
            try
            {
                if (choice is "restore" or "empty")
                {
                    var aside = LibraryFile.SetAside(path, DateTime.Now);
                    if (aside.Length > 0) Log.Warn($"Library set aside as {aside}");
                    if (choice == "restore")
                    {
                        tried.Add(backup!.Value.Path);
                        LibraryFile.Restore(path, backup.Value.Path);
                        Log.Info($"Library restored from {backup.Value.Path}");
                    }
                }
                db = new LibraryDb(path);
            }
            catch (Exception ex) { error = ex; continue; }               // still no luck: explain again

            // outside the catch above: a main window that fails is not a library problem (it ends up in the log)
            var main = new MainWindow(db);
            desktop.MainWindow = main;
            desktop.ShutdownMode = ShutdownMode.OnLastWindowClose;
            main.Show();
            return;
        }
    }
}
