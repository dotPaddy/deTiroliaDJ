namespace TiroliaDJ.Core.Audio.Pulse;

/// <summary>
/// Records from a microphone on Linux, the counterpart of WaveInEvent in <see cref="MicCapture"/>:
/// mono 44.1 kHz, handed over in chunks of <see cref="MicCapture.ChunkMilliseconds"/>, which is what
/// <see cref="MicChannel"/> keeps room for. The server hands us float samples directly.
/// </summary>
internal sealed class PulseIn : IDisposable
{
    private const int Rate = 44100;
    internal const int ChunkFrames = Rate * MicCapture.ChunkMilliseconds / 1000;

    private readonly Func<IPulseStream> _open;
    private Thread? _pump;
    private volatile bool _stop;

    /// <summary>A chunk of microphone samples (buffer, frame count), on the recording thread. The buffer is reused.</summary>
    public event Action<float[], int>? Chunk;
    /// <summary>The stream was lost while recording (USB microphone unplugged). Raised once, on the recording thread.</summary>
    public event Action<string>? Failed;

    /// <param name="device">The internal source name; null records from the server's default input.</param>
    /// <param name="open">Tests replace the real sound server.</param>
    public PulseIn(string? device, Func<IPulseStream>? open = null) =>
        _open = open ?? (() => new PulseSimpleStream(playback: false, device, "TiroliaDJ microphone", channels: 1, ChunkFrames * sizeof(float)));

    /// <summary>Opens the device (throws when it refuses) and starts the recording thread.</summary>
    public void Start()
    {
        if (_pump != null) throw new InvalidOperationException("Already recording.");
        var stream = _open();
        _pump = new Thread(() => Pump(stream)) { IsBackground = true, Name = "TiroliaDJ microphone", Priority = ThreadPriority.AboveNormal };
        _pump.Start();
    }

    private void Pump(IPulseStream stream)
    {
        var bytes = new byte[ChunkFrames * sizeof(float)];
        var samples = new float[ChunkFrames];
        try
        {
            while (!_stop)
            {
                stream.Read(bytes, bytes.Length);            // blocks until a whole 20 ms chunk is there
                if (_stop) break;
                Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
                Chunk?.Invoke(samples, ChunkFrames);
            }
        }
        catch (Exception ex) { if (!_stop) try { Failed?.Invoke(ex.Message); } catch { } }
        finally { stream.Dispose(); }                        // the pump owns the handle: never freed while a read runs
    }

    public void Dispose()
    {
        _stop = true;
        _pump?.Join(1500);                                   // a 20 ms read returns almost at once; a dead server is abandoned
        _pump = null;
    }
}
