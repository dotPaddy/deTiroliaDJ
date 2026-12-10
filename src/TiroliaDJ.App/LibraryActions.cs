using Avalonia.Controls;
using Avalonia.Platform.Storage;
using TiroliaDJ.Core;
using TiroliaDJ.Core.Library;

namespace TiroliaDJ.App;

/// <summary>Shared by the settings window and the library context menu.</summary>
public static class LibraryActions
{
    /// <summary>
    /// Scans the folders one after another and returns a one-line summary for the status bar. Cancelling
    /// <paramref name="ct"/> stops between files (tracks found so far stay) and throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public static async Task<string> ScanAsync(LibraryDb db, IEnumerable<string> folders, Action<string> progress, CancellationToken ct = default)
    {
        int total = 0, missing = 0, purged = 0;
        var notes = new List<string>();
        foreach (var folder in folders)
        {
            ct.ThrowIfCancellationRequested();
            var f = folder;
            var prog = new Progress<string>(n => progress(Loc.T("LibScanning", f, n)));
            try
            {
                var r = await Task.Run(() => db.Scan(f, prog, ct));
                if (r.Offline) notes.Add(Loc.T("LibOffline", f));
                else if (r.Incomplete) notes.Add(Loc.T("LibIncomplete", f));
                else if (r.KeptBecauseEmpty) notes.Add(Loc.T("LibEmpty", f));
                total += r.Seen; missing += r.Missing; purged += r.Purged;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { notes.Add(Loc.T("ScanFailed", ex.Message)); }
        }
        if (missing > 0) notes.Insert(0, Loc.T("LibMissing", missing, db.KeepMissingDays));
        if (purged > 0) notes.Insert(missing > 0 ? 1 : 0, Loc.T("LibPurged", purged));
        var summary = Loc.T("LibScanDone", total);
        return notes.Count == 0 ? summary : summary + " " + string.Join(" ", notes);
    }

    /// <summary>Folder picker; returns a normalised local path, or null if cancelled or not a local path.</summary>
    public static async Task<string?> PickFolderAsync(TopLevel owner)
    {
        var r = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = Loc.T("MusicFolder") });
        var path = r.Count > 0 ? r[0].TryGetLocalPath() : null;
        return string.IsNullOrWhiteSpace(path) ? null : LibraryDb.NormalizeRoot(path);
    }

    public static bool Same(string a, string b) => LibraryDb.SameRoot(a, b);
}
