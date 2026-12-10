using System.Collections.Concurrent;

namespace TiroliaDJ.Core.Library;

/// <summary>File-level details shown on the hover card; read from the file only when needed.</summary>
public sealed record TrackFileInfo(bool Exists, int Year, string Format, int BitrateKbps, int SampleRate, int Channels,
                                   long SizeBytes, DateTime? ModifiedUtc)
{
    public static readonly TrackFileInfo Missing = new(false, 0, "", 0, 0, 0, 0, null);
}

public static class TrackFileInfoReader
{
    private const int MaxCached = 500;
    private static readonly ConcurrentDictionary<string, TrackFileInfo> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads size, format and tag details. May be slow on network drives, so call it off the UI thread.
    /// Missing files are not cached, so a stick that is plugged in again shows up right away.
    /// </summary>
    public static TrackFileInfo Read(string path)
    {
        if (Cache.TryGetValue(path, out var hit)) return hit;

        FileInfo fi;
        try { fi = new FileInfo(path); if (!fi.Exists) return TrackFileInfo.Missing; }
        catch { return TrackFileInfo.Missing; }

        int year = 0, bitrate = 0, rate = 0, channels = 0;
        try
        {
            using var f = TagLib.File.Create(path);
            year = (int)f.Tag.Year;
            bitrate = f.Properties.AudioBitrate;
            rate = f.Properties.AudioSampleRate;
            channels = f.Properties.AudioChannels;
        }
        catch { /* unreadable tags: show what the file system tells us */ }

        var info = new TrackFileInfo(true, year, fi.Extension.TrimStart('.').ToUpperInvariant(), bitrate, rate, channels,
                                     fi.Length, fi.LastWriteTimeUtc);
        if (Cache.Count >= MaxCached) Cache.Clear();
        Cache[path] = info;
        return info;
    }

    /// <summary>The file changed (tags were written into it): the next <see cref="Read"/> looks at the file again.</summary>
    public static void Forget(string path) => Cache.TryRemove(path, out _);

    public static string FormatSize(long bytes)
        => bytes >= 1_000_000 ? $"{bytes / 1_000_000.0:0.0} MB" : bytes >= 1000 ? $"{bytes / 1000.0:0} KB" : $"{bytes} B";

    /// <summary>"MP3 · 192 kbps · 44.1 kHz · Stereo", leaving out what is unknown.</summary>
    public static string FormatSummary(TrackFileInfo i)
    {
        var parts = new List<string>();
        if (i.Format.Length > 0) parts.Add(i.Format);
        if (i.BitrateKbps > 0) parts.Add($"{i.BitrateKbps} kbps");
        if (i.SampleRate > 0) parts.Add($"{i.SampleRate / 1000.0:0.#} kHz");
        if (i.Channels > 0) parts.Add(i.Channels == 1 ? "Mono" : i.Channels == 2 ? "Stereo" : $"{i.Channels} ch");
        return string.Join(" · ", parts);
    }

    /// <summary>Adds a zero-width space after every path separator so long paths can wrap at folder boundaries.</summary>
    public static string WrappablePath(string path)
        => path.Replace("\\", "\\​").Replace("/", "/​");
}
