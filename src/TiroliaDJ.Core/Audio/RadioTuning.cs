namespace TiroliaDJ.Core.Audio;

/// <summary>
/// The adjustable values of the "radio sound" (<see cref="RadioProcessor"/>): the AGC loudness target and, per band,
/// the compressor's threshold, ratio and band gain. The three strengths are presets of this
/// (<see cref="FromStrength"/>); the advanced panel in the settings lets a DJ start from a preset and shift the
/// values. Attack and release stay fixed per band on purpose: those are the knobs that ruin the sound in ways that
/// are hard to hear coming, and the fixed ones are chosen per band (slow bass, fast treble).
/// </summary>
public sealed class RadioTuning
{
    /// <summary>Average level the AGC steers towards (RMS dBFS).</summary>
    public float AgcTargetDb { get; set; } = -18f;

    public float BassThresholdDb { get; set; } = -26f;
    public float BassRatio { get; set; } = 3f;
    public float BassGainDb { get; set; } = 8.5f;

    public float MidThresholdDb { get; set; } = -25f;
    public float MidRatio { get; set; } = 3f;
    public float MidGainDb { get; set; } = 8f;

    public float TrebleThresholdDb { get; set; } = -26f;
    public float TrebleRatio { get; set; } = 3f;
    public float TrebleGainDb { get; set; } = 9f;

    /// <summary>The preset behind a strength; the values the old fixed presets produced, band offsets included.</summary>
    public static RadioTuning FromStrength(RadioStrength s) => s switch
    {
        RadioStrength.Mild => new RadioTuning
        {
            AgcTargetDb = -20f,
            BassThresholdDb = -22f, BassRatio = 2f, BassGainDb = 4.5f,
            MidThresholdDb = -21f, MidRatio = 2f, MidGainDb = 4f,
            TrebleThresholdDb = -22f, TrebleRatio = 2f, TrebleGainDb = 5f,
        },
        RadioStrength.Strong => new RadioTuning
        {
            AgcTargetDb = -16f,
            BassThresholdDb = -30f, BassRatio = 4f, BassGainDb = 12.5f,
            MidThresholdDb = -29f, MidRatio = 4f, MidGainDb = 12f,
            TrebleThresholdDb = -30f, TrebleRatio = 4f, TrebleGainDb = 13f,
        },
        _ => new RadioTuning(),                                  // Normal: the property defaults above
    };

    public RadioTuning Clone() => (RadioTuning)MemberwiseClone();

    /// <summary>True when every value matches (within a hundredth of a dB); used to show "(adjusted)" honestly.</summary>
    public bool SameAs(RadioTuning other)
    {
        static bool Eq(float a, float b) => MathF.Abs(a - b) < 0.01f;
        return Eq(AgcTargetDb, other.AgcTargetDb)
            && Eq(BassThresholdDb, other.BassThresholdDb) && Eq(BassRatio, other.BassRatio) && Eq(BassGainDb, other.BassGainDb)
            && Eq(MidThresholdDb, other.MidThresholdDb) && Eq(MidRatio, other.MidRatio) && Eq(MidGainDb, other.MidGainDb)
            && Eq(TrebleThresholdDb, other.TrebleThresholdDb) && Eq(TrebleRatio, other.TrebleRatio) && Eq(TrebleGainDb, other.TrebleGainDb);
    }
}
