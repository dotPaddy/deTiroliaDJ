namespace TiroliaDJ.Core.Audio;

public enum VuZone { Green, Amber, Red }

/// <summary>
/// What a level meter shows: in decibels instead of linear (linear makes everything below half volume
/// look like nothing, and jumps), rising at once to a peak and falling back slowly, so it reads calmly. Green up to
/// -9 dB, amber up to -3 dB, red above: the zones a DJ knows from a mixing desk.
/// </summary>
public sealed class VuMeter
{
    /// <summary>The bottom of the scale; quieter counts as silence.</summary>
    public const double FloorDb = -48;
    /// <summary>How fast it falls back after a peak.</summary>
    public const double FallDbPerSecond = 20;
    public const double AmberFromDb = -9, RedFromDb = -3;

    private double _db = FloorDb;

    public double Db => _db;
    /// <summary>How full the bar is: 0 at <see cref="FloorDb"/>, 1 at 0 dB (full scale).</summary>
    public double Fraction => (_db - FloorDb) / -FloorDb;
    public VuZone Zone => _db >= RedFromDb ? VuZone.Red : _db >= AmberFromDb ? VuZone.Amber : VuZone.Green;

    /// <summary>A new peak (linear, 0..1) after <paramref name="seconds"/> since the last one.</summary>
    public void Update(float peak, double seconds)
    {
        double db = peak > 0 && float.IsFinite(peak) ? 20 * Math.Log10(peak) : FloorDb;
        db = Math.Clamp(db, FloorDb, 0);
        _db = db >= _db ? db : Math.Max(db, _db - FallDbPerSecond * Math.Max(0, seconds));
    }
}
