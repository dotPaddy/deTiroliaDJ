namespace TiroliaDJ.Core.Audio;

/// <summary>
/// The envelope that turns the music down and brings it back ("ducking"), shared by the microphone and the jingles so
/// both move the music in the same way: a straight line in gain, down in <c>attackStep</c> per frame and back up in
/// <c>releaseStep</c> per frame, never past the target. Where both duck at once the caller takes the deeper of the two
/// (<see cref="Math.Min(float, float)"/>), so they never stack into a pumping double dip.
/// </summary>
internal static class Ducking
{
    /// <summary>One frame towards <paramref name="target"/> (1 = music at full volume).</summary>
    public static float Step(float current, float target, float attackStep, float releaseStep) =>
        current > target ? Math.Max(target, current - attackStep)
      : current < target ? Math.Min(target, current + releaseStep)
      : current;

    /// <summary>The linear gain for "this many dB down" (0 dB = 1).</summary>
    public static float Linear(float dbDown) => (float)Math.Pow(10, -Math.Max(0f, dbDown) / 20.0);
}
