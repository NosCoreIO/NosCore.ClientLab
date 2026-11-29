using System.Diagnostics;
using System.Runtime.InteropServices;
using Xilium.CefGlue;
using Xilium.CefGlue.Avalonia;
using Xilium.CefGlue.Common.Handlers;

namespace NosCore.ClientLab.Launcher;

/// <summary>
/// Follows each embedded browser from creation until Chromium has destroyed it. Chromium destroys a browser's window
/// from its own thread with a call that waits for the UI thread, so a browser must be closed while that thread still
/// handles messages: once it is blocked in <see cref="CefRuntime.Shutdown"/> a browser still open never closes.
/// </summary>
public static class BrowserLifetime
{
    private static readonly object gate = new();
    private static int open;
    private static TaskCompletionSource allClosed = Completed();

    public static bool AllClosed { get { lock (gate) return open == 0; } }

    /// <summary>Disposes the browser and completes once Chromium has destroyed it, or after <paramref name="timeout"/>.</summary>
    public static async Task CloseAsync(this AvaloniaCefBrowser browser, TimeSpan timeout)
    {
        var closed = browser.LifeSpanHandler is TrackedLifeSpan tracked ? tracked.Release() : Task.CompletedTask;
        browser.Dispose();
        try { await closed.WaitAsync(timeout); }
        catch (TimeoutException) { }
    }

    public static async Task WaitAllClosedAsync(TimeSpan timeout)
    {
        Task closed;
        lock (gate) closed = allClosed.Task;
        try { await closed.WaitAsync(timeout); }
        catch (TimeoutException) { }
    }

    /// <summary>After the UI has shut down: keeps this thread's window messages flowing until every browser is gone.</summary>
    public static void PumpUntilAllClosed(TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        while (!AllClosed && elapsed.Elapsed < timeout)
        {
            if (OperatingSystem.IsWindows())
                while (PeekMessage(out var message, IntPtr.Zero, 0, 0, 1))
                {
                    TranslateMessage(ref message);
                    DispatchMessage(ref message);
                }
            Thread.Sleep(10);
        }
    }

    /// <summary>Runs Chromium's shutdown, ending the process with <paramref name="exitCode"/> if it has not returned
    /// within <paramref name="timeout"/>.</summary>
    public static void Shutdown(int exitCode, TimeSpan timeout)
    {
        var finished = new ManualResetEventSlim();
        var watchdog = new Thread(() =>
        {
            if (finished.Wait(timeout)) return;
            if (OperatingSystem.IsWindows()) TerminateProcess(GetCurrentProcess(), (uint)exitCode);
            Environment.Exit(exitCode);
        }) { IsBackground = true, Name = "Browser shutdown watchdog" };
        watchdog.Start();
        try { CefRuntime.Shutdown(); }
        finally { finished.Set(); }
    }

    private static void Opened() { lock (gate) if (open++ == 0) allClosed = new(TaskCreationOptions.RunContinuationsAsynchronously); }

    private static void Closed() { lock (gate) if (--open == 0) allClosed.TrySetResult(); }

    private static TaskCompletionSource Completed()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    /// <summary>Set on every embedded browser (see <see cref="ExternalLinks.OpeningPopupsExternally"/>).</summary>
    internal class TrackedLifeSpan : LifeSpanHandler
    {
        private readonly object sync = new();
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool created, released;

        internal Task Release()
        {
            lock (sync)
            {
                released = true;
                // Never created: nothing to wait for. If Chromium creates it after all, OnAfterCreated closes it.
                if (!created) closed.TrySetResult();
            }
            return closed.Task;
        }

        protected override void OnAfterCreated(CefBrowser browser)
        {
            if (browser.IsPopup) return;
            bool close;
            lock (sync) { created = true; close = released; }
            Opened();
            if (close) browser.GetHost().CloseBrowser(true);
        }

        protected override void OnBeforeClose(CefBrowser browser)
        {
            if (browser.IsPopup) return;
            Closed();
            closed.TrySetResult();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Id;
        public IntPtr WParam, LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out Message message, IntPtr window, uint first, uint last, uint remove);
    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern IntPtr DispatchMessage(ref Message message);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);
}
