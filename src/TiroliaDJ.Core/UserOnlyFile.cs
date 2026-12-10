using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace TiroliaDJ.Core;

/// <summary>
/// A small file with something secret in it (the website's login token, the passwords of the stream servers), kept so
/// that a copy is of no use to anybody else:
/// <list type="bullet">
/// <item><b>Windows:</b> encrypted with DPAPI for the current Windows user (<see cref="ProtectedData"/>). The file may
/// sit in the data folder that DJs send in for support: for another user, or on another PC, it cannot be read.</item>
/// <item><b>Linux and macOS:</b> not encrypted, but readable only by the user (created as 0600, also the temporary
/// file, in a 0700 folder) and by default outside the data folder (<see cref="UnixPath"/>). Not the keyring: with
/// automatic login it is locked and would ask for a password.</item>
/// </list>
/// Written through a temporary file and one rename, so a power cut never leaves half a file.
/// </summary>
internal static class UserOnlyFile
{
    /// <summary>The bytes that were written, or null when there is no file. Throws when it cannot be read or decrypted.</summary>
    public static byte[]? Read(string path, byte[] entropy)
    {
        if (!File.Exists(path)) return null;
        var bytes = File.ReadAllBytes(path);
        return OperatingSystem.IsWindows() ? ProtectedData.Unprotect(bytes, entropy, DataProtectionScope.CurrentUser) : bytes;
    }

    /// <summary>Writes the file; throws when that fails (full disk, no rights).</summary>
    public static void Write(string path, byte[] plain, byte[] entropy)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var tmp = path + ".tmp";
        if (OperatingSystem.IsWindows())
        {
            var bytes = ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(dir);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) { fs.Write(bytes); fs.Flush(flushToDisk: true); }
        }
        else WriteUserOnly(dir, tmp, plain);
        try { File.Move(tmp, path, overwrite: true); }        // the rename keeps the temporary file's 0600
        catch (Exception)
        {
            try { File.Delete(tmp); } catch (Exception) { }    // nothing secret stays behind in a temporary file
            throw;
        }
    }

    /// <summary>Removes the file and a temporary file left behind; never throws.</summary>
    public static void Delete(string path)
    {
        try { File.Delete(path); } catch (Exception) { }
        try { File.Delete(path + ".tmp"); } catch (Exception) { }
    }

    /// <summary>
    /// Where such a file lives on Linux and macOS: the XDG state folder when it is set to an absolute path (the XDG
    /// rule), else <c>~/.local/state</c>, in a folder TiroliaDJ. A data folder of its own (<c>TIROLIADJ_DATA</c>: tests,
    /// screenshots) keeps its secrets inside that folder, so it never reads, replaces or removes the DJ's real ones.
    /// </summary>
    public static string UnixPath(string? dataFolder, string? xdgStateHome, string home, string fileName)
    {
        if (!string.IsNullOrEmpty(dataFolder)) return Path.Combine(dataFolder, "state", fileName);
        var root = !string.IsNullOrWhiteSpace(xdgStateHome) && xdgStateHome.StartsWith('/') ? xdgStateHome : Path.Combine(home, ".local", "state");
        return Path.Combine(root, "TiroliaDJ", fileName);
    }

    /// <summary>The place of <paramref name="fileName"/> for this PC and user: the data folder on Windows, <see cref="UnixPath"/> elsewhere.</summary>
    public static string DefaultPath(string fileName) => OperatingSystem.IsWindows()
        ? Path.Combine(AppSettings.Dir, fileName)
        : UnixPath(Environment.GetEnvironmentVariable("TIROLIADJ_DATA"), Environment.GetEnvironmentVariable("XDG_STATE_HOME"),
                   Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fileName);

    /// <summary>
    /// Creates the file readable for the user only from its first byte: setting the mode after writing would leave it
    /// world-readable for a moment, and an old temporary file keeps its old mode, so it is removed first.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private static void WriteUserOnly(string dir, string tmp, byte[] bytes)
    {
        Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.Delete(tmp);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        using var fs = new FileStream(tmp, options);
        fs.Write(bytes);
        fs.Flush(flushToDisk: true);
    }
}
