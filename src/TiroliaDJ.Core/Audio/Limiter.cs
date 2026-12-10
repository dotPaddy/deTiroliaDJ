namespace TiroliaDJ.Core.Audio;

/// <summary>
/// Look-ahead peak limiter for interleaved stereo float audio. It delays the signal by a millisecond or so, so it can
/// turn the gain down just before a loud peak arrives and bring it back slowly afterwards. Prevents the cracking that
/// happens when overlapping songs add up beyond full scale. Transparent below the ceiling.
/// </summary>
public sealed class Limiter
{
    private readonly float _ceiling, _attack, _release;
    private readonly int _look;
    private readonly float[] _delay;         // interleaved stereo frames waiting to be output
    private readonly float[] _need;          // gain each waiting frame requires so it stays under the ceiling
    private int _pos;
    private float _gain = 1f;

    public int LatencyFrames => _look;

    public Limiter(float ceiling = 0.98f, int lookaheadFrames = 64, double releaseSeconds = 0.08, int sampleRate = 44100)
    {
        _ceiling = ceiling; _look = lookaheadFrames;
        _delay = new float[_look * 2];
        _need = new float[_look];
        Array.Fill(_need, 1f);
        _attack = 0.08f;                                                    // reaches its target well inside the look-ahead
        _release = (float)(1 - Math.Exp(-1.0 / (releaseSeconds * sampleRate)));
    }

    public void Reset()
    {
        Array.Clear(_delay); Array.Fill(_need, 1f); _pos = 0; _gain = 1f;
    }

    public void Process(float[] buffer, int offset, int count)
    {
        for (int i = 0; i + 1 < count; i += 2)
        {
            float l = buffer[offset + i], r = buffer[offset + i + 1];
            if (!float.IsFinite(l)) l = 0;
            if (!float.IsFinite(r)) r = 0;
            float peak = Math.Max(Math.Abs(l), Math.Abs(r));

            // output the oldest frame, store the new one together with the gain it needs
            int p = _pos;
            float outL = _delay[2 * p], outR = _delay[2 * p + 1];
            _delay[2 * p] = l; _delay[2 * p + 1] = r;
            _need[p] = peak > _ceiling ? _ceiling / peak : 1f;
            _pos = (p + 1) % _look;

            // the gain must be low enough for every frame still waiting in the delay line
            float target = 1f;
            for (int k = 0; k < _look; k++) if (_need[k] < target) target = _need[k];

            _gain += (target - _gain) * (target < _gain ? _attack : _release);

            // final safety net: never exceed full scale
            buffer[offset + i] = Math.Clamp(outL * _gain, -1f, 1f);
            buffer[offset + i + 1] = Math.Clamp(outR * _gain, -1f, 1f);
        }
    }
}
