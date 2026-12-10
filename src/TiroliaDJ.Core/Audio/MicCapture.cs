using System.Runtime.InteropServices;
using NAudio.Wave;
using TiroliaDJ.Core.Audio.Pulse;

namespace TiroliaDJ.Core.Audio;

/// <summary>
/// Records from a microphone (USB microphone, mixing console with a USB interface, or the sound card input of the
/// motherboard) and feeds it to the <see cref="MicChannel"/>: WinMM on Windows, the sound server on Linux, in the
/// same 20 ms chunks either way.
/// </summary>
public sealed class MicCapture : IDisposable
{
    /// <summary>The microphone hands over its audio in chunks of this length; <see cref="MicChannel"/> keeps room for one.</summary>
    internal const int ChunkMilliseconds = 20;

    private readonly MicChannel _mic;
    private readonly object _gate = new();     // Start and Stop come from the UI thread AND the engine's device watcher
    private WaveInEvent? _in;
    private PulseIn? _pulseIn;
    private float[] _buf = new float[4096];

    public MicCapture(MicChannel mic) => _mic = mic;

    public bool IsRunning => (_in != null || _pulseIn != null) && !_failed;
    private volatile bool _failed;
    private volatile string? _openDevice;          // null = not recording, "" = the standard input, otherwise its name

    /// <summary>
    /// True when recording from the device this name points to right now. False after a failed start, or when the
    /// device was missing at start-up (the default input was used) and has been plugged in since.
    /// </summary>
    public bool IsOpenOn(string? deviceName) => IsRunning && AudioEngine.SameDevice(deviceName, _openDevice);

    /// <summary>The device recording runs on right now ("" = the standard input), for the engine's Linux device watcher.</summary>
    internal string? OpenDevice => _openDevice;

    /// <summary>True when an input device with this name is connected (an empty name is the system default).</summary>
    public static bool DeviceAvailable(string? name)
    {
        if (OperatingSystem.IsLinux())
        {
            var inputs = PulseDevices.Inputs();
            return string.IsNullOrWhiteSpace(name) ? inputs.Count > 0 : PulseDevices.Find(inputs, name) != null;
        }
        if (!OperatingSystem.IsWindows()) return false;
        if (string.IsNullOrWhiteSpace(name)) return WaveInterop.waveInGetNumDevs() > 0;
        for (int i = 0; i < WaveInterop.waveInGetNumDevs(); i++)
        {
            var n = Caps(i).ProductName;
            if (name.StartsWith(n, StringComparison.OrdinalIgnoreCase) || n.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
    /// <summary>Raised when the device stops unexpectedly (unplugged USB microphone).</summary>
    public event Action<string>? Failed;

    public static IReadOnlyList<string> ListDevices()
    {
        if (OperatingSystem.IsLinux()) return PulseDevices.Inputs().Select(d => d.Description).ToList();
        var list = new List<string>();
        if (!OperatingSystem.IsWindows()) return list;
        for (int i = 0; i < WaveInterop.waveInGetNumDevs(); i++) list.Add(Caps(i).ProductName);
        return list;
    }

    private static WaveInCapabilities Caps(int i)
    {
        WaveInterop.waveInGetDevCaps((IntPtr)i, out var caps, Marshal.SizeOf<WaveInCapabilities>());
        return caps;
    }

    private static int FindDevice(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return -1;                       // WAVE_MAPPER: the default input
        for (int i = 0; i < WaveInterop.waveInGetNumDevs(); i++)
        {
            var n = Caps(i).ProductName;                                      // WinMM cuts names at 31 characters
            if (name.StartsWith(n, StringComparison.OrdinalIgnoreCase) || n.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return -1;
    }

    public void Start(string? deviceName)
    {
        lock (_gate)
        {
            StopCore();
            if (OperatingSystem.IsLinux()) { StartPulse(deviceName); return; }
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Microphone input is implemented for Windows and Linux.");
            int device = FindDevice(deviceName);
            if (!string.IsNullOrWhiteSpace(deviceName) && device < 0)
                throw new InvalidOperationException($"Microphone '{deviceName}' is not connected.");   // never record from another input instead
            var input = new WaveInEvent
            {
                DeviceNumber = device,
                WaveFormat = new WaveFormat(44100, 16, 1),
                BufferMilliseconds = ChunkMilliseconds,
                NumberOfBuffers = 4,
            };
            input.DataAvailable += OnData;
            input.RecordingStopped += (_, e) =>
            {
                if (!ReferenceEquals(input, _in)) return;                        // stopped on purpose
                if (e.Exception != null) { _failed = true; Failed?.Invoke(e.Exception.Message); }
            };
            _failed = false;
            _mic.CaptureStarted();
            _in = input;                              // before starting: a device that dies at once reports through the field check above
            _openDevice = device < 0 ? "" : Caps(device).ProductName;
            try { input.StartRecording(); }
            catch { _in = null; _openDevice = null; throw; }
        }
    }

    /// <summary>The Linux side of <see cref="Start"/>: the same rules, with sound-server devices. Runs under <see cref="_gate"/>.</summary>
    private void StartPulse(string? deviceName)
    {
        var hit = PulseDevices.Find(PulseDevices.Inputs(), deviceName);
        if (!string.IsNullOrWhiteSpace(deviceName) && hit == null)
            throw new InvalidOperationException($"Microphone '{deviceName}' is not connected.");   // never record from another input instead
        var input = new PulseIn(hit?.Name);
        input.Chunk += (buf, frames) => _mic.Feed(buf, frames);
        input.Failed += message =>
        {
            if (!ReferenceEquals(input, _pulseIn)) return;                     // stopped on purpose
            _failed = true; Failed?.Invoke(message);
        };
        _failed = false;
        _mic.CaptureStarted();
        _pulseIn = input;                             // before Start: a stream that dies on its very first read reports through the field check above
        _openDevice = hit?.Description ?? "";
        try { input.Start(); }                        // a refusing device throws here
        catch { _pulseIn = null; _openDevice = null; throw; }
    }

    /// <summary>
    /// Stops only when recording still runs on exactly this device: the engine's Linux device watcher decided from a
    /// list that may be a second old, so the check and the stop happen under one lock, and a microphone the DJ just
    /// restarted on another device is left alone. Returns whether it stopped anything.
    /// </summary>
    internal bool StopIfOpenOn(string device)
    {
        lock (_gate)
        {
            if (!IsRunning || _openDevice != device) return false;
            StopCore();
            return true;
        }
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        int frames = e.BytesRecorded / 2;
        if (_buf.Length < frames) _buf = new float[frames];
        for (int i = 0; i < frames; i++) _buf[i] = BitConverter.ToInt16(e.Buffer, i * 2) / 32768f;
        _mic.Feed(_buf, frames);
    }

    public void Stop()
    {
        lock (_gate) StopCore();
    }

    private void StopCore()                           // runs under _gate
    {
        var pulse = _pulseIn; _pulseIn = null;
        try { pulse?.Dispose(); } catch (Exception ex) { Log.Warn("Closing the microphone failed: " + ex.Message); }
        var input = _in; _in = null;
        if (input == null) return;
        try { input.StopRecording(); } catch { }
        try { input.Dispose(); } catch (Exception ex) { Log.Warn("Closing the microphone failed: " + ex.Message); }
    }

    public void Dispose() => Stop();
}
