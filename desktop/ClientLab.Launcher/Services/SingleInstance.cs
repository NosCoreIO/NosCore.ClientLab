using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace NosCore.ClientLab.Launcher.Services;

/// <summary>
/// One launcher window per data folder. Two launchers would share one set of builds, settings and game files; the
/// second start instead brings the running launcher forward and exits. The headless modes are not affected.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly FileStream held;
    private readonly string pipe;
    private readonly CancellationTokenSource stopped = new();
    private readonly Task listening;
    /// <summary>Raised on a background thread when another start asked this launcher to come forward.</summary>
    public event Action? Activated;
    public static SingleInstance? Current { get; private set; }

    private SingleInstance(FileStream held, string pipe)
    {
        this.held = held; this.pipe = pipe;
        listening = Task.Run(ListenAsync);
    }

    /// <summary>This process's claim on <paramref name="dataDirectory"/>, or null when a launcher already runs there
    /// (which was asked to come forward, or the player was told it runs).</summary>
    public static SingleInstance? Acquire(string dataDirectory, Action<string>? alreadyRunning = null)
    {
        var name = PipeName(dataDirectory);
        if (TryHold(dataDirectory, name) is { } instance) return instance;
        // A launcher that is closing no longer answers (Closing): this start waits for it to finish and takes over.
        for (var attempt = 0; attempt < 30; attempt++)
        {
            if (Signal(name)) return null;
            if (TryHold(dataDirectory, name) is { } next) return next;
        }
        (alreadyRunning ?? ShowMessage)("ClientLab is already running.");
        return null;
    }

    private static SingleInstance? TryHold(string dataDirectory, string name)
    {
        try
        {
            var instance = new SingleInstance(new FileStream(Path.Combine(dataDirectory, "launcher.instance"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None), name);
            Current ??= instance;
            return instance;
        }
        catch (IOException) { return null; }
    }

    /// <summary>Stops answering other starts while this launcher shuts down; it keeps the data folder until it exits.</summary>
    public void Closing()
    {
        stopped.Cancel();
        listening.Wait(TimeSpan.FromSeconds(1)); // The pipe accepts connections until it is closed.
    }

    private static string PipeName(string dataDirectory)
    {
        var path = Path.GetFullPath(dataDirectory).TrimEnd(Path.DirectorySeparatorChar);
        if (OperatingSystem.IsWindows()) path = path.ToLowerInvariant();
        return "NosCore.ClientLab." + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..24];
    }

    private async Task ListenAsync()
    {
        while (!stopped.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(pipe, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stopped.Token);
                Activated?.Invoke();
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { await Task.Delay(500); }
        }
    }

    private static bool Signal(string name)
    {
        try
        {
            // The new start was opened by the player, so it may hand the foreground to the window it brings forward.
            if (OperatingSystem.IsWindows()) AllowSetForegroundWindow(-1);
            using var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            // Connecting is the request: the running launcher comes forward when it accepts.
            client.Connect(500);
            return true;
        }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException) { return false; }
    }

    private static void ShowMessage(string text)
    {
        if (OperatingSystem.IsWindows()) MessageBox(IntPtr.Zero, text, "ClientLab", 0x40);
        else Console.Error.WriteLine(text);
    }

    public void Dispose()
    {
        Closing(); // The next holder's starts must not reach this listener.
        held.Dispose();
        if (Current == this) Current = null;
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr owner, string text, string caption, uint type);
}
