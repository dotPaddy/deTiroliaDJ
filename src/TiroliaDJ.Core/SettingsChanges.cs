using System.Text.Json;
using TiroliaDJ.Core.Streaming;

namespace TiroliaDJ.Core;

/// <summary>
/// Decides whether pressing OK in Settings needs the stream to reconnect. Everything else (language, skin, levelling,
/// the "now playing" template ...) applies without interrupting the broadcast. Sound devices are decided by the audio
/// engine itself (<c>MainOpenOn</c>, <c>CueOpenOn</c>, <c>MicOpenOn</c>): it compares the device that is really open
/// with the one the settings point to, which also catches a device that failed or was plugged in later.
/// </summary>
public static class SettingsChanges
{
    public static bool StreamConnectionChanged(AppSettings before, AppSettings after) =>
        ConnectionKey(before.Stream) != ConnectionKey(after.Stream);

    /// <summary>
    /// Everything the server receives when the stream connects. The caption template and the characters of the title
    /// are left out: title updates are sent on their own, without reconnecting. New stream settings are included
    /// automatically.
    /// </summary>
    private static string ConnectionKey(StreamSettings? s)
    {
        if (s == null) return "";
        var copy = JsonSerializer.Deserialize<StreamSettings>(JsonSerializer.Serialize(s))!;
        copy.CaptionTemplate = "";
        copy.TitleCharacters = TitleCharacters.AllCharacters;
        return JsonSerializer.Serialize(copy);
    }
}
