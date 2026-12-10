namespace TiroliaDJ.Core.Streaming;

/// <summary>
/// The listener count in the on-air bar (<c>AppSettings.Listeners</c>). Deliberately not part of
/// <see cref="StreamSettings"/>: everything there belongs to the connection, so changing it would reconnect the stream
/// on OK (<see cref="SettingsChanges"/>). No passwords: the status pages that are read are public.
/// </summary>
public sealed class ListenerSettings
{
    /// <summary>Show the number of listeners under "ON AIR" (on by default; only while live).</summary>
    public bool Show { get; set; } = true;

    /// <summary>The status page to read; "" = worked out from the stream server (Settings > Stream).</summary>
    public string StatsUrl { get; set; } = "";

    /// <summary>Which stream on that page counts; "" = the stream's own mountpoint, or the only stream on the server.</summary>
    public string Mount { get; set; } = "";

    /// <summary>
    /// True when the website supplied <see cref="StatsUrl"/> and <see cref="Mount"/>; the website may then refresh them.
    /// An address the DJ typed is never overwritten.
    /// </summary>
    public bool StatsUrlFromWebsite { get; set; }

    /// <summary>
    /// The address box in Settings was confirmed with OK. An unchanged box changes nothing (whoever set the address keeps
    /// it); a typed one now belongs to the DJ, and the website no longer touches it. An EMPTIED box is "automatic" again
    /// (the label says so): the app asks the stream server, and for a Tirolia station the website may fill its address
    /// in again at the next status (<c>WebsiteSync.Apply</c>). That is meant, not a mistake (review 25 nov, 1.4). The
    /// website's mountpoint went with the website's address, so it is dropped together with it.
    /// </summary>
    public void SetByHand(string? url)
    {
        url = url?.Trim() ?? "";
        if (url == (StatsUrl ?? "")) return;
        if (StatsUrlFromWebsite) Mount = "";
        StatsUrl = url;
        StatsUrlFromWebsite = false;
    }
}
