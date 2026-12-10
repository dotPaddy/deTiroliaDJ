using NAudio.Wave;

namespace TiroliaDJ.Core.Audio.Pulse;

/// <summary>
/// A sound output on Linux, behind NAudio's <see cref="IWavePlayer"/> so <see cref="AudioEngine"/> treats it exactly
/// like <see cref="WaveOutEvent"/> on Windows. A pump thread reads 75 ms blocks from the chain and writes them to the
/// sound server, which blocks while its 150 ms buffer is full - the same rhythm and the same budget as on Windows
/// (DesiredLatency 150 = 2 x 75 ms), so the K5 decode buffers and the watchdog keep the same meaning.
/// </summary>
internal sealed class PulseOut : IWavePlayer
{
    /// <summary>The server-side buffer; a device loss is heard at worst this much later.</summary>
    internal const int LatencyMilliseconds = 150;
    internal const int BlockMilliseconds = LatencyMilliseconds / 2;

    private readonly string? _device;
    private readonly string _streamName;
    private readonly Func<WaveFormat, IPulseStream> _open;
    private IWaveProvider? _provider;
    private IPulseStream? _stream;
    private Thread? _pump;
    private volatile bool _stop;
    private volatile bool _disposed;

    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    /// <param name="device">The internal sink name; null plays on the server's default device.</param>
    /// <param name="streamName">Shown in the system's volume panel ("TiroliaDJ on air", "TiroliaDJ headphones").</param>
    /// <param name="open">Tests replace the real sound server.</param>
    public PulseOut(string? device, string streamName, Func<WaveFormat, IPulseStream>? open = null)
    {
        _device = device;
        _streamName = streamName;
        _open = open ?? (f => new PulseSimpleStream(playback: true, _device, _streamName, f.Channels,
            (uint)(f.AverageBytesPerSecond * LatencyMilliseconds / 1000)));
    }

    /// <summary>Opens the device (the engine relies on a refused device throwing here, not later on the pump thread).</summary>
    public void Init(IWaveProvider waveProvider)
    {
        if (_provider != null) throw new InvalidOperationException("Init is called once.");
        _stream = _open(waveProvider.WaveFormat);           // IeeeFloat from the engine's gate; pa_simple converts if a device cannot
        _provider = waveProvider;
    }

    public void Play()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_provider == null || _stream == null) throw new InvalidOperationException("Init comes first.");
        if (_pump != null) return;
        _pump = new Thread(Pump) { IsBackground = true, Name = _streamName, Priority = ThreadPriority.AboveNormal };
        _pump.Start();
    }

    private void Pump()
    {
        var provider = _provider!; var stream = _stream!;
        Exception? error = null;
        try
        {
            int block = provider.WaveFormat.AverageBytesPerSecond * BlockMilliseconds / 1000;
            block -= block % Math.Max(1, provider.WaveFormat.BlockAlign);
            var buf = new byte[block];
            while (!_stop)
            {
                int n = provider.Read(buf, 0, buf.Length);   // the gate: never blocks for long, silence when closed
                if (n <= 0) break;                           // a provider that ends, ends the output (like WaveOutEvent)
                stream.Write(buf, n);                        // blocks while the server's buffer is full: this paces the loop
            }
        }
        catch (Exception ex) { if (!_stop) error = ex; }     // after Stop(), a torn-down stream is expected
        finally
        {
            stream.Dispose();                                // the pump owns the handle: never freed while a write runs
            try { PlaybackStopped?.Invoke(this, new StoppedEventArgs(error)); } catch { }
        }
    }

    public void Stop() => _stop = true;

    /// <summary>Not used by the engine (decks pause, outputs do not).</summary>
    public void Pause() { }

    public PlaybackState PlaybackState =>
        !_disposed && _pump is { IsAlive: true } ? PlaybackState.Playing : PlaybackState.Stopped;

    /// <summary>The chain applies the master volume itself; a per-output volume would apply it twice.</summary>
    public float Volume { get => 1f; set { } }

    public WaveFormat OutputWaveFormat => _provider?.WaveFormat ?? TrackReader.MasterFormat;

    public void Dispose()
    {
        _disposed = true;      // a later Play() throws instead of silently doing nothing
        _stop = true;
        var pump = _pump;
        if (pump != null)
        {
            if (!pump.Join(1500)) return;                   // hung in a dead server: abandon; the pump still owns the handle
            _pump = null;
            _stream = null;                                 // the pump freed it; a second Dispose must not free it again
        }
        else { _stream?.Dispose(); _stream = null; }        // opened but never played
    }
}
