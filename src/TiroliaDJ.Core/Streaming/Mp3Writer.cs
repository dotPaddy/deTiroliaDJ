using System.Runtime.InteropServices;

namespace TiroliaDJ.Core.Streaming;

/// <summary>
/// Turns the master signal (16-bit stereo PCM) into MP3 for the stream. On Windows this is NAudio.Lame with its
/// bundled libmp3lame DLLs; on Linux it is the system's <c>libmp3lame.so.0</c> (the package <c>libmp3lame0</c>,
/// usually already there on Mint). Neither owns the network stream: the connection is closed by the caller.
/// </summary>
internal interface IMp3Writer : IDisposable
{
    void Write(byte[] pcm, int offset, int count);
}

internal static class Mp3Writer
{
    public static IMp3Writer Create(Stream output, int sampleRate, int channels, int kiloBitsPerSecond)
    {
        if (OperatingSystem.IsWindows())
            return new WindowsWriter(output, sampleRate, channels, kiloBitsPerSecond);
        return new LameWriter(output, sampleRate, channels, kiloBitsPerSecond);
    }

    /// <summary>
    /// Whether the encoder can run here at all, checked BEFORE connecting: a missing package must not greet the
    /// streaming server with a fresh handshake every retry. Deliberately not cached, so installing libmp3lame0
    /// while TiroliaDJ runs helps at the next attempt.
    /// </summary>
    public static bool Available()
    {
        if (OperatingSystem.IsWindows()) return true;             // NAudio.Lame brings its own DLLs
        try
        {
            var h = LameWriter.Lame.lame_init();
            if (h != IntPtr.Zero) LameWriter.Lame.lame_close(h);
            return h != IntPtr.Zero;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    private sealed class WindowsWriter : IMp3Writer
    {
        private readonly NAudio.Lame.LameMP3FileWriter _inner;
        public WindowsWriter(Stream output, int rate, int channels, int kbps) =>
            _inner = new NAudio.Lame.LameMP3FileWriter(output, new NAudio.Wave.WaveFormat(rate, 16, channels), kbps);
        public void Write(byte[] pcm, int offset, int count) => _inner.Write(pcm, offset, count);
        public void Dispose()
        {
            // the last frames go to a connection that is usually already gone when the stream stops; a failure here
            // must not hide the error that ended the stream (as in LameWriter.Dispose)
            try { _inner.Dispose(); } catch (Exception) { }
        }
    }

    /// <summary>The LAME encoder itself. CBR at the chosen bitrate, no VBR tag: a stream has no file header to come back to.</summary>
    internal sealed class LameWriter : IMp3Writer
    {
        private readonly Stream _output;
        private readonly int _channels;
        private IntPtr _lame;
        private short[] _pcm = new short[8192];
        private byte[] _mp3 = new byte[16384];

        public LameWriter(Stream output, int rate, int channels, int kbps)
        {
            _output = output;
            _channels = channels;
            _lame = Lame.lame_init();
            if (_lame == IntPtr.Zero) throw new IOException("The MP3 encoder (libmp3lame) could not start.");
            try
            {
                Lame.lame_set_in_samplerate(_lame, rate);
                Lame.lame_set_out_samplerate(_lame, rate);           // a stream never resamples behind the DJ's back
                Lame.lame_set_num_channels(_lame, channels);
                Lame.lame_set_brate(_lame, kbps);
                Lame.lame_set_mode(_lame, channels == 1 ? 3 : 1);    // mono / joint stereo
                Lame.lame_set_quality(_lame, 2);
                Lame.lame_set_bWriteVbrTag(_lame, 0);
                if (Lame.lame_init_params(_lame) < 0) throw new IOException("The MP3 encoder refused these settings.");
            }
            catch { Close(); throw; }
        }

        public void Write(byte[] pcm, int offset, int count)
        {
            int samples = count / 2;                                 // 16-bit little endian, interleaved
            int frames = samples / _channels;
            if (frames == 0) return;
            if (_pcm.Length < samples) _pcm = new short[samples];
            Buffer.BlockCopy(pcm, offset, _pcm, 0, frames * _channels * 2);
            int needed = count + 7200;                               // LAME's own worst-case rule
            if (_mp3.Length < needed) _mp3 = new byte[needed];
            int n = _channels == 2
                ? Lame.lame_encode_buffer_interleaved(_lame, _pcm, frames, _mp3, _mp3.Length)
                : Lame.lame_encode_buffer(_lame, _pcm, _pcm, frames, _mp3, _mp3.Length);
            if (n < 0) throw new IOException($"The MP3 encoder failed (code {n}).");
            if (n > 0) _output.Write(_mp3, 0, n);
        }

        public void Dispose()
        {
            if (_lame == IntPtr.Zero) return;
            try
            {
                int n = Lame.lame_encode_flush(_lame, _mp3, _mp3.Length);
                if (n > 0) _output.Write(_mp3, 0, n);
            }
            catch { /* the connection is usually already gone when the stream stops */ }
            finally { Close(); }
        }

        private void Close()
        {
            var h = Interlocked.Exchange(ref _lame, IntPtr.Zero);
            if (h != IntPtr.Zero) Lame.lame_close(h);
        }

        internal static class Lame
        {
            private const string Lib = "libmp3lame.so.0";
            [DllImport(Lib)] public static extern IntPtr lame_init();
            [DllImport(Lib)] public static extern int lame_set_in_samplerate(IntPtr gf, int rate);
            [DllImport(Lib)] public static extern int lame_set_out_samplerate(IntPtr gf, int rate);
            [DllImport(Lib)] public static extern int lame_set_num_channels(IntPtr gf, int channels);
            [DllImport(Lib)] public static extern int lame_set_brate(IntPtr gf, int kbps);
            [DllImport(Lib)] public static extern int lame_set_mode(IntPtr gf, int mode);
            [DllImport(Lib)] public static extern int lame_set_quality(IntPtr gf, int quality);
            [DllImport(Lib)] public static extern int lame_set_bWriteVbrTag(IntPtr gf, int onOff);
            [DllImport(Lib)] public static extern int lame_init_params(IntPtr gf);
            [DllImport(Lib)] public static extern int lame_encode_buffer_interleaved(IntPtr gf, short[] pcm, int frames, byte[] mp3, int size);
            [DllImport(Lib)] public static extern int lame_encode_buffer(IntPtr gf, short[] left, short[] right, int frames, byte[] mp3, int size);
            [DllImport(Lib)] public static extern int lame_encode_flush(IntPtr gf, byte[] mp3, int size);
            [DllImport(Lib)] public static extern int lame_close(IntPtr gf);
        }
    }
}
