using TiroliaDJ.Core.Audio;
using TiroliaDJ.Core.Streaming;

namespace TiroliaDJ.Core;

/// <summary>
/// When a button needs a second "are you sure?". Only where one click cuts the listeners off or throws
/// away work that cannot be undone; asking everywhere would teach the DJs to click "yes" without reading. The question
/// always names the action on its buttons, and the safe answer is the default.
/// </summary>
public static class RiskyActions
{
    /// <summary>Stopping the stream cuts every listener off, but only while it is live.</summary>
    public static bool StopStreamNeedsConfirm(EncoderState stream) => stream == EncoderState.Live;

    /// <summary>How long after "Stream starten" a click on the same button still counts as the same press.</summary>
    public static readonly TimeSpan StartStreamGuard = TimeSpan.FromMilliseconds(900);

    /// <summary>
    /// A double click on "Stream starten" (review 25 nov, 2.2): the second click comes a moment after the first, while
    /// the stream is still connecting. It used to stop the stream again without a question, and the music with it. A
    /// click this soon after the start is the same press, so it does nothing.
    /// </summary>
    public static bool IsSecondClickOfStart(TimeSpan sinceStart) => sinceStart >= TimeSpan.Zero && sinceStart < StartStreamGuard;

    /// <summary>
    /// "Stop ook de muziek als ik de stream stop" is about the end of a show. A stream that never got on the air since
    /// it was started (still connecting, the server down, a wrong password) had no show: stopping that attempt leaves
    /// the music alone. Once it was live, also while it is trying to get back, stopping it ends the show.
    /// </summary>
    public static bool StopStreamAlsoStopsMusic(bool optionOn, bool wasLive) => optionOn && wasLive;

    /// <summary>
    /// Ejecting is harmless for a deck that only waits, and also for a DJ who is not streaming (stopping music on
    /// the PC is undone with one click); only the playing deck WHILE the stream is up is really on the air.
    /// </summary>
    public static bool EjectNeedsConfirm(DeckState deck, bool streaming) => streaming && deck == DeckState.Playing;

    /// <summary>Stop takes the playing deck off the air just like eject (pause does not ask: one click resumes it).</summary>
    public static bool StopNeedsConfirm(DeckState deck, bool streaming) => streaming && deck == DeckState.Playing;

    /// <summary>Clearing a queue of one is the same as removing that one track; more may hold requests that took work.</summary>
    public static bool ClearQueueNeedsConfirm(int tracksInQueue) => tracksInQueue > 1;

    /// <summary>Closing while something is on the air: music playing, or the stream live or still trying to connect.</summary>
    public static bool CloseNeedsConfirm(EncoderState stream, params DeckState[] decks)
        => stream is EncoderState.Live or EncoderState.Connecting || decks.Any(d => d == DeckState.Playing);
}
