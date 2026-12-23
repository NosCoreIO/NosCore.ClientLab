using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using NosCore.ClientLab.Launcher.Services;
using Xilium.CefGlue;
using Xilium.CefGlue.Avalonia;
using Xilium.CefGlue.Common.Handlers;

namespace NosCore.ClientLab.Launcher;

public sealed class GameWindow : Window
{
    private const string StatsScript = "return window.gameFailed ? 'failed:' + window.gameFailed + ':' + (window.gameFailureAction || '') : " +
        "window.gameLoginRefusal ? 'refused:' + window.gameLoginRefusal : window.gameExited ? 'exited:' + (window.gameExitCode ?? 0) : window.gameStats ? JSON.stringify(window.gameStats) : ''";
    private static readonly Size DefaultChrome = new(16, 39);
    private readonly AvaloniaCefBrowser browser;
    private readonly Func<Task> closeRuntime;
    private readonly Action<GameWindowPlacement>? rememberPlacement;
    private readonly DispatcherTimer statsTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private (int Width, int Height) applied;
    private GameWindowPlacement placement;
    private WindowState beforeFullScreen = WindowState.Normal;
    private Task? closeTask;
    private bool allowClose, polling;
    private readonly QuitRequest exitRequest = new(TimeProvider.System);

    /// <summary>"start" when the game failed before it showed anything, "crash" when it stopped while running, "refused:"
    /// and the reason when the login server refused the login, or "exit N" when it quit on its own with a failure code; null when it closed normally.</summary>
    public string? Failure { get; private set; }
    /// <summary>The player chose to see what went wrong in the launcher.</summary>
    public bool DetailsRequested { get; private set; }
    /// <summary>Whether the player switched full screen on or off with F11 or Alt+Enter during this session.</summary>
    public bool FullScreenToggled { get; private set; }

    public GameWindow(string url, Func<Task> closeRuntime, GameWindowPlacement? saved = null, Action<GameWindowPlacement>? rememberPlacement = null)
    {
        this.closeRuntime = closeRuntime;
        this.rememberPlacement = rememberPlacement;
        Title = "NosTale";
        MinWidth = 640; MinHeight = 480;
        Background = Brushes.Black;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        placement = saved ?? new GameWindowPlacement(0, 0);
        var (width, height) = placement.HasResolution ? (placement.Width, placement.Height) : (1024, 768);
        var size = Fit(width, height, Screens.Primary, DefaultChrome);
        Width = size.Width; Height = size.Height;
        applied = placement.HasResolution ? (placement.Width, placement.Height) : default;
        var areas = Screens.All.Select(screen => (screen.WorkingArea.X, screen.WorkingArea.Y, screen.WorkingArea.Width, screen.WorkingArea.Height));
        if (placement.IsOnScreen(areas, Screens.Primary?.Scaling ?? 1))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(placement.X!.Value, placement.Y!.Value);
            Width = Math.Max(MinWidth, placement.WindowWidth!.Value); Height = Math.Max(MinHeight, placement.WindowHeight!.Value);
        }
        if (placement.Maximized) WindowState = WindowState.Maximized;
        browser = new AvaloniaCefBrowser { Address = url + (url.Contains('?') ? "&" : "?") + "desktop=1" }.OpeningPopupsExternally();
        // The page has the keyboard while the game runs, so the shortcuts are taken before Chromium hands keys to it.
        browser.KeyboardHandler = new FullScreenKeys(() => Dispatcher.UIThread.Post(ToggleFullScreen));
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F11 && e.KeyModifiers == KeyModifiers.None || e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Alt)
            { ToggleFullScreen(); e.Handled = true; }
        };
        Content = browser;
        statsTimer.Tick += async (_, _) => await PollStatsAsync();
        Opened += (_, _) => statsTimer.Start();
        // Like the native client's close button, this asks the game to quit: it confirms with the player and saves its
        // in-game options before exiting, and the window follows it. Closing again right away closes at once.
        Closing += async (_, e) =>
        {
            if (allowClose) return;
            e.Cancel = true;
            if (!exitRequest.Insisted && await RequestGameExitAsync()) { exitRequest.Ask(); return; }
            await CloseGameAsync();
        };
    }

    public Task CloseGameAsync() => closeTask ??= CloseCoreAsync();

    public void ToggleFullScreen()
    {
        if (allowClose) return;
        FullScreenToggled = true;
        if (WindowState == WindowState.FullScreen) WindowState = beforeFullScreen;
        else { beforeFullScreen = WindowState; WindowState = WindowState.FullScreen; }
    }

    // Normal-state bounds are kept as they change, so a window closed maximised or full screen still reopens where it was.
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ClientSizeProperty || change.Property == WindowStateProperty) TrackBounds();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        PositionChanged += (_, _) => TrackBounds();
        TrackBounds();
    }

    private void TrackBounds()
    {
        if (!IsVisible || allowClose) return;
        if (WindowState == WindowState.Normal)
            placement = placement with { X = Position.X, Y = Position.Y, WindowWidth = ClientSize.Width, WindowHeight = ClientSize.Height, Maximized = false };
        else if (WindowState == WindowState.Maximized) placement = placement with { Maximized = true };
    }

    private void Remember()
    {
        try { rememberPlacement?.Invoke(placement); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private async Task CloseCoreAsync()
    {
        statsTimer.Stop();
        TrackBounds();
        Remember();
        var closed = browser.CloseAsync(TimeSpan.FromSeconds(5)); Content = null;
        try { await closeRuntime(); }
        finally { await closed; allowClose = true; Close(); }
    }

    private async Task<bool> RequestGameExitAsync()
    {
        try { return await browser.EvaluateJavaScript<bool>("return window.closeGame ? window.closeGame() : false"); }
        catch (Exception) { return false; /* the page never loaded or is already gone */ }
    }

    // The page publishes the frames it showed in the last second and the size the game rendered at, or that the game
    // failed or quit.
    private async Task PollStatsAsync()
    {
        if (polling || allowClose) return;
        polling = true;
        try
        {
            var json = await browser.EvaluateJavaScript<string>(StatsScript);
            if (json.StartsWith("failed:", StringComparison.Ordinal))
            {
                // The page shows what happened and offers to close; the window stays until the player chooses.
                var parts = json.Split(':');
                Failure = parts[1];
                if (parts[2] is "logs" or "close") { DetailsRequested = parts[2] == "logs"; _ = CloseGameAsync(); }
                return;
            }
            if (json.StartsWith("refused:", StringComparison.Ordinal))
            {
                Failure = json;
                _ = CloseGameAsync();
                return;
            }
            if (json.StartsWith("exited:", StringComparison.Ordinal))
            {
                if (!exitRequest.Answered && json != "exited:0") Failure = "exit " + json[7..];
                _ = CloseGameAsync();
                return;
            }
            if (string.IsNullOrEmpty(json)) return;
            using var stats = JsonDocument.Parse(json);
            var fps = stats.RootElement.GetProperty("fps").GetInt32();
            var width = stats.RootElement.GetProperty("w").GetInt32();
            var height = stats.RootElement.GetProperty("h").GetInt32();
            Title = $"NosTale  ·  {fps} fps";
            if (width >= 320 && height >= 240 && (width, height) != applied)
            {
                applied = (width, height);
                ApplyResolution(width, height);
                placement = placement with { Width = width, Height = height };
                TrackBounds();
                Remember();
            }
        }
        catch (Exception) { /* the page is still loading or navigating */ }
        finally { polling = false; }
    }

    // One game pixel per physical screen pixel when it fits, so small text stays sharp; otherwise the largest size
    // that fits the screen. A window the player maximised or resized keeps its size.
    private void ApplyResolution(int width, int height)
    {
        if (WindowState != WindowState.Normal) return;
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        var chrome = FrameSize is { } frame ? new Size(frame.Width - ClientSize.Width, frame.Height - ClientSize.Height) : DefaultChrome;
        var size = Fit(width, height, screen, chrome);
        Width = size.Width; Height = size.Height;
        if (screen is null) return;
        var area = screen.WorkingArea;
        var frameWidth = (int)Math.Ceiling((size.Width + chrome.Width) * screen.Scaling);
        var frameHeight = (int)Math.Ceiling((size.Height + chrome.Height) * screen.Scaling);
        Position = new PixelPoint(area.X + Math.Max(0, (area.Width - frameWidth) / 2), area.Y + Math.Max(0, (area.Height - frameHeight) / 2));
    }

    private static Size Fit(int width, int height, Screen? screen, Size chrome)
    {
        var scaling = screen?.Scaling ?? 1;
        double w = width / scaling, h = height / scaling;
        if (screen is not null)
        {
            var maxWidth = screen.WorkingArea.Width / scaling - chrome.Width;
            var maxHeight = screen.WorkingArea.Height / scaling - chrome.Height;
            if (w > maxWidth || h > maxHeight)
            {
                var shrink = Math.Min(maxWidth / w, maxHeight / h);
                w *= shrink; h *= shrink;
            }
        }
        return new Size(Math.Floor(w), Math.Floor(h));
    }

    private sealed class FullScreenKeys(Action toggle) : KeyboardHandler
    {
        private const int F11 = 0x7A, Enter = 0x0D;

        protected override bool OnPreKeyEvent(CefBrowser browser, CefKeyEvent keyEvent, IntPtr osEvent, out bool isKeyboardShortcut)
        {
            isKeyboardShortcut = false;
            var alt = (keyEvent.Modifiers & CefEventFlags.AltDown) != 0;
            if (!(keyEvent.WindowsKeyCode == F11 && !alt || keyEvent.WindowsKeyCode == Enter && alt)) return false;
            if (keyEvent.EventType == CefKeyEventType.RawKeyDown) toggle();
            return true;
        }
    }
}
