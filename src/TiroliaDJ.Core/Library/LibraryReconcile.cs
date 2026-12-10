namespace TiroliaDJ.Core.Library;

/// <summary>Which music folders leave the library after the settings dialog closed.</summary>
/// <param name="RemovedByUser">Folders the DJ removed in the dialog and confirmed with OK. Ask before dropping them.</param>
/// <param name="ScannedNotKept">
/// Folders that were added and scanned in the dialog but not kept (Cancel, or removed again). Their scan is undone with
/// <see cref="LibraryDb.UndoScan"/>: only tracks new since the dialog opened are removed, older tracks are kept.
/// </param>
public sealed record LibraryReconcilePlan(IReadOnlyList<string> RemovedByUser, IReadOnlyList<string> ScannedNotKept)
{
    public bool IsEmpty => RemovedByUser.Count == 0 && ScannedNotKept.Count == 0;
}

public static class LibraryReconcile
{
    /// <summary>
    /// Only folders the dialog itself dealt with can leave the library. A source that was in neither the folder list
    /// before the dialog nor scanned in it is never touched, even when the folder list is empty (for example after the
    /// settings file was lost): the library is the DJ's work of years and is never wiped as a side effect.
    /// </summary>
    /// <param name="sources">Music folders that currently have tracks in the library.</param>
    /// <param name="foldersBefore">The folder list when the dialog opened.</param>
    /// <param name="foldersAfter">The folder list after the dialog closed (unchanged when it was cancelled).</param>
    /// <param name="scannedInDialog">Folders scanned from inside the dialog.</param>
    public static LibraryReconcilePlan Plan(IEnumerable<string> sources, IEnumerable<string> foldersBefore,
        IEnumerable<string> foldersAfter, IEnumerable<string> scannedInDialog)
    {
        var before = foldersBefore.ToList(); var after = foldersAfter.ToList(); var scanned = scannedInDialog.ToList();
        static bool In(List<string> list, string path) => list.Any(f => LibraryDb.SameRoot(f, path));

        var removed = new List<string>(); var notKept = new List<string>();
        foreach (var source in sources)
        {
            if (In(after, source)) continue;                          // still wanted
            if (In(before, source)) removed.Add(source);              // the DJ took it out of the list and pressed OK
            else if (In(scanned, source)) notKept.Add(source);        // added and scanned here, then not kept
        }
        return new LibraryReconcilePlan(removed, notKept);
    }

    /// <summary>
    /// Music folders that have tracks in the library but are missing from the folder list, e.g. after the settings file
    /// was lost. They are put back in the list so they stay visible and can be removed on purpose.
    /// </summary>
    public static List<string> MissingFolders(IEnumerable<string> sources, IEnumerable<string> folders)
    {
        var list = folders.ToList();
        return sources.Where(s => !list.Any(f => LibraryDb.SameRoot(f, s))).ToList();
    }
}
