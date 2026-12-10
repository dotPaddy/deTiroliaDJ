namespace TiroliaDJ.Core.Audio;

/// <summary>
/// Copy and clear helpers for audio buffers that are safe for the buffers NAudio hands to an output.
///
/// NAudio's output path gives a "float[]" that is really a byte[] viewed as floats (WaveBuffer). Indexing it works, but
/// Array.Copy / Array.Clear / Array.Fill look at the REAL array type and treat it as bytes: Array.Copy then turns every
/// byte into a number from 0 to 255, and Array.Clear clears only a quarter. That once turned the stream into a
/// constant full-scale tone whenever the microphone was on. Always use these helpers (plain loops) on such buffers.
/// </summary>
public static class AudioBuf
{
    public static void Copy(float[] source, int sourceOffset, float[] destination, int destinationOffset, int count)
    {
        for (int i = 0; i < count; i++) destination[destinationOffset + i] = source[sourceOffset + i];
    }

    public static void Clear(float[] buffer, int offset, int count)
    {
        for (int i = 0; i < count; i++) buffer[offset + i] = 0f;
    }
}
