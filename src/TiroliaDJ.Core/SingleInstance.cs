using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace TiroliaDJ.Core;

/// <summary>
/// Makes sure TiroliaDJ runs only once per data folder. Two copies would mean two Auto DJs on the same
/// library, queue and settings, and two streams fighting over the server. A second start asks the running copy to come
/// to the front and then ends.
/// <list type="bullet">
/// <item>A named mutex says whether a copy runs. If a copy crashed, its mutex is "abandoned" and simply taken over.</item>
/// <item>A named pipe (a local socket on Linux) carries the request to come to the front. Only the same user can
/// connect, and the only thing it understands is "show".</item>
/// </list>
/// A different data folder (<c>TIROLIADJ_DATA</c>, used by tests and screenshots) is a different name, so it may run
/// next to the normal copy.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly string _pipe;
    private readonly CancellationTokenSource _stop = new();
    private Task? _listener;

    /// <summary>The copy of this process, once acquired (the app asks it to tell when it should come to the front).</summary>
    public static SingleInstance? Current { get; set; }

    /// <summary>Another start asked this copy to come to the front. Raised on a background thread.</summary>
    public event Action? ShowRequested;

    private SingleInstance(Mutex mutex, string name) { _mutex = mutex; _pipe = PipeName(name); }

    /// <summary>A name for the data folder, the same for every start that uses it.</summary>
    public static string NameFor(string dataFolder)
    {
        var key = Path.GetFullPath(dataFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();
        return "TiroliaDJ-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];
    }

    private static string PipeName(string name) => name + "-show";

    /// <summary>Claims the name for this process; null when another copy already has it.</summary>
    public static SingleInstance? TryAcquire(string name)
    {
        // Not limited to the current session: on Linux the default is per session, so a start from a terminal and one
        // from the menu would both run. Only this user can see it.
        var mutex = new Mutex(name, new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
        bool owned;
        try { owned = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { owned = true; }               // the previous copy crashed: ours now
        if (owned) return new SingleInstance(mutex, name);
        mutex.Dispose();
        return null;
    }

    /// <summary>Starts waiting for "come to the front" requests from later starts.</summary>
    public void StartListening()
    {
        _listener ??= Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(_pipe, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                                                                 PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(_stop.Token);
                    if (await ReadWord(server) == "show") ShowRequested?.Invoke();
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    Log.Warn("Listening for a second start failed", ex);
                    try { await Task.Delay(1000, _stop.Token); } catch (OperationCanceledException) { return; }
                }
            }
        });
    }

    /// <summary>Reads at most a few letters, for at most two seconds: nothing on the other end can make this hang or grow.</summary>
    private async Task<string> ReadWord(Stream s)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        var buf = new byte[16];
        int n = 0;
        try
        {
            while (n < buf.Length)
            {
                int r = await s.ReadAsync(buf.AsMemory(n), limit.Token);
                if (r == 0) break;
                n += r;
                if (Array.IndexOf(buf, (byte)'\n', 0, n) >= 0) break;
            }
        }
        catch (OperationCanceledException) when (!_stop.IsCancellationRequested) { }
        return Encoding.ASCII.GetString(buf, 0, n).Split('\n')[0].Trim();
    }

    /// <summary>
    /// Asks the copy that runs to come to the front. False when it does not answer within <paramref name="timeout"/>
    /// (still starting, or hanging).
    /// </summary>
    public static bool SignalExisting(string name, TimeSpan timeout)
    {
        try
        {
            // This process was just started by the DJ, so Windows lets it hand its right to the foreground to another.
            if (OperatingSystem.IsWindows()) AllowSetForegroundWindow(-1);
            using var client = new NamedPipeClientStream(".", PipeName(name), PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect((int)timeout.TotalMilliseconds);
            client.Write("show\n"u8);
            client.Flush();
            return true;
        }
        catch (Exception) { return false; }
    }

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener?.Wait(2000); } catch { }
        try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }  // not owned by this thread: closing the handle is enough
        _mutex.Dispose();
        _stop.Dispose();
    }
}
