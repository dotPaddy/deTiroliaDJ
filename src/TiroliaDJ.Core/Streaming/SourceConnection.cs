using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TiroliaDJ.Core.Streaming;

public sealed class StreamAuthException : Exception
{
    public StreamAuthException(string m) : base(m) { }
}

/// <summary>Source-client handshakes for Icecast (HTTP PUT) and Shoutcast v1/v2.</summary>
public static class SourceConnection
{
    /// <summary>How long the server may take to accept the connection, and to answer each line of the handshake.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long one write of audio may wait for the server to take it (review 25 nov, 2.1). Without a limit a line that
    /// went dead without closing (Wi-Fi gone, a router restarting) left the write waiting until the operating system
    /// gave up: tens of seconds on Windows, up to a quarter of an hour on Linux, and all that time the app said ON AIR.
    /// </summary>
    public static readonly TimeSpan DefaultSendTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Connects and logs in as the stream source. A server that does not answer in time raises a
    /// <see cref="TimeoutException"/>; only cancelling <paramref name="ct"/> raises an <see cref="OperationCanceledException"/>,
    /// so callers can tell "the DJ stopped the stream" apart from "the server is slow" (which must be retried).
    /// </summary>
    public static async Task<(TcpClient Client, Stream Stream)> ConnectAsync(StreamSettings s, CancellationToken ct = default, TimeSpan? timeout = null,
                                                                             TimeSpan? sendTimeout = null)
    {
        var limit = timeout ?? DefaultTimeout;
        var port = SourcePort(s);
        var client = await ConnectTcpAsync(s.Host, port, limit, ct);
        try
        {
            // for the audio that follows the handshake (written synchronously): a write that waits longer fails
            client.SendTimeout = (int)Math.Clamp((sendTimeout ?? DefaultSendTimeout).TotalMilliseconds, 1, int.MaxValue);
            var stream = client.GetStream();
            if (s.Kind == ServerKind.Icecast) await HandshakeIcecast(stream, s, ct, limit);
            else await HandshakeShoutcast(stream, s, ct, limit);
            return (client, stream);
        }
        catch { client.Dispose(); throw; }
    }

    /// <summary>The port the source connects to: Icecast uses the server port, Shoutcast the listener port + 1.</summary>
    public static int SourcePort(StreamSettings s) => s.Kind == ServerKind.Icecast ? s.Port : s.Port + 1;

    /// <summary>
    /// Looks the server up and tries its addresses one by one, each with its own time limit, IPv4 first. Many radio
    /// servers only open their port on IPv4; a silently dropped IPv6 attempt must not use up the time for all of them.
    /// </summary>
    private static async Task<TcpClient> ConnectTcpAsync(string host, int port, TimeSpan limit, CancellationToken ct)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal)) addresses = new[] { literal };
        else
        {
            using var lookupLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lookupLimit.CancelAfter(limit);
            try { addresses = await Dns.GetHostAddressesAsync(host, lookupLimit.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"The address of {host} could not be looked up within {limit.TotalSeconds:0} s.");
            }
        }
        if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);

        Exception? last = null;
        foreach (var address in ConnectOrder(addresses))
        {
            var client = new TcpClient(address.AddressFamily) { NoDelay = true };
            using var attemptLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptLimit.CancelAfter(limit);
            try
            {
                await client.ConnectAsync(address, port, attemptLimit.Token);
                return client;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                client.Dispose();
                last ??= new TimeoutException($"No connection to {host}:{port} within {limit.TotalSeconds:0} s.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                client.Dispose();
                last = ex;                                      // refused or unreachable: try the next address
            }
            catch { client.Dispose(); throw; }                  // stopped by the DJ
        }
        throw last!;
    }

    /// <summary>IPv4 addresses first, then the others, each group in the order the name lookup gave them.</summary>
    internal static IEnumerable<IPAddress> ConnectOrder(IEnumerable<IPAddress> addresses)
    {
        var list = addresses.ToList();
        return list.Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                   .Concat(list.Where(a => a.AddressFamily != AddressFamily.InterNetwork));
    }

    internal static string SafeHeader(string v) => v.Replace("\r", " ").Replace("\n", " ");

    /// <summary>
    /// The characters of the handshake (review 25 nov, 2.7h). It went out as ASCII, so an é or ü in the station name, the
    /// description or the genre reached the server as a question mark, and a password with such a letter could never
    /// log in. A handshake cannot say which characters it uses, so it follows the DJ's choice "Tekens in de titel", like
    /// the title itself: all characters = UTF-8, simple characters = Latin-1.
    /// </summary>
    internal static Encoding HandshakeEncoding(StreamSettings s) =>
        s.TitleCharacters == TitleCharacters.SimpleCharacters ? Encoding.Latin1 : new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>A text for a handshake header (name, genre, description, address): one line, in the characters of <see cref="HandshakeEncoding"/>.</summary>
    internal static string HeaderText(StreamSettings s, string? v) => SafeHeader(TitleText(s, v ?? ""));

    private static async Task HandshakeIcecast(NetworkStream ns, StreamSettings s, CancellationToken ct, TimeSpan limit)
    {
        var mount = s.Mount.StartsWith('/') ? s.Mount : "/" + s.Mount;
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{s.User}:{s.Password}"));
        var req = new StringBuilder()
            .Append($"PUT {SafeHeader(mount)} HTTP/1.1\r\n")
            .Append($"Host: {s.Host}:{s.Port}\r\n")
            .Append($"Authorization: Basic {auth}\r\n")
            .Append("User-Agent: TiroliaDJ/0.1\r\n")
            .Append("Content-Type: audio/mpeg\r\n")
            .Append($"Ice-Name: {HeaderText(s, s.Name)}\r\n")
            .Append($"Ice-Genre: {HeaderText(s, s.Genre)}\r\n")
            .Append($"Ice-Description: {HeaderText(s, s.Description)}\r\n")
            .Append($"Ice-Url: {HeaderText(s, s.Url)}\r\n")
            .Append($"Ice-Public: {(s.Public ? 1 : 0)}\r\n")
            .Append($"Ice-Audio-Info: bitrate={s.Bitrate};samplerate=44100;channels=2\r\n")
            .Append("Expect: 100-continue\r\n\r\n").ToString();
        await ns.WriteAsync(HandshakeEncoding(s).GetBytes(req), ct);

        var line = await ReadLineAsync(ns, ct, limit);
        if (line.Contains(" 401") || line.Contains(" 403")) throw new StreamAuthException("Server rejected the source password.");
        if (!(line.Contains(" 100") || line.Contains(" 200"))) throw new IOException($"Icecast refused the stream: {line}");
        // drain remaining response headers up to the blank line
        while ((await ReadLineAsync(ns, ct, limit)).Length > 0) { }
    }

    private static async Task HandshakeShoutcast(NetworkStream ns, StreamSettings s, CancellationToken ct, TimeSpan limit)
    {
        var pw = s.Kind == ServerKind.Shoutcast2 ? $"{s.Password}:#{s.StreamId}" : s.Password;
        await ns.WriteAsync(HandshakeEncoding(s).GetBytes(pw + "\r\n"), ct);      // the password itself, never made simpler
        var line = await ReadLineAsync(ns, ct, limit);
        if (!line.StartsWith("OK")) throw new StreamAuthException($"Shoutcast refused the password ({line}).");
        while ((await ReadLineAsync(ns, ct, limit)).Length > 0) { } // "icy-caps:11" etc.

        var hdr = new StringBuilder()
            .Append("content-type:audio/mpeg\r\n")
            .Append($"icy-name:{HeaderText(s, s.Name)}\r\n")
            .Append($"icy-genre:{HeaderText(s, s.Genre)}\r\n")
            .Append($"icy-url:{HeaderText(s, s.Url)}\r\n")
            .Append($"icy-pub:{(s.Public ? 1 : 0)}\r\n")
            .Append($"icy-br:{s.Bitrate}\r\n\r\n").ToString();
        await ns.WriteAsync(HandshakeEncoding(s).GetBytes(hdr), ct);
    }

    /// <summary>Reads one handshake line. Silence for longer than <paramref name="limit"/> is a <see cref="TimeoutException"/>.</summary>
    internal static async Task<string> ReadLineAsync(Stream st, CancellationToken ct, TimeSpan? limit = null)
    {
        var wait = limit ?? DefaultTimeout;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait);
        var sb = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            int n;
            try { n = await st.ReadAsync(one, timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"The server did not answer within {wait.TotalSeconds:0} s.");
            }
            if (n == 0) throw new IOException("Server closed the connection during the handshake.");
            if (one[0] == '\n') break;
            if (one[0] != '\r') sb.Append((char)one[0]);
            if (sb.Length > 4096) throw new IOException("Handshake line too long.");
        }
        return sb.ToString();
    }

    /// <summary>Update the "now playing" text on the server.</summary>
    public static async Task UpdateMetadataAsync(StreamSettings s, string song, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (TiroliaDJ)");
        if (s.Kind == ServerKind.Icecast)
        {
            var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{s.User}:{s.Password}"));
            http.DefaultRequestHeaders.Authorization = new("Basic", auth);
        }
        using var resp = await http.GetAsync(MetadataUrl(s, song), ct);
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// The text the stream server gets as "now playing", and so also the text the website gets: both must show the
    /// same. With <see cref="TitleCharacters.AllCharacters"/> it is the caption as it is ("Dvořák" stays), only an
    /// "e" plus a separate accent sign becomes the one letter "é". With <see cref="TitleCharacters.SimpleCharacters"/>
    /// it is kept within Latin-1 (<see cref="ToLatin1"/>: "Dvořák" becomes "Dvorák").
    /// </summary>
    public static string TitleText(StreamSettings s, string caption)
    {
        if (s.TitleCharacters == TitleCharacters.SimpleCharacters) return ToLatin1(caption);
        try { return caption.Normalize(NormalizationForm.FormC); } catch (ArgumentException) { return caption; }   // broken text: as it is
    }

    /// <summary>
    /// The address that sets the "now playing" text (<see cref="TitleText"/>). Titles with accents need care
    ///, and the DJ chooses how far to go (<see cref="StreamSettings.TitleCharacters"/>):
    /// <list type="bullet">
    /// <item><b>Icecast</b>: the text is sent as UTF-8 and says so (<c>charset=UTF-8</c>), so Icecast converts it to
    /// whatever its mount uses. A mount set to UTF-8 (the Tirolia server, seen on /gemist: š and ž came through
    /// for months) shows every character. A mount still on Latin-1 cannot: that is what "simple characters" is for.</item>
    /// <item><b>Shoutcast v1</b> (and Icecast's Shoutcast-compatible <c>admin.cgi</c>) passes the bytes on as they are.
    /// All characters: UTF-8 bytes, which a UTF-8 server needs (Latin-1 bytes became "?" there: DJ Ben's
    /// "Sch?rzenj?ger", May 2026). Simple characters: Latin-1 bytes, for a real old Shoutcast v1 and its players.</item>
    /// <item><b>Shoutcast v2</b> works in UTF-8.</item>
    /// </list>
    /// </summary>
    internal static string MetadataUrl(StreamSettings s, string song)
    {
        var text = TitleText(s, song);
        if (s.Kind == ServerKind.Icecast)
        {
            var mount = s.Mount.StartsWith('/') ? s.Mount : "/" + s.Mount;
            return $"http://{s.Host}:{s.Port}/admin/metadata?mode=updinfo&mount={Uri.EscapeDataString(mount)}&song={Uri.EscapeDataString(text)}&charset=UTF-8";
        }
        if (s.Kind == ServerKind.Shoutcast1)
        {
            var escaped = s.TitleCharacters == TitleCharacters.SimpleCharacters ? EscapeLatin1(text) : Uri.EscapeDataString(text);
            return $"http://{s.Host}:{s.Port}/admin.cgi?pass={EscapePassword(s)}&mode=updinfo&song={escaped}";
        }
        return $"http://{s.Host}:{s.Port}/admin.cgi?sid={s.StreamId}&pass={EscapePassword(s)}&mode=updinfo&song={Uri.EscapeDataString(text)}";
    }

    /// <summary>
    /// The Shoutcast password inside the address of a title update, in the same bytes as it went out when the stream
    /// logged in (<see cref="HandshakeEncoding"/>): the server compares bytes. Since 25 nov the log-in follows "Tekens
    /// in de titel", but this address still sent UTF-8. With "Alleen eenvoudige tekens" and a password with an accent
    /// the stream was on the air and the server refused every title, without a word (second look by the reviewer).
    /// </summary>
    internal static string EscapePassword(StreamSettings s) => s.TitleCharacters == TitleCharacters.SimpleCharacters
        ? EscapeBytes(Encoding.Latin1.GetBytes(s.Password ?? ""))
        : Uri.EscapeDataString(s.Password ?? "");

    /// <summary>Percent-encodes text as Latin-1 bytes, the way <see cref="Uri.EscapeDataString"/> does for UTF-8.</summary>
    internal static string EscapeLatin1(string text) => EscapeBytes(Encoding.Latin1.GetBytes(ToLatin1(text)));

    /// <summary>Percent-encodes bytes: letters, digits and - _ . ~ stay, everything else becomes %XX.</summary>
    private static string EscapeBytes(byte[] bytes)
    {
        var sb = new StringBuilder();
        foreach (var b in bytes)
        {
            char c = (char)b;
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.' or '~') sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Makes text fit Latin-1 without losing more than needed. Tag editors love typographic quotes and dashes ("Don’t",
    /// "Live – 1998"), and names from Eastern Europe use letters Latin-1 lacks ("Dvořák"). Plain Latin-1 would turn
    /// each into a question mark; this keeps the quote, the dash and the base letter.
    /// </summary>
    internal static string ToLatin1(string text)
    {
        // "e" + a separate accent sign (as some Mac and Linux tag editors store it) becomes the one letter "é" first
        try { text = text.Normalize(NormalizationForm.FormC); } catch (ArgumentException) { }   // broken text: as it is
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch <= 'ÿ') { sb.Append(ch); continue; }
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;   // an accent with no letter to join
            if (char.IsSurrogate(ch)) { if (char.IsHighSurrogate(ch)) sb.Append('?'); continue; }   // emoji: one '?' per symbol
            switch (ch)
            {
                case '‘' or '’' or '‚' or '‛' or '′': sb.Append('\''); continue;
                case '“' or '”' or '„' or '‟' or '″': sb.Append('"'); continue;
                case '‐' or '‑' or '‒' or '–' or '—' or '―' or '−': sb.Append('-'); continue;
                case '…': sb.Append("..."); continue;
                case '€': sb.Append("EUR"); continue;
            }
            var basis = ch.ToString().Normalize(NormalizationForm.FormD)[0];   // 'ř' -> 'r' + combining caron
            sb.Append(basis <= 'ÿ' ? basis : '?');
        }
        return sb.ToString();
    }
}
