namespace TiroliaDJ.Core.Audio;

/// <summary>What <see cref="OutputRecovery"/> needs from the sound outputs (the audio engine; a fake in the tests).</summary>
public interface IOutputControl
{
    /// <summary>The on-air output runs, on whatever device.</summary>
    bool MainIsOpen { get; }
    /// <summary>The on-air output runs on this device ("" = the system's standard device).</summary>
    bool MainOpenOn(string device);
    bool CueOpenOn(string device);
    /// <summary>A device with this name is connected ("" = any output device exists).</summary>
    bool Available(string device);
    /// <summary>Opens the on-air output on this device. A running output stays as it is if this fails.</summary>
    bool TryStartMain(string device);
    /// <summary>Opens the headphones output on this device. Never falls back to another device.</summary>
    bool TryStartCue(string device);
}

public enum OutputState
{
    /// <summary>Speakers and headphones run on the chosen devices.</summary>
    OnChosen,
    /// <summary>The chosen speaker device is missing or failing: the music runs on the standard device.</summary>
    MainOnStandard,
    /// <summary>The speakers are fine, the chosen headphones are missing: previewing waits for them.</summary>
    CueMissing,
    /// <summary>No output at all: nothing is heard and the stream gets nothing.</summary>
    NoOutput,
}

/// <summary>
/// Decides how the sound outputs come back after a device disappears or fails, and how they return to the chosen
/// devices. Rules:
/// <list type="bullet">
/// <item>The speaker output feeds the stream, so it comes back at once: on the chosen device, or else on the standard device.</item>
/// <item>A working output is never given up for an attempt that fails (the engine opens the new device before it closes the old one).</item>
/// <item>A device that fails right after opening, or drops three times within ten minutes, is left alone for a while (30 s, doubling up
/// to 5 minutes), so a half-dead device or a bad cable cannot keep the station silent by being reopened over and over. This holds for the
/// chosen device, the standard device and the headphones alike.</item>
/// <item>Choosing another device in the settings, or a device that is plugged in again after a single loss, gets a fresh chance.</item>
/// <item>The headphones never fall back to the standard device: that is often the mixing desk, and a preview must never reach the air.</item>
/// </list>
/// </summary>
public sealed class OutputRecovery
{
    public static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);
    /// <summary>Lost again within this time after opening: count it as a failed attempt.</summary>
    public static readonly TimeSpan QuickFailure = TimeSpan.FromSeconds(15);
    /// <summary>This many losses within <see cref="LossWindow"/> also count as a failing device.</summary>
    public const int LossesInWindow = 3;
    public static readonly TimeSpan LossWindow = TimeSpan.FromMinutes(10);

    /// <summary>When a path (chosen speakers, standard speakers, headphones) may be tried again.</summary>
    private sealed class Retry
    {
        private readonly List<DateTime> _losses = new();
        private TimeSpan _wait = FirstBackoff;
        public DateTime Next = DateTime.MinValue;
        public DateTime OpenedAt = DateTime.MinValue;

        public bool Allowed(DateTime now) => now >= Next;
        public void Failed(DateTime now) { Next = now + _wait; _wait = TimeSpan.FromTicks(Math.Min(_wait.Ticks * 2, MaxBackoff.Ticks)); }
        public int RecentLosses(DateTime now) { _losses.RemoveAll(t => now - t > LossWindow); return _losses.Count; }

        public void Lost(DateTime now)
        {
            _losses.Add(now);
            if (now - OpenedAt < QuickFailure || RecentLosses(now) >= LossesInWindow) Failed(now);
            else _wait = FirstBackoff;                     // it had worked for a while: a normal loss, back at once
        }

        /// <summary>A fresh chance (another device chosen, or plugged in again); the loss history stays unless forgotten.</summary>
        public void Reset(bool forgetLosses) { Next = DateTime.MinValue; _wait = FirstBackoff; if (forgetLosses) _losses.Clear(); }
    }

    private enum MainOn { Closed, Chosen, Standard }

    private readonly IOutputControl _out;
    private readonly Func<DateTime> _now;
    private readonly Retry _chosenMain = new(), _standardMain = new(), _cue = new();
    private MainOn _mainOn = MainOn.Closed;
    private bool _mainWasHere, _cueWasHere;
    private string _main = "", _cue_ = "";

    public OutputRecovery(IOutputControl outputs, Func<DateTime>? clock = null)
    {
        _out = outputs;
        _now = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>The speaker device chosen in the settings ("" = standard device). Choosing another one gives it a fresh chance.</summary>
    public string Main
    {
        get => _main;
        set { if (value != _main) { _main = value ?? ""; _chosenMain.Reset(forgetLosses: true); } }
    }

    /// <summary>The headphones device chosen in the settings ("" = standard device).</summary>
    public string Cue
    {
        get => _cue_;
        set { if (value != _cue_) { _cue_ = value ?? ""; _cue.Reset(forgetLosses: true); } }
    }

    // A chosen device that is not connected does not count, even if Windows plays on the standard device instead.
    // "No headphones" (AudioEngine.NoDevice) is a valid choice that needs no connected device: it is satisfied
    // by a CLOSED cue output, and TryStartCue "opens" it by closing.
    public bool MainOnChosen => _out.MainOpenOn(Main) && (Main == "" || _out.Available(Main));
    public bool CueOnChosen => _out.CueOpenOn(Cue) && (Cue == "" || Cue == AudioEngine.NoDevice || _out.Available(Cue));

    public OutputState State =>
        !_out.MainIsOpen ? OutputState.NoOutput :
        !MainOnChosen ? OutputState.MainOnStandard :
        !CueOnChosen ? OutputState.CueMissing : OutputState.OnChosen;

    /// <summary>An output stopped by itself. A device that keeps failing is left alone for a while.</summary>
    public void Lost(bool main)
    {
        var now = _now();
        if (!main) { _cue.Lost(now); return; }
        if (_mainOn == MainOn.Chosen) _chosenMain.Lost(now);
        else if (_mainOn == MainOn.Standard) _standardMain.Lost(now);
        _mainOn = MainOn.Closed;
    }

    /// <summary>One step towards the chosen devices. Returns the state afterwards and whether an output was (re)opened.</summary>
    public (OutputState State, bool Changed) Step()
    {
        var now = _now();
        bool changed = false;

        bool mainHere = Main == "" || _out.Available(Main);
        bool cueHere = Cue == "" || Cue == AudioEngine.NoDevice || _out.Available(Cue);
        // plugged in again: a fresh chance, unless it has been dropping out again and again (a bad cable)
        if (mainHere && !_mainWasHere && _chosenMain.RecentLosses(now) < LossesInWindow) _chosenMain.Reset(forgetLosses: false);
        if (cueHere && !_cueWasHere && _cue.RecentLosses(now) < LossesInWindow) _cue.Reset(forgetLosses: false);
        _mainWasHere = mainHere; _cueWasHere = cueHere;

        if (!MainOnChosen)
        {
            if (mainHere && _chosenMain.Allowed(now))
            {
                if (_out.TryStartMain(Main) && MainOnChosen) { changed = true; _mainOn = MainOn.Chosen; _chosenMain.OpenedAt = now; }
                else _chosenMain.Failed(now);
            }
            // the standard device keeps the station on air
            if (!_out.MainIsOpen && _standardMain.Allowed(now))
            {
                if (_out.TryStartMain("")) { changed = true; _mainOn = MainOn.Standard; _standardMain.OpenedAt = now; }
                else _standardMain.Failed(now);
            }
        }
        else if (_mainOn == MainOn.Closed) _mainOn = MainOn.Chosen;          // opened elsewhere (start-up through Start)

        if (_out.MainIsOpen && !CueOnChosen && cueHere && _cue.Allowed(now))
        {
            if (_out.TryStartCue(Cue)) { changed = true; _cue.OpenedAt = now; }
            else _cue.Failed(now);
        }

        return (State, changed);
    }
}
