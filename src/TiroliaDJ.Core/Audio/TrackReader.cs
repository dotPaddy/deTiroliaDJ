using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace TiroliaDJ.Core.Audio;

/// <summary>Opens an audio file and exposes it as 44.1 kHz stereo float samples.</summary>
public sealed class TrackReader : ITrackReader
{
    public static readonly WaveFormat MasterFormat = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);

    private readonly WaveStream _stream;
    private ISampleProvider _chain;
    private long _framesRead;
    private double _startOffset;

    public double DurationSeconds { get; }
    public double PositionSeconds => _startOffset + (double)_framesRead / MasterFormat.SampleRate;

    public TrackReader(string path)
    {
        _stream = Open(path);
        DurationSeconds = _stream.TotalTime.TotalSeconds;
        _chain = BuildChain();
    }

    private static WaveStream Open(string path)
    {
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        switch (ext)
        {
            case ".mp3":
                return new Mp3FileReaderBase(path, wf => new NLayer.NAudioSupport.Mp3FrameDecompressor(wf));
            case ".ogg":
                return new NAudio.Vorbis.VorbisWaveReader(path);
            case ".wav":
                return new WaveFileReader(path);
            default:
                if (OperatingSystem.IsWindows())
                    return new MediaFoundationReader(path); // flac, aac, m4a, wma ...
                throw new NotSupportedException($"Unsupported audio format: {ext}");
        }
    }

    private ISampleProvider BuildChain()
    {
        ISampleProvider sp = _stream.ToSampleProvider();
        if (sp.WaveFormat.Channels == 1) sp = new MonoToStereoSampleProvider(sp);
        else if (sp.WaveFormat.Channels > 2) sp = new MultiplexingSampleProvider(new[] { sp }, 2);
        if (sp.WaveFormat.SampleRate != MasterFormat.SampleRate)
            sp = new WdlResamplingSampleProvider(sp, MasterFormat.SampleRate);
        return sp;
    }

    /// <summary>Reads interleaved stereo float samples; returns the number of samples read.</summary>
    public int Read(float[] buffer, int offset, int count)
    {
        int n = _chain.Read(buffer, offset, count);
        _framesRead += n / 2;
        return n;
    }

    public void Seek(double seconds)
    {
        seconds = Math.Clamp(seconds, 0, Math.Max(0, DurationSeconds));
        _stream.CurrentTime = TimeSpan.FromSeconds(seconds);
        _chain = BuildChain(); // flush resampler state
        _startOffset = seconds;
        _framesRead = 0;
    }

    public void Dispose() => _stream.Dispose();
}
