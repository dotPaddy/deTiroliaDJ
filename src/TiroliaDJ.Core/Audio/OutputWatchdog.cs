namespace TiroliaDJ.Core.Audio;

/// <summary>
/// Notices when the sound output stops asking for audio without saying so (a driver that hangs, a device that
/// vanishes without an error). The output thread calls <see cref="ReadStarted"/> and <see cref="ReadFinished"/> around
/// every read; the engine's timer calls <see cref="Stalled"/>, which reports a stall once until the output is restarted.
/// A read that is still running (a slow disk or network share) is not a dead output and is not reported.
/// </summary>
internal sealed class OutputWatchdog
{
    private long _lastRead;
    private volatile bool _armed, _reported, _reading;

    /// <summary>The output (re)started: start watching from now.</summary>
    public void Start(long now) { Volatile.Write(ref _lastRead, now); _reported = false; _reading = false; _armed = true; }

    /// <summary>The output was closed on purpose: stop watching.</summary>
    public void Stop() => _armed = false;

    public void ReadStarted(long now) { Volatile.Write(ref _lastRead, now); _reading = true; }
    public void ReadFinished(long now) { Volatile.Write(ref _lastRead, now); _reading = false; }

    /// <summary>For tests and callers that only mark activity.</summary>
    public void Touch(long now) => Volatile.Write(ref _lastRead, now);

    /// <summary>True once when nothing was read for longer than <paramref name="limitMs"/> while armed and not reading.</summary>
    public bool Stalled(long now, long limitMs)
    {
        if (!_armed || _reported || _reading) return false;
        if (now - Volatile.Read(ref _lastRead) <= limitMs) return false;
        _reported = true;
        return true;
    }
}
