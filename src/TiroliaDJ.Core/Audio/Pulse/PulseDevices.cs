namespace TiroliaDJ.Core.Audio.Pulse;

/// <summary>A playback or recording device as the sound server reports it.</summary>
/// <param name="Name">The internal name streams are opened with (<c>alsa_output.pci-0000_00_1b.0.analog-stereo</c>).</param>
/// <param name="Description">What the DJ sees and what the settings store ("Ingebouwd geluid Analoog stereo").</param>
internal sealed record PulseDevice(string Name, string Description);

/// <summary>
/// Lists the sound server's playback and recording devices. The settings store the description, like they store the
/// WinMM product name on Windows, so a settings file carried from one PC to another still reads sensibly; a stream is
/// then opened on the matching internal name.
/// </summary>
internal static class PulseDevices
{
    /// <summary>
    /// The device lists wait at most this long for the sound server. Short on purpose: the recovery timer asks on the
    /// UI thread, and a server that answers at all answers in milliseconds; only a hung one runs into this.
    /// </summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1.5);
    /// <summary>One answer serves every caller in this window (the settings dialog asks several times in a row).</summary>
    internal static readonly TimeSpan CacheFor = TimeSpan.FromMilliseconds(900);

    private sealed class Slot
    {
        public long At = long.MinValue;
        public List<PulseDevice>? Result;
        public bool Refreshing;     // one server question at a time; everyone else gets the last answer
        public bool Down;           // the last question got no answer: nobody waits for the server again, a background try does
    }
    private static readonly Slot SinkSlot = new(), SourceSlot = new();

    public static IReadOnlyList<PulseDevice> Outputs() => OutputsOrNull() ?? [];

    /// <summary>Recording devices. The monitor of each output ("what is playing") is left out: it is not a microphone.</summary>
    public static IReadOnlyList<PulseDevice> Inputs() => InputsOrNull() ?? [];

    /// <summary>Null when the sound server gave no answer - which says nothing about the devices themselves.</summary>
    public static IReadOnlyList<PulseDevice>? OutputsOrNull() => Cached(sinks: true);

    public static IReadOnlyList<PulseDevice>? InputsOrNull() =>
        Cached(sinks: false)?.Where(d => !d.Name.EndsWith(".monitor", StringComparison.Ordinal)).ToList();

    /// <summary>
    /// A live server answers in milliseconds, so a fresh answer is fetched on the caller's thread. A server that gave
    /// no answer last time is marked down: callers then get the old answer (or null) at once and a background try
    /// brings the lists back when the server does - the recovery timer runs on the UI thread, which must never sit
    /// out the full <see cref="Timeout"/> every few seconds.
    /// </summary>
    private static List<PulseDevice>? Cached(bool sinks)
    {
        var slot = sinks ? SinkSlot : SourceSlot;
        bool mine, down;
        lock (slot)
        {
            if (Environment.TickCount64 - slot.At <= CacheFor.TotalMilliseconds) return slot.Result;
            down = slot.Down;
            mine = !slot.Refreshing;
            if (mine) slot.Refreshing = true;
        }
        if (!mine) { lock (slot) return slot.Result; }            // someone is asking already: stale beats stalling
        if (!down) return Refresh(slot, sinks);
        ThreadPool.QueueUserWorkItem(_ => Refresh(slot, sinks));
        lock (slot) return slot.Result;
    }

    private static List<PulseDevice>? Refresh(Slot slot, bool sinks)
    {
        List<PulseDevice>? fresh = null;
        try { fresh = List(sinks); }
        finally
        {
            lock (slot)
            {
                slot.At = Environment.TickCount64;
                slot.Result = fresh;
                slot.Down = fresh == null;
                slot.Refreshing = false;
            }
        }
        return fresh;
    }

    /// <summary>
    /// The device a saved setting points to. The same lenient rule as on Windows (one name may start with the other,
    /// so a renamed or truncated entry still matches), against the description first and the internal name second.
    /// </summary>
    public static PulseDevice? Find(IEnumerable<PulseDevice> devices, string? wanted)
    {
        if (string.IsNullOrWhiteSpace(wanted)) return null;                   // null = the server's default device
        var all = devices.ToList();
        return all.FirstOrDefault(d => Matches(wanted, d.Description)) ?? all.FirstOrDefault(d => Matches(wanted, d.Name));
    }

    private static bool Matches(string wanted, string candidate) =>
        candidate.Length > 0 &&
        (wanted.StartsWith(candidate, StringComparison.OrdinalIgnoreCase) || candidate.StartsWith(wanted, StringComparison.OrdinalIgnoreCase));

    /// <summary>Null when there is no sound server (or no libpulse): the caller then offers only the standard device.</summary>
    private static List<PulseDevice>? List(bool sinks)
    {
        IntPtr loop = IntPtr.Zero, ctx = IntPtr.Zero, op = IntPtr.Zero;
        try
        {
            loop = PulseApi.pa_mainloop_new();
            if (loop == IntPtr.Zero) return null;
            ctx = PulseApi.pa_context_new(PulseApi.pa_mainloop_get_api(loop), "TiroliaDJ");
            if (ctx == IntPtr.Zero) return null;
            // NOAUTOSPAWN: asking for a list must never fork a sound server into being
            if (PulseApi.pa_context_connect(ctx, null, PulseApi.ContextNoAutoSpawn, IntPtr.Zero) < 0) return null;

            var deadline = Environment.TickCount64 + (long)Timeout.TotalMilliseconds;
            bool Wait(Func<bool> done)
            {
                while (!done())
                {
                    if (Environment.TickCount64 > deadline) return false;
                    if (PulseApi.pa_mainloop_iterate(loop, 0, IntPtr.Zero) < 0) return false;   // without blocking: a deadline needs the clock
                    Thread.Sleep(2);
                }
                return true;
            }

            int state = 0;
            if (!Wait(() => (state = PulseApi.pa_context_get_state(ctx)) is PulseApi.ContextReady or PulseApi.ContextFailed or PulseApi.ContextTerminated)
                || state != PulseApi.ContextReady) return null;

            var found = new List<PulseDevice>();
            bool ended = false;
            // the delegate must outlive the operation; the local variable keeps it alive until the method returns
            PulseApi.InfoCallback cb = (_, info, eol, _) =>
            {
                if (eol != 0) { ended = true; return; }
                if (PulseApi.ReadInfoHead(info) is { } head) found.Add(new PulseDevice(head.Name, head.Description));
            };
            op = sinks ? PulseApi.pa_context_get_sink_info_list(ctx, cb, IntPtr.Zero)
                       : PulseApi.pa_context_get_source_info_list(ctx, cb, IntPtr.Zero);
            if (op == IntPtr.Zero) return null;
            if (!Wait(() => ended || PulseApi.pa_operation_get_state(op) != PulseApi.OperationRunning)) return null;
            GC.KeepAlive(cb);
            return found;
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
        finally
        {
            if (op != IntPtr.Zero) PulseApi.pa_operation_unref(op);
            if (ctx != IntPtr.Zero) { PulseApi.pa_context_disconnect(ctx); PulseApi.pa_context_unref(ctx); }
            if (loop != IntPtr.Zero) PulseApi.pa_mainloop_free(loop);
        }
    }
}
