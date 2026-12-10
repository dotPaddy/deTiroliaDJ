using System.Text;
using System.Text.Json;

namespace TiroliaDJ.Core.Streaming;

/// <summary>
/// Keeps the passwords of the stream servers outside <c>settings.json</c> (review 25 nov, 3.1). They stood there in
/// readable text, also in its backup, and the data folder is what a DJ sends in when he asks for help: his password
/// went along. Now <c>settings.json</c> holds no password at all, and <c>stream.passwords</c> holds them per station
/// (<see cref="StationProfile.Id"/>), kept like the website's login (<see cref="UserOnlyFile"/>): on Windows encrypted
/// for the Windows user, on Linux readable only by the user and outside the data folder.
/// <para>What follows from that: a data folder copied to another PC or to another Windows user brings everything except
/// the passwords. The DJ types them once in Settings > Zenders.</para>
/// </summary>
public static class StreamPasswordStore
{
    public const string FileName = "stream.passwords";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("TiroliaDJ stream passwords v1");

    /// <summary>The file for this PC and user.</summary>
    public static string DefaultPath => UserOnlyFile.DefaultPath(FileName);

    /// <summary>
    /// The file that belongs to a settings file: <see cref="DefaultPath"/> for the app's own settings (null), next to
    /// the settings file for any other (tests, tools).
    /// </summary>
    public static string PathFor(string? settingsPath) => settingsPath == null
        ? DefaultPath
        : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsPath))!, FileName);

    /// <summary>
    /// The kept passwords by station id. Empty when there are none or the file cannot be read (damaged, another Windows
    /// user's file, another PC): the DJ then types the password again, and the server says so when he forgets.
    /// </summary>
    public static Dictionary<string, string> Load(string path)
    {
        try
        {
            var bytes = UserOnlyFile.Read(path, Entropy);
            if (bytes == null) return new();
            var read = JsonSerializer.Deserialize<Dictionary<string, string>>(bytes) ?? new();
            foreach (var id in read.Where(p => string.IsNullOrEmpty(p.Value)).Select(p => p.Key).ToList()) read.Remove(id);
            return read;
        }
        catch (Exception) { return new(); }
    }

    /// <summary>Keeps exactly these passwords (no station with a password: no file). Throws when it cannot be written.</summary>
    public static void Save(string path, IReadOnlyDictionary<string, string> passwords)
    {
        if (passwords.Count == 0)
        {
            if (File.Exists(path)) File.Delete(path);       // throws when it cannot go: an old password must not stay behind
            UserOnlyFile.Delete(path);                      // and a temporary file left by a power cut
            return;
        }
        UserOnlyFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(passwords), Entropy);
    }
}
