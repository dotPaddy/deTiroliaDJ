using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TiroliaDJ.Core.Website;

/// <summary>
/// The website's login for this PC: the account number and the 64-character token the website gave at the login. The
/// token is a key to the account, so <see cref="ToString"/> never shows it (logs, debugger, exceptions).
/// </summary>
public sealed record WebsiteToken(string BaseUrl, int Uid, string Token)
{
    private static readonly Regex Shape = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    /// <summary>A token as the website hands it out: 64 lowercase hex characters, for an account number above 0.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsWellFormed => Uid > 0 && Token != null && Shape.IsMatch(Token) && WebsiteAddress.Normalize(BaseUrl) != null;

    /// <summary>The value of the <c>X-TiroliaDJ-Auth</c> header.</summary>
    internal string Header => $"{Uid}.{Token}";

    public override string ToString() => $"WebsiteToken {{ BaseUrl = {BaseUrl}, Uid = {Uid}, Token = (hidden) }}";
}

/// <summary>Where the login is kept between starts (tests use one in memory).</summary>
public interface IWebsiteTokenStore
{
    /// <summary>The kept login, or null when there is none or it cannot be read (then the DJ simply logs in again).</summary>
    WebsiteToken? Load();
    /// <summary>Keeps the login; throws when it cannot be written.</summary>
    void Save(WebsiteToken token);
    /// <summary>Forgets the login (log out, refused by the website, other website address).</summary>
    void Clear();
}

/// <summary>
/// Keeps the login token outside <c>settings.json</c>, so it is never in its backup, in an "unreadable" copy or in a
/// clone. One login per user account of the PC; the password is never stored. How the file is kept is in
/// <see cref="UserOnlyFile"/>:
/// <list type="bullet">
/// <item><b>Windows:</b> <c>website.token</c> in the data folder, encrypted with DPAPI for the current Windows user: a
/// copy of the file is useless for anybody else, also on another PC.</item>
/// <item><b>Linux:</b> <c>$XDG_STATE_HOME/TiroliaDJ/website.token</c> (else <c>~/.local/state/TiroliaDJ/</c>): outside
/// the data folder that DJs send in for support, readable only by the user.</item>
/// </list>
/// </summary>
public sealed class WebsiteTokenStore : IWebsiteTokenStore
{
    public const string FileName = "website.token";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("TiroliaDJ website token v1");
    private readonly object _gate = new();

    public string FilePath { get; }

    public WebsiteTokenStore() : this(DefaultPath) { }

    /// <summary>Tests use a file in a folder of their own.</summary>
    internal WebsiteTokenStore(string path) { FilePath = path; }

    /// <summary>The file for this PC and user (see the class remarks).</summary>
    public static string DefaultPath => UserOnlyFile.DefaultPath(FileName);

    /// <summary>Where the file lives on Linux; see <see cref="UserOnlyFile.UnixPath"/>.</summary>
    internal static string UnixPath(string? dataFolder, string? xdgStateHome, string home) =>
        UserOnlyFile.UnixPath(dataFolder, xdgStateHome, home, FileName);

    public WebsiteToken? Load()
    {
        lock (_gate)
        {
            try
            {
                var bytes = UserOnlyFile.Read(FilePath, Entropy);
                if (bytes == null) return null;
                var token = JsonSerializer.Deserialize<WebsiteToken>(bytes);
                return token is { IsWellFormed: true } ? token : null;
            }
            catch (Exception) { return null; }        // damaged, another Windows user's file, half written: log in again
        }
    }

    public void Save(WebsiteToken token)
    {
        if (!token.IsWellFormed) throw new ArgumentException("Not a website token", nameof(token));
        lock (_gate) UserOnlyFile.Write(FilePath, JsonSerializer.SerializeToUtf8Bytes(token), Entropy);
    }

    public void Clear()
    {
        lock (_gate) UserOnlyFile.Delete(FilePath);
    }
}
