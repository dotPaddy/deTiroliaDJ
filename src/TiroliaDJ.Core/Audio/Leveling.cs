using System.Collections.Concurrent;
using System.Diagnostics;
using TiroliaDJ.Core.Library;

namespace TiroliaDJ.Core.Audio;

/// <summary>How the volume of different songs is evened out.</summary>
public enum LevelingMode
{
    /// <summary>No processing at all.</summary>
    Off = 0,
    /// <summary>Every song is measured once and played at the same loudness; a limiter prevents distortion.</summary>
    Normalize = 1,
    /// <summary>Continuous processing of the output (AGC, multiband compressor, limiter): the "radio sound".</summary>
    Realtime = 2,
}

public enum LoudnessOutcome { Measured, AlreadyKnown, Offline, Failed }

public static class LoudnessAnalyzer
{
    /// <summary>
    /// Makes sure the track has a loudness value: uses what is known (object, then library), otherwise measures the file
    /// and stores the result. Offline files are skipped without being marked; unreadable files are marked so they are not retried.
    /// </summary>
    public static LoudnessOutcome Process(LibraryDb? db, Track t, CancellationToken ct = default)
    {
        if (t.Lufs != null) return LoudnessOutcome.AlreadyKnown;
        if (db != null && t.Id > 0 && db.GetLoudness(t.Id) is { } stored)
        {
            t.Lufs = stored.Lufs; t.PeakDb = stored.PeakDb;
            return LoudnessOutcome.AlreadyKnown;
        }
        if (!File.Exists(t.Path)) return LoudnessOutcome.Offline;
        try
        {
            var r = LoudnessMeter.Analyze(t.Path, ct);
            t.Lufs = r.Lufs; t.PeakDb = r.PeakDb;
            if (db != null && t.Id > 0) db.SetLoudness(t.Id, r.Lufs, r.PeakDb);
            return LoudnessOutcome.Measured;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            t.Lufs = LibraryDb.LoudnessUnmeasurable;
            if (db != null && t.Id > 0) db.MarkLoudnessFailed(t.Id);
            return LoudnessOutcome.Failed;
        }
    }
}

/// <summary>
/// Turns a measured loudness into a playback gain, and measures songs in the background just before they are needed.
/// One low-priority worker thread, so playback is never starved on an old PC.
/// </summary>
public sealed class LoudnessNormalizer : IDisposable
{
    public const double DefaultTargetLufs = -16;     // common level for internet radio / streaming
    public const double MaxBoostDb = 12, MaxCutDb = 18;

    private readonly LibraryDb? _db;
    private readonly BlockingCollection<(Track Track, Action<float> Ready)> _jobs = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _worker;

    public double TargetLufs { get; set; } = DefaultTargetLufs;

    public LoudnessNormalizer(LibraryDb? db)
    {
        _db = db;
        _worker = new Thread(Work) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Loudness" };
        _worker.Start();
    }

    /// <summary>Linear gain that brings a song of the given loudness to the target; 1 when unknown or unusable.</summary>
    public float GainFor(double? lufs)
    {
        if (lufs is not { } l || l >= 900 || l < -60) return 1f;       // unknown, unmeasurable or practically silent
        double db = Math.Clamp(TargetLufs - l, -MaxCutDb, MaxBoostDb);
        return (float)Math.Pow(10, db / 20);
    }

    public float GainFor(Track t) => GainFor(t.Lufs);

    /// <summary>Queues a measurement; <paramref name="ready"/> is called on the worker thread with the final gain.</summary>
    public void Request(Track track, Action<float> ready)
    {
        if (!_jobs.IsAddingCompleted) _jobs.Add((track, ready));
    }

    private void Work()
    {
        try
        {
            foreach (var (track, ready) in _jobs.GetConsumingEnumerable(_cts.Token))
            {
                try
                {
                    var outcome = LoudnessAnalyzer.Process(_db, track, _cts.Token);
                    if (outcome is LoudnessOutcome.Measured or LoudnessOutcome.AlreadyKnown) ready(GainFor(track));
                }
                catch (OperationCanceledException) { return; }
                catch { /* a failing callback must not stop the worker */ }
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        _jobs.CompleteAdding();
        _cts.Cancel();
        _worker.Join(2000);
    }
}

/// <summary>
/// Measures all songs that have no loudness yet, in the background, only when started by the user. Results are saved per
/// song, so stopping (or closing the program, or shutting the PC down) loses nothing; it never restarts by itself.
/// </summary>
public sealed class LoudnessBatch
{
    private CancellationTokenSource? _cts;
    private Task? _task;
    private long _done, _skipped, _failed, _doneAudioMs, _processedAudioMs;
    private double _totalSeconds, _speedX;
    private int _total;
    private readonly Stopwatch _clock = new();

    public bool IsRunning { get; private set; }
    /// <summary>Songs to do when the run started.</summary>
    public int Total => _total;
    public int Done => (int)Interlocked.Read(ref _done);
    public int SkippedOffline => (int)Interlocked.Read(ref _skipped);
    public int Failed => (int)Interlocked.Read(ref _failed);
    /// <summary>Real measuring speed so far: seconds of music per second of work.</summary>
    public double SpeedX => _speedX;
    /// <summary>Raised on the worker thread when a run ends (finished or stopped), with the measured speed.</summary>
    public event Action<double>? Finished;

    public static TimeSpan Estimate(double audioSeconds, double speedX)
        => speedX <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(audioSeconds / speedX);

    /// <summary>Time left for this run, based on the speed measured so far (or the assumed speed at the very start).</summary>
    public TimeSpan Remaining(double assumedSpeedX)
    {
        double left = Math.Max(0, _totalSeconds - Interlocked.Read(ref _processedAudioMs) / 1000.0);
        return Estimate(left, _speedX > 0 ? _speedX : assumedSpeedX);
    }

    public void Start(LibraryDb db)
    {
        if (IsRunning) return;
        var stats = db.LoudnessStats();
        _total = stats.Unmeasured; _totalSeconds = stats.UnmeasuredSeconds;
        _done = _skipped = _failed = _doneAudioMs = _processedAudioMs = 0; _speedX = 0;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IsRunning = true;
        _clock.Restart();
        _task = Task.Factory.StartNew(() => Run(db, ct), TaskCreationOptions.LongRunning);
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _task?.Wait(5000); } catch { }
    }

    private void Run(LibraryDb db, CancellationToken ct)
    {
        Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
        try
        {
            long last = 0;
            while (!ct.IsCancellationRequested)
            {
                var batch = db.NextUnmeasured(last, 50);
                if (batch.Count == 0) break;
                foreach (var t in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    last = t.Id;
                    var outcome = LoudnessAnalyzer.Process(db, t, ct);
                    long ms = (long)(t.DurationSeconds * 1000);
                    Interlocked.Add(ref _processedAudioMs, ms);
                    switch (outcome)
                    {
                        case LoudnessOutcome.Measured:
                            Interlocked.Increment(ref _done); Interlocked.Add(ref _doneAudioMs, ms);
                            double secs = _clock.Elapsed.TotalSeconds;
                            if (secs > 0.5) _speedX = Interlocked.Read(ref _doneAudioMs) / 1000.0 / secs;
                            break;
                        case LoudnessOutcome.Offline: Interlocked.Increment(ref _skipped); break;
                        case LoudnessOutcome.Failed: Interlocked.Increment(ref _failed); break;
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _clock.Stop();
            double secs = _clock.Elapsed.TotalSeconds;
            if (secs > 0.01 && Interlocked.Read(ref _doneAudioMs) > 0) _speedX = Interlocked.Read(ref _doneAudioMs) / 1000.0 / secs;
            IsRunning = false;
            Finished?.Invoke(_speedX);
        }
    }
}
