using NAudio.Wave;

namespace TiroliaDJ.Core.Audio;

/// <summary>
/// Stands between one sound output and the shared audio chain. When the output is replaced, its gate is closed and it
/// gets silence from then on, so an old output that is still winding down (or hangs in its driver) can never read the
/// decks, levelling and microphone at the same time as its successor.
/// </summary>
internal sealed class OutputGate : ISampleProvider
{
    private readonly ISampleProvider _inner;
    private readonly object _lock = new();
    private volatile bool _open = true;

    public OutputGate(ISampleProvider inner) => _inner = inner;
    public WaveFormat WaveFormat => _inner.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        lock (_lock)
        {
            if (_open) return _inner.Read(buffer, offset, count);
        }
        AudioBuf.Clear(buffer, offset, count);
        return count;
    }

    /// <summary>
    /// No more reads from the chain. Waits briefly for a read in progress to finish; a read that hangs (a dead network
    /// share) is not waited for, so the caller is never blocked for long.
    /// </summary>
    public void Close()
    {
        _open = false;
        if (Monitor.TryEnter(_lock, 200)) Monitor.Exit(_lock);
    }
}
