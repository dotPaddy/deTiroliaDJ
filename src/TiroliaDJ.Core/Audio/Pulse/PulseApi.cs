using System.Runtime.InteropServices;

namespace TiroliaDJ.Core.Audio.Pulse;

/// <summary>
/// The thin layer over the PulseAudio client libraries. It talks to
/// PulseAudio itself or to PipeWire's Pulse interface, which is what Linux Mint 22 runs; both let two outputs
/// (speakers and headphones) go to different devices while the desktop keeps its sound, where raw ALSA
/// <c>hw:</c> devices would fight the sound server over the hardware.
/// <list type="bullet">
/// <item><c>pa_simple_*</c> (libpulse-simple.so.0): one blocking stream per call site; the pump threads live in
/// <see cref="PulseOut"/> and <see cref="PulseIn"/>.</item>
/// <item>The device lists use the asynchronous API (libpulse.so.0) on a private mainloop that exists only for the
/// duration of one call, on one thread; see <see cref="PulseDevices"/>.</item>
/// <item>Everything is 64-bit Linux only.</item>
/// </list>
/// </summary>
internal static class PulseApi
{
    private const string Simple = "libpulse-simple.so.0";
    private const string Pulse = "libpulse.so.0";

    // pa_stream_direction_t
    internal const int StreamPlayback = 1;
    internal const int StreamRecord = 2;
    // pa_sample_format_t
    internal const int SampleFloat32Le = 5;
    // pa_context_flags_t
    internal const int ContextNoAutoSpawn = 1;
    // pa_context_state_t
    internal const int ContextReady = 4;
    internal const int ContextFailed = 5;
    internal const int ContextTerminated = 6;
    // pa_operation_state_t
    internal const int OperationRunning = 0;

    /// <summary>pa_sample_spec: format, rate, channels (12 bytes; the padding byte count is fixed by the C layout).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct SampleSpec
    {
        public int Format;
        public uint Rate;
        public byte Channels;
    }

    /// <summary>pa_buffer_attr; uint.MaxValue means "let the server choose".</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct BufferAttr
    {
        public uint MaxLength, TLength, PreBuf, MinReq, FragSize;
        public static BufferAttr Default => new() { MaxLength = uint.MaxValue, TLength = uint.MaxValue, PreBuf = uint.MaxValue, MinReq = uint.MaxValue, FragSize = uint.MaxValue };
    }

    // ---------------------------------------------------------------- pa_simple (blocking streams)

    [DllImport(Simple, CharSet = CharSet.Ansi)]
    internal static extern IntPtr pa_simple_new(string? server, string name, int dir, string? dev, string stream_name,
        in SampleSpec ss, IntPtr map, in BufferAttr attr, out int error);

    [DllImport(Simple)]
    internal static extern int pa_simple_write(IntPtr s, byte[] data, nuint bytes, out int error);

    [DllImport(Simple)]
    internal static extern int pa_simple_read(IntPtr s, byte[] data, nuint bytes, out int error);

    [DllImport(Simple)]
    internal static extern void pa_simple_free(IntPtr s);

    // ---------------------------------------------------------------- async API, only for the device lists

    [DllImport(Pulse)] internal static extern IntPtr pa_mainloop_new();
    [DllImport(Pulse)] internal static extern void pa_mainloop_free(IntPtr m);
    [DllImport(Pulse)] internal static extern IntPtr pa_mainloop_get_api(IntPtr m);
    [DllImport(Pulse)] internal static extern int pa_mainloop_iterate(IntPtr m, int block, IntPtr retval);

    [DllImport(Pulse, CharSet = CharSet.Ansi)] internal static extern IntPtr pa_context_new(IntPtr api, string name);
    [DllImport(Pulse, CharSet = CharSet.Ansi)] internal static extern int pa_context_connect(IntPtr ctx, string? server, int flags, IntPtr spawnApi);
    [DllImport(Pulse)] internal static extern void pa_context_disconnect(IntPtr ctx);
    [DllImport(Pulse)] internal static extern void pa_context_unref(IntPtr ctx);
    [DllImport(Pulse)] internal static extern int pa_context_get_state(IntPtr ctx);

    internal delegate void InfoCallback(IntPtr ctx, IntPtr info, int eol, IntPtr userdata);

    [DllImport(Pulse)] internal static extern IntPtr pa_context_get_sink_info_list(IntPtr ctx, InfoCallback cb, IntPtr userdata);
    [DllImport(Pulse)] internal static extern IntPtr pa_context_get_source_info_list(IntPtr ctx, InfoCallback cb, IntPtr userdata);
    [DllImport(Pulse)] internal static extern int pa_operation_get_state(IntPtr op);
    [DllImport(Pulse)] internal static extern void pa_operation_unref(IntPtr op);

    [DllImport(Pulse)] private static extern IntPtr pa_strerror(int error);

    internal static string ErrorText(int error)
    {
        try { return Marshal.PtrToStringUTF8(pa_strerror(error)) ?? $"PulseAudio error {error}"; }
        catch { return $"PulseAudio error {error}"; }
    }

    /// <summary>
    /// The first fields of <c>pa_sink_info</c> and <c>pa_source_info</c> (they share this head, and libpulse only ever
    /// appends fields): the internal name at offset 0 and the human description at offset 16 on 64-bit Linux
    /// (<c>char*</c>, then <c>uint32_t</c> padded to 8, then <c>char*</c>).
    /// </summary>
    internal static (string Name, string Description)? ReadInfoHead(IntPtr info)
    {
        if (info == IntPtr.Zero) return null;
        var name = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(info, 0));
        var desc = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(info, 16));
        if (string.IsNullOrEmpty(name)) return null;
        return (name, string.IsNullOrEmpty(desc) ? name : desc);
    }
}
