using System.Collections.Concurrent;
using TiroliaDJ.Core.Audio;

namespace TiroliaDJ.Core.Streaming;

public enum EncoderState { Stopped, Connecting, Live, Error }

/// <summary>Encodes the master bus to MP3 and pushes it to Icecast/Shoutcast, reconnecting on failure.</summary>
public sealed class StreamEncoder : IDisposable
{
    private readonly AudioEngine _engine;
    private BlockingCollection<byte[]>? _queue;
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private volatile StreamSettings _settings = new();
    private volatile string _nowPlaying = "";

    public EncoderState State { get; private set; } = EncoderState.Stopped;
    public string StatusText { get; private set; } = Loc.T("EncOffline");
    public event Action<EncoderState, string>? StatusChanged;

    public StreamEncoder(AudioEngine engine) => _engine = engine;

    private void SetStatus(EncoderState s, string text)
    {
        State = s; StatusText = text;
        StatusChanged?.Invoke(s, text);
    }

    public void Start(StreamSettings settings)
    {
        Stop();
        _settings = settings;
        _queue = new BlockingCollection<byte[]>(boundedCapacity: 400); // ~ several seconds of audio
        _cts = new CancellationTokenSource();
        _engine.MasterSamples += OnSamples;
        var ct = _cts.Token; var q = _queue;
        _worker = Task.Run(() => RunAsync(settings, q, ct));
    }

    public void Stop()
    {
        _engine.MasterSamples -= OnSamples;
        _cts?.Cancel();
        _queue?.CompleteAdding();
        try { _worker?.Wait(3000); } catch { }
        _cts?.Dispose(); _cts = null;
        _queue?.Dispose(); _queue = null;
        _worker = null;
        if (State != EncoderState.Stopped) SetStatus(EncoderState.Stopped, Loc.T("EncOffline"));
    }

    /// <summary>Called from the audio thread: convert to 16-bit PCM and hand off without blocking.</summary>
    private void OnSamples(float[] buf, int offset, int count)
    {
        var q = _queue;
        if (q == null || q.IsAddingCompleted || State == EncoderState.Connecting) return;
        var bytes = new byte[count * 2];
        for (int i = 0; i < count; i++)
        {
            float f = Math.Clamp(buf[offset + i], -1f, 1f);
            short v = (short)(f * 32767f);
            bytes[i * 2] = (byte)(v & 0xFF);
            bytes[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        try { q.TryAdd(bytes); } catch (InvalidOperationException) { }
    }

    /// <summary>
    /// The settings changed without a reason to reconnect (Settings > OK, the same server). What does not belong to the
    /// connection, the characters of the title, counts from the next title on. Since the stations the Settings window
    /// hands over new objects on OK, so without this the encoder went on reading the ones it was started with and
    /// "Tekens in de titel" changed during a show did nothing for the stream (review 25 nov, 1.1).
    /// </summary>
    public void UseSettings(StreamSettings settings) => _settings = settings ?? _settings;

    /// <summary>The title the stream carries (also while not connected: it is sent when the stream goes live).</summary>
    public string NowPlaying => _nowPlaying;

    public void UpdateNowPlaying(string song)
    {
        _nowPlaying = song;
        if (State != EncoderState.Live) return;
        _ = Task.Run(async () =>
        {
            try { await SourceConnection.UpdateMetadataAsync(_settings, song); }
            catch { /* metadata is best effort */ }
        });
    }

    private async Task RunAsync(StreamSettings s, BlockingCollection<byte[]> q, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            System.Net.Sockets.TcpClient? client = null;
            try
            {
                if (!Mp3Writer.Available())                       // Linux without libmp3lame0: do not even connect
                {
                    SetStatus(EncoderState.Error, Loc.T("EncNoLame"));
                    await Task.Delay(AuthRetryDelay, ct).ContinueWith(_ => { });
                    continue;
                }
                SetStatus(EncoderState.Connecting, Loc.T("EncConnecting", s.Host, s.Port));
                while (q.TryTake(out _)) { } // drop stale audio
                Stream stream;
                (client, stream) = await SourceConnection.ConnectAsync(s, ct, HandshakeTimeout, SendTimeout);
                // Stop() cancels ct, but a write that the network holds up does not look at it: closing the connection
                // ends that write at once, so stopping never waits for a dead line (and the window never freezes on it)
                var connection = client;
                using var abort = ct.Register(() => { try { connection.Dispose(); } catch (Exception) { } });
                using var lame = Mp3Writer.Create(stream, 44100, 2, s.Bitrate);
                SetStatus(EncoderState.Live, Loc.T("EncLive", s.Host, s.Port, s.Bitrate));
                if (_nowPlaying.Length > 0) UpdateNowPlaying(_nowPlaying);
                foreach (var chunk in q.GetConsumingEnumerable(ct))
                    lame.Write(chunk, 0, chunk.Length);
            }
            // Only Stop() ends the loop. Anything else, including a timeout that surfaces as a cancellation, is a
            // network problem: the station must keep trying to get back on air by itself.
            catch (Exception) when (ct.IsCancellationRequested) { break; }
            catch (StreamAuthException)
            {
                SetStatus(EncoderState.Error, Loc.T("EncAuth"));
                await Task.Delay(AuthRetryDelay, ct).ContinueWith(_ => { });
            }
            catch (TimeoutException)
            {
                SetStatus(EncoderState.Error, Loc.T("EncTimeout", s.Host, SourceConnection.SourcePort(s)));   // the port really tried
                await Task.Delay(RetryDelay, ct).ContinueWith(_ => { });
            }
            catch (IOException ex) when (ex.InnerException is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.TimedOut })
            {
                // the server took no audio for SendTimeout: the line is dead although nobody closed it. Not on the air
                // any more, so say so and connect again, instead of showing ON AIR until the operating system gives up
                SetStatus(EncoderState.Error, Loc.T("EncStalled", s.Host, SourceConnection.SourcePort(s)));
                await Task.Delay(RetryDelay, ct).ContinueWith(_ => { });
            }
            catch (DllNotFoundException)
            {
                // Linux without the MP3 encoder: installing libmp3lame0 is the fix, retrying is not
                SetStatus(EncoderState.Error, Loc.T("EncNoLame"));
                await Task.Delay(AuthRetryDelay, ct).ContinueWith(_ => { });
            }
            catch (Exception ex)
            {
                SetStatus(EncoderState.Error, Loc.T("EncLost", ex.Message));
                await Task.Delay(RetryDelay, ct).ContinueWith(_ => { });
            }
            finally { client?.Dispose(); }
        }
    }

    /// <summary>How long the server may take to answer while connecting (tests use a short one).</summary>
    internal TimeSpan HandshakeTimeout { get; set; } = SourceConnection.DefaultTimeout;
    /// <summary>How long a write of audio may wait for the server (tests use a short one).</summary>
    internal TimeSpan SendTimeout { get; set; } = SourceConnection.DefaultSendTimeout;
    /// <summary>Pause before the next attempt after a network problem.</summary>
    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>Pause before the next attempt after the server refused the password.</summary>
    internal TimeSpan AuthRetryDelay { get; set; } = TimeSpan.FromSeconds(10);

    public void Dispose() => Stop();
}
