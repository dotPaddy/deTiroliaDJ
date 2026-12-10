using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TiroliaDJ.Core.Streaming;

/// <summary>
/// How many people listen right now, as the stream server counts them. <see cref="Peak"/> is the server's own highest
/// count (Icecast: since the stream connected to it; Shoutcast: since the server started), null when the page has none.
/// </summary>
public readonly record struct ListenerReading(int Listeners, int? Peak);

/// <summary>
/// Reads the listener count from the public status pages of stream servers. The kind of page is recognised by what it
/// contains, not by the server type in the settings: Tirolia streams in "Shoutcast v1" mode to an Icecast server.
/// <list type="bullet">
/// <item>Icecast <c>/status-json.xsl</c>: <c>icestats.source</c> is missing (nothing connected), one object (one stream)
/// or an array (several, in the order they connected). The stream is the one whose <c>listenurl</c> ends in the
/// mountpoint, or else the only one. Several streams and none matching: no count (never a sum, which would count
/// relays and fallbacks twice).</item>
/// <item>Shoutcast v2 <c>/stats?sid=N&amp;json=1</c>: <c>currentlisteners</c>, <c>peaklisteners</c>.</item>
/// <item>Shoutcast v1 (and v2) <c>/7.html</c>: <c>current,status,peak,max,unique,bitrate,title</c>, where the title may
/// itself contain commas.</item>
/// <item>MediaCP's widget data (<c>connections</c>), only when the DJ typed that address: cached by the panel, no peak.</item>
/// </list>
/// A page that says nothing is connected is not a count: while the DJ is live that means the wrong server or stream,
/// and "0 listeners" would wrongly tell the DJ that nobody hears them.
/// </summary>
public static class ListenerParser
{
    private static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
    private static readonly Regex Tags = new("<[^>]*>", RegexOptions.Compiled);

    /// <summary>Reads one status page. On failure <paramref name="problem"/> says why, in English, for the log file.</summary>
    public static bool TryParse(string? body, string? mount, out ListenerReading reading, out string problem)
    {
        reading = default;
        var text = (body ?? "").Trim().TrimStart((char)0xFEFF);
        if (text.Length == 0) { problem = "empty answer"; return false; }
        return text[0] is '{' or '['
            ? TryParseJson(text, mount, out reading, out problem)
            : TryParseSevenHtml(text, out reading, out problem);
    }

    private static bool TryParseJson(string text, string? mount, out ListenerReading reading, out string problem)
    {
        reading = default; problem = "";
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text, Lenient); }
        catch (JsonException) { problem = "the answer is not valid JSON"; return false; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { problem = "not a status page"; return false; }
            if (root.TryGetProperty("icestats", out var ice)) return TryParseIcecast(ice, mount, out reading, out problem);
            if (Number(root, "currentlisteners") is int current)                    // Shoutcast v2
            {
                if (Number(root, "streamstatus") == 0) { problem = "nothing is connected to the server"; return false; }
                reading = new ListenerReading(current, Number(root, "peaklisteners"));
                return true;
            }
            if (Number(root, "connections") is int connections)                     // MediaCP widget data
            {
                if (root.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.False)
                {
                    problem = "the panel says the stream is offline"; return false;
                }
                reading = new ListenerReading(connections, null);
                return true;
            }
            problem = "not a status page"; return false;
        }
    }

    private static bool TryParseIcecast(JsonElement ice, string? mount, out ListenerReading reading, out string problem)
    {
        reading = default; problem = "";
        var sources = new List<JsonElement>();
        if (ice.ValueKind == JsonValueKind.Object && ice.TryGetProperty("source", out var src))
        {
            if (src.ValueKind == JsonValueKind.Object) sources.Add(src);
            else if (src.ValueKind == JsonValueKind.Array) sources.AddRange(src.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object));
        }
        if (sources.Count == 0) { problem = "nothing is connected to the server"; return false; }

        var wanted = NormalizeMount(mount);
        JsonElement? pick = null;
        if (wanted.Length > 0)
            foreach (var s in sources)
                if (string.Equals(MountOf(s), wanted, StringComparison.OrdinalIgnoreCase)) { pick = s; break; }
        if (pick == null && sources.Count == 1) pick = sources[0];       // one stream: that is the station
        if (pick is not { } chosen)
        {
            problem = wanted.Length > 0 ? $"{sources.Count} streams on the server, none at {wanted}"
                                        : $"{sources.Count} streams on the server and no mountpoint to choose one";
            return false;
        }
        if (Number(chosen, "listeners") is not int listeners) { problem = "the stream has no listener count"; return false; }
        reading = new ListenerReading(listeners, Number(chosen, "listener_peak"));
        return true;
    }

    /// <summary>The mountpoint of an Icecast source: the path of its <c>listenurl</c> (or a <c>mount</c> field, which some builds add).</summary>
    internal static string MountOf(JsonElement source)
    {
        if (source.TryGetProperty("listenurl", out var u) && u.ValueKind == JsonValueKind.String && u.GetString() is { Length: > 0 } url)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) return NormalizeMount(Uri.UnescapeDataString(uri.AbsolutePath));
            int scheme = url.IndexOf("://", StringComparison.Ordinal);
            int slash = url.IndexOf('/', scheme < 0 ? 0 : scheme + 3);
            if (slash >= 0) return NormalizeMount(url[slash..]);
        }
        if (source.TryGetProperty("mount", out var m) && m.ValueKind == JsonValueKind.String) return NormalizeMount(m.GetString());
        return "";
    }

    /// <summary>"stream", "/stream" and "/stream/" are the same mountpoint; "" stays "".</summary>
    internal static string NormalizeMount(string? mount)
    {
        var m = (mount ?? "").Trim();
        if (m.Length == 0) return "";
        if (!m.StartsWith('/')) m = "/" + m;
        m = m.TrimEnd('/');
        return m.Length == 0 ? "/" : m;
    }

    /// <summary>
    /// Shoutcast's <c>7.html</c>: <c>&lt;body&gt;current,status,peak,max,unique,bitrate,title&lt;/body&gt;</c>. Split into at
    /// most seven parts, so commas in the song title stay in the last one. Status 0 means nothing is connected.
    /// </summary>
    private static bool TryParseSevenHtml(string text, out ListenerReading reading, out string problem)
    {
        reading = default; problem = "not a status page";
        int body = text.IndexOf("<body", StringComparison.OrdinalIgnoreCase);
        if (body >= 0)
        {
            int open = text.IndexOf('>', body);
            if (open < 0) return false;
            text = text[(open + 1)..];
            int close = text.IndexOf("</body", StringComparison.OrdinalIgnoreCase);
            if (close >= 0) text = text[..close];
        }
        else if (text.Contains('<')) text = Tags.Replace(text, "");
        var parts = text.Trim().Split(',', 7);
        if (parts.Length < 3 || !Count(parts[0], out var current) || !Count(parts[1], out var status) || !Count(parts[2], out var peak))
            return false;
        if (status == 0) { problem = "nothing is connected to the server"; return false; }
        reading = new ListenerReading(current, peak);
        problem = "";
        return true;
    }

    private static bool Count(string s, out int n) =>
        int.TryParse(s.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out n);

    /// <summary>A whole, non-negative number, also when the server writes it as text ("22").</summary>
    private static int? Number(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n >= 0 ? n : null;
        if (v.ValueKind == JsonValueKind.String && Count(v.GetString() ?? "", out n)) return n;
        return null;
    }
}
