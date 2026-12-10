using Avalonia;
using System;
using Avalonia.Media;
using TiroliaDJ.Core;

namespace TiroliaDJ.App;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // Last line of defence: whatever slips through ends up in the log, so it can be found afterwards.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Error($"Unhandled exception (terminating: {e.IsTerminating})", e.ExceptionObject as Exception);
            Log.Flush();                                       // the process may end right after this
        };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("Unobserved task exception", e.Exception);
            e.SetObserved();                                   // a forgotten background task must not take the app down
        };

        // Only one TiroliaDJ per data folder (H12): a second start brings the running one to the front and ends.
        using var instance = ClaimOrHandOver();
        if (instance is { Handed: true }) return;

        AppSettings.TakeOverOldDataFolder();                   // data from the SamClone days, before anything opens it
        AppSettings.KeepDataFolderPrivate();                   // Linux: settings, library and log are for this user alone
        Log.Info($"TiroliaDJ starts ({System.Runtime.InteropServices.RuntimeInformation.OSDescription}, " +
            $"{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}, .NET {Environment.Version})");

        try { BuildAvaloniaApp().StartWithClassicDesktopLifetime(args); }
        catch (Exception ex) { Log.Error("TiroliaDJ stopped because of an error", ex); Log.Flush(); throw; }
        Log.Info("TiroliaDJ closed");
        Log.Flush();
    }

    /// <summary>What the start-up found: this copy runs (holding <see cref="Instance"/>), or another one was asked to come forward.</summary>
    private sealed class Claim : IDisposable
    {
        public SingleInstance? Instance { get; init; }
        public bool Handed { get; init; }
        public void Dispose() => Instance?.Dispose();
    }

    private static Claim ClaimOrHandOver()
    {
        var name = SingleInstance.NameFor(AppSettings.Dir);
        SingleInstance? instance;
        try { instance = SingleInstance.TryAcquire(name); }
        catch (Exception ex)
        {
            // e.g. a copy started "as administrator" holds a lock this one may not even look at: rather run than not start
            Log.Warn("Could not check whether TiroliaDJ already runs; starting anyway", ex);
            return new Claim();
        }
        if (instance == null)
        {
            bool answered = SingleInstance.SignalExisting(name, TimeSpan.FromSeconds(3));
            Log.Info(answered ? "Started a second time: the running TiroliaDJ was brought to the front"
                              : "Started a second time, but the running TiroliaDJ did not answer (still starting, or hanging)");
            Log.Flush();
            return new Claim { Handed = true };
        }
        SingleInstance.Current = instance;
        instance.StartListening();
        return new Claim { Instance = instance };
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // one built-in font (Inter), so Windows and Linux Mint show the same widths and cut-offs
            .WithInterFont()
            .With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" })
            .LogToTrace();
}
