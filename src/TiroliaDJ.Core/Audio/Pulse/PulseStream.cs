namespace TiroliaDJ.Core.Audio.Pulse;

/// <summary>One open, blocking sound-server stream. An interface so the pump loops can be tested without a sound server.</summary>
internal interface IPulseStream : IDisposable
{
    /// <summary>Writes exactly this many bytes; blocks while the server's buffer is full. Throws <see cref="IOException"/> when the stream is lost.</summary>
    void Write(byte[] data, int bytes);
    /// <summary>Fills the buffer completely; blocks until it is. Throws <see cref="IOException"/> when the stream is lost.</summary>
    void Read(byte[] data, int bytes);
}

/// <summary>The real stream: <c>pa_simple</c>, which blocks on its own private connection to the server.</summary>
internal sealed class PulseSimpleStream : IPulseStream
{
    private IntPtr _handle;

    /// <param name="playback">Playback or recording.</param>
    /// <param name="device">The internal device name; null is the server's default device.</param>
    /// <param name="streamName">Shown in the system's volume panel.</param>
    /// <param name="channels">1 or 2; the samples are 32-bit float, 44.1 kHz, like the rest of the chain.</param>
    /// <param name="bufferBytes">Playback: the server-side buffer (the latency). Recording: the chunk size handed back.</param>
    public PulseSimpleStream(bool playback, string? device, string streamName, int channels, uint bufferBytes)
    {
        var spec = new PulseApi.SampleSpec { Format = PulseApi.SampleFloat32Le, Rate = 44100, Channels = (byte)channels };
        var attr = PulseApi.BufferAttr.Default;
        if (playback) attr.TLength = bufferBytes; else attr.FragSize = bufferBytes;
        _handle = PulseApi.pa_simple_new(null, "TiroliaDJ", playback ? PulseApi.StreamPlayback : PulseApi.StreamRecord,
            device, streamName, in spec, IntPtr.Zero, in attr, out int error);
        if (_handle == IntPtr.Zero)
            throw new IOException($"The sound server refused the {(playback ? "output" : "recording")} stream: {PulseApi.ErrorText(error)}");
    }

    public void Write(byte[] data, int bytes)
    {
        if (PulseApi.pa_simple_write(_handle, data, (nuint)bytes, out int error) < 0)
            throw new IOException(PulseApi.ErrorText(error));
    }

    public void Read(byte[] data, int bytes)
    {
        if (PulseApi.pa_simple_read(_handle, data, (nuint)bytes, out int error) < 0)
            throw new IOException(PulseApi.ErrorText(error));
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero) PulseApi.pa_simple_free(h);
    }
}
