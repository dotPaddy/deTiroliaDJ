namespace TiroliaDJ.Core.Streaming;

/// <summary>What a stream server's settings still lack before the stream can start.</summary>
[Flags]
public enum StreamMissing
{
    None = 0,
    /// <summary>The address of the stream server.</summary>
    Host = 1,
    /// <summary>The user name (Icecast only; Shoutcast has none).</summary>
    User = 2,
    /// <summary>The password.</summary>
    Password = 4,
}

/// <summary>
/// "Stream starten" with nothing filled in (USER 27 nov: he had forgotten his user name and password, clicked the
/// button, and the app went on trying to connect as if all was well). No stream server takes a source without a
/// password, so such a start can only fail, and the status line then talks about the server instead of about what the
/// DJ forgot. The app now looks first and says what is missing.
/// </summary>
public static class StreamReady
{
    /// <summary>
    /// What is not filled in. A password that is there is never judged (also not one of spaces): only the server can
    /// tell whether it is the right one.
    /// </summary>
    public static StreamMissing Missing(StreamSettings? s)
    {
        if (s == null) return StreamMissing.Host | StreamMissing.Password;
        var missing = StreamMissing.None;
        if (string.IsNullOrWhiteSpace(s.Host)) missing |= StreamMissing.Host;
        if (s.Kind == ServerKind.Icecast && string.IsNullOrWhiteSpace(s.User)) missing |= StreamMissing.User;
        if (string.IsNullOrEmpty(s.Password)) missing |= StreamMissing.Password;
        return missing;
    }

    /// <summary>The missing things in words, in the order of the Settings page ("het adres van de server, het wachtwoord").</summary>
    public static string Describe(StreamMissing missing)
    {
        var parts = new List<string>();
        if (missing.HasFlag(StreamMissing.Host)) parts.Add(Loc.T("StreamNeedsHost"));
        if (missing.HasFlag(StreamMissing.User)) parts.Add(Loc.T("StreamNeedsUser"));
        if (missing.HasFlag(StreamMissing.Password)) parts.Add(Loc.T("StreamNeedsPassword"));
        return string.Join(", ", parts);
    }
}
