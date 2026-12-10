using System.Text.Json;

namespace TiroliaDJ.Core;

/// <summary>Remembers the play queue between sessions as a list of file paths (a small JSON file).</summary>
public static class QueueStore
{
    private const int MaxEntries = 20_000, MaxPathLength = 4096;
    /// <summary>A queue file is a few hundred KB at most; a file far beyond that is not a queue and is not read into memory.</summary>
    internal const long MaxFileBytes = 64L << 20;

    public static string DefaultPath => System.IO.Path.Combine(AppSettings.Dir, "queue.json");

    /// <summary>
    /// Written to a temporary file first, flushed to the disk, and then moved over the old one, so neither a crash nor a
    /// power cut can leave half a file or an empty one (review 25 nov, 3.6: without the flush the rename could reach the
    /// disk before the contents, and the queue was empty after a power cut).
    /// </summary>
    public static void Save(string file, IEnumerable<string> paths)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        var tmp = file + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, paths.ToList());
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, file, overwrite: true);
    }

    /// <summary>The saved paths in order; an empty list if there is no file or it is unreadable.</summary>
    public static List<string> Load(string file)
    {
        try
        {
            if (!File.Exists(file) || new FileInfo(file).Length > MaxFileBytes) return new();
            var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(file));
            return list == null ? new() : list.Where(p => !string.IsNullOrWhiteSpace(p) && p.Length <= MaxPathLength).Take(MaxEntries).ToList();
        }
        catch { return new(); }
    }
}
