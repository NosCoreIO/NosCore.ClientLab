using Avalonia;
using Xilium.CefGlue;
using Xilium.CefGlue.Common;

namespace NosCore.ClientLab.Launcher;

internal static class Program
{
    public static string[] Arguments { get; private set; } = [];
    public static string DataDirectory { get; private set; } = "";
    private static bool browserInitialized;
    /// <summary>Set when the player restarts into a staged launcher update; the bootstrap applies it on that exit code.</summary>
    public static bool RestartRequested { get; set; }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "--recompile")
        {
            Environment.Exit(NosCore.ClientLab.Recompiler.Program.Main(args[1..]));
            return 0;
        }
        Arguments = args;
        DataDirectory = Option("--data-dir") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NosCore.ClientLab");
        Directory.CreateDirectory(DataDirectory);
        if (args.FirstOrDefault() == "--compile")
        {
            AttachParentConsole();
            return Services.CompileCommand.RunAsync(args, DataDirectory).GetAwaiter().GetResult();
        }
        if (args.FirstOrDefault() == "--prepare")
        {
            AttachParentConsole();
            return Services.PrepareCommand.RunAsync(DataDirectory).GetAwaiter().GetResult();
        }
        if (args.FirstOrDefault() == "--build-host")
        {
            AttachParentConsole();
            return Services.CompileCommand.RunHostAsync(args, DataDirectory).GetAwaiter().GetResult();
        }
        if (args.Contains("--serve"))
        {
            AttachParentConsole();
            return Services.ServeCommand.RunAsync(args, DataDirectory).GetAwaiter().GetResult();
        }
        if (args.Contains("--browser"))
        {
            AttachParentConsole();
            RunBrowserAsync(args).GetAwaiter().GetResult();
            return 0;
        }
        if (!args.Contains("--game-url") && Services.SingleInstance.Acquire(DataDirectory) is null) return 0;
        var exitCode = 1;
        try { exitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args); }
        finally
        {
            if (browserInitialized)
            {
                BrowserLifetime.PumpUntilAllClosed(TimeSpan.FromSeconds(5));
                BrowserLifetime.Shutdown(ExitCode(exitCode), TimeSpan.FromSeconds(10));
            }
        }
        return ExitCode(exitCode);
    }

    private static int ExitCode(int exitCode) => RestartRequested ? NosCore.ClientLab.Updates.LauncherUpdate.RestartExitCode : exitCode;

    public static string? Option(string name)
    {
        var index = Array.IndexOf(Arguments, name);
        return index >= 0 && index + 1 < Arguments.Length ? Arguments[index + 1] : null;
    }

    private static async Task RunBrowserAsync(string[] args)
    {
        var port = int.TryParse(Option("--port"), out var configuredPort) ? configuredPort : 0;
        if (port is < 0 or > 65535) throw new ArgumentException("Choose a port between 1 and 65535, or 0 for an available port.");
        await using var server = new Services.BrowserLauncher(Services.SourceAssets.Resolve(), DataDirectory, port, !args.Contains("--no-prepare"));
        Console.WriteLine("ClientLab browser launcher: " + server.BrowserUrl);
        if (!args.Contains("--no-open"))
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(server.BrowserUrl) { UseShellExecute = true });
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += handler;
        try { await Task.Delay(Timeout.Infinite, stop.Token); } catch (OperationCanceledException) { }
        finally { Console.CancelKeyPress -= handler; }
    }

    // ClientLab.exe is a GUI-subsystem program, so a terminal that starts it shows none of its output. The headless
    // modes print their URL, so they join the starting terminal's console; redirected output (a script reading the
    // URL from a pipe) already works and is left alone.
    private static void AttachParentConsole()
    {
        if (!OperatingSystem.IsWindows() || Console.IsOutputRedirected) return;
        if (AttachConsole(-1))
        {
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
            Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .LogToTrace();

    public static void InitializeBrowser()
    {
        if (browserInitialized) return;
        var settings = new CefSettings
        {
            RootCachePath = Path.Combine(DataDirectory, "browser"),
            WindowlessRenderingEnabled = false
        };
        // Diagnostics only: CLIENTLAB_DEVTOOLS_PORT exposes the embedded pages to DevTools/CDP on loopback.
        if (int.TryParse(Environment.GetEnvironmentVariable("CLIENTLAB_DEVTOOLS_PORT"), out var devtools) && devtools is > 1024 and < 65536)
            settings.RemoteDebuggingPort = devtools;
        CefRuntimeLoader.Initialize(settings, flags:
        [
            // On dual-GPU machines Chromium renders on the integrated GPU unless asked; prefer the discrete one. Machines
            // without a usable GPU still get WebGL from Chromium's fallback or, failing that, the game's software rasteriser.
            new KeyValuePair<string, string>("force_high_performance_gpu", "1"),
            // The game advances one frame per page refresh. Chromium may judge a browser embedded in another window as
            // occluded or in the background and throttle its refreshes to a few per second; the game must never be.
            new KeyValuePair<string, string>("disable-features", "CalculateNativeWinOcclusion"),
            new KeyValuePair<string, string>("disable-backgrounding-occluded-windows", "1"),
            new KeyValuePair<string, string>("disable-renderer-backgrounding", "1"),
            new KeyValuePair<string, string>("disable-background-timer-throttling", "1"),
        ]);
        browserInitialized = true;
    }
}
