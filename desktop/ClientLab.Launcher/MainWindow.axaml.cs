using Avalonia.Controls;
using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using NosCore.ClientLab.Launcher.ViewModels;
using NosCore.ClientLab.Launcher.Services;
using Xilium.CefGlue;
using Xilium.CefGlue.Avalonia;

namespace NosCore.ClientLab.Launcher;

public partial class MainWindow : Window
{
    private readonly MainViewModel model = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private GameWindow? gameWindow;
    private Window? packetWindow;
    private bool browserInitialized;
    private AvaloniaCefBrowser? identityBrowser;
    private GameforgeBrowserIdentity? identityCollector;
    private Task<IGameforgeIdentity>? identityCreation;
    private string? identityInstallation;
    private int identityGeneration;
    private bool closing, shuttingDown;
    private readonly QuitRequest closeAfterGame = new(TimeProvider.System);
    private static readonly DataFormat<string> CaptchaFormat = DataFormat.CreateStringApplicationFormat("ClientLab.CaptchaChoice");
    private MainViewModel.CaptchaChoice? captchaPointerChoice;
    private MainViewModel.CaptchaChoice? activeCaptchaDrag;
    private Point captchaPointerStart;

    public MainWindow()
    {
        InitializeComponent();
        FitToScreen();
        DataContext = model;
        CaptchaDropTarget.AddHandler(DragDrop.DragOverEvent, CaptchaDragOver);
        CaptchaDropTarget.AddHandler(DragDrop.DropEvent, CaptchaDrop);
        model.GameRequested += ShowGame;
        model.IdentityRequested = CreateIdentityAsync;
        model.RestartRequested += Close;
        timer.Tick += async (_, _) => await model.RefreshAsync();
        Opened += async (_, _) =>
        {
            // Chromium downloads in the background on first start, usually before the player needs it.
            _ = BrowserRuntime.EnsureAsync(Program.DataDirectory).ContinueWith(_ => { }, TaskScheduler.Default);
            await model.InitializeAsync(); timer.Start();
        };
        Closing += async (_, e) =>
        {
            if (closing) return;
            e.Cancel = true;
            // A running game is asked to quit as its own close button does: it confirms with the player and saves its
            // options, and the launcher closes after it. Closing the launcher again right away closes both at once.
            if (gameWindow is { } game && !closeAfterGame.Insisted)
            {
                closeAfterGame.Ask();
                game.Activate(); game.Close();
                return;
            }
            if (shuttingDown) return;
            shuttingDown = true;
            SingleInstance.Current?.Closing();
            timer.Stop();
            try
            {
                if (gameWindow is not null) await gameWindow.CloseGameAsync();
                packetWindow?.Close();
                ReleaseIdentity();
                model.DisposeLauncherUpdates();
                if (model.Coordinator is not null) await model.Coordinator.DisposeAsync();
                // Chromium can only finish closing a browser while this thread still handles window messages.
                await BrowserLifetime.WaitAllClosedAsync(TimeSpan.FromSeconds(5));
            }
            finally { closing = true; Close(); }
        };
    }

    // The working area includes the title bar and borders, so they are left room on small or highly scaled screens.
    private void FitToScreen()
    {
        if (Screens.Primary is not { } screen) return;
        var width = screen.WorkingArea.Width / screen.Scaling - 16;
        var height = screen.WorkingArea.Height / screen.Scaling - 40;
        MinWidth = Math.Min(MinWidth, width); MinHeight = Math.Min(MinHeight, height);
        Width = Math.Min(Width, width); Height = Math.Min(Height, height);
    }

    /// <summary>Waits for Chromium (downloaded once, BrowserRuntime) and starts it, showing the download meanwhile.</summary>
    private async Task EnsureBrowserAsync()
    {
        if (browserInitialized) return;
        if (!BrowserRuntime.IsReady(AppContext.BaseDirectory))
        {
            model.BrowserDownload = 0;
            var shown = -1;
            try
            {
                await BrowserRuntime.EnsureAsync(Program.DataDirectory, value =>
                {
                    var percent = (int)(value * 100);
                    if (percent == Interlocked.Exchange(ref shown, percent)) return;
                    Dispatcher.UIThread.Post(() => { if (model.BrowserDownload >= 0) model.BrowserDownload = percent; });
                });
            }
            catch (Exception error) { throw new InvalidOperationException("The game browser could not be downloaded: " + error.Message, error); }
            finally { model.BrowserDownload = -1; }
        }
        Program.InitializeBrowser();
        browserInitialized = true;
    }

    /// <summary>The identity collector's browser, shared by every sign-in and launch: a request while it is still starting
    /// waits for the same one. A new one is made after a failure or when the installation ID changes.</summary>
    private Task<IGameforgeIdentity> CreateIdentityAsync()
    {
        string installation;
        try { installation = model.Coordinator!.GameforgeInstallationId; }
        catch (Exception error) { return Task.FromException<IGameforgeIdentity>(error); }
        if (identityCreation is not { IsFaulted: false, IsCanceled: false } || identityInstallation != installation)
        {
            ReleaseIdentity();
            identityInstallation = installation;
            identityCreation = StartIdentityAsync(identityGeneration);
        }
        return identityCreation;
    }

    private async Task<IGameforgeIdentity> StartIdentityAsync(int generation)
    {
        await EnsureBrowserAsync();
        if (generation != identityGeneration) throw new OperationCanceledException("The identity browser was replaced.");
        var collector = model.Coordinator!.CreateBrowserIdentity();
        collector.PrepareCollection = async () =>
        {
            await Dispatcher.UIThread.InvokeAsync(() => IdentityBrowserHost.IsVisible = true);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            await Task.Delay(100); // Let CEF apply the real host bounds before the publisher collects them.
        };
        collector.CollectionFinished = () => Dispatcher.UIThread.Post(() => IdentityBrowserHost.IsVisible = false);
        identityCollector = collector;
        identityBrowser = new AvaloniaCefBrowser { Address = collector.Url }.OpeningPopupsExternally();
        IdentityBrowserHost.Child = identityBrowser;
        IdentityBrowserHost.IsVisible = true;
        try
        {
            await collector.WaitUntilReadyAsync();
            if (generation != identityGeneration) throw new OperationCanceledException("The identity browser was replaced.");
            // Shown only while it loads and collects.
            IdentityBrowserHost.IsVisible = false;
            return collector;
        }
        catch
        {
            if (generation == identityGeneration) ReleaseIdentity();
            throw;
        }
    }

    private void ReleaseIdentity()
    {
        identityGeneration++;
        identityCreation = null;
        identityCollector?.Dispose(); identityCollector = null;
        if (identityBrowser is { } browser) { identityBrowser = null; _ = browser.CloseAsync(TimeSpan.FromSeconds(5)); }
        IdentityBrowserHost.Child = null;
        IdentityBrowserHost.IsVisible = false;
    }

    private void CaptchaPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (model.SignInBusy || sender is not Control { DataContext: MainViewModel.CaptchaChoice choice } control || !e.GetCurrentPoint(control).Properties.IsLeftButtonPressed) return;
        captchaPointerChoice = choice;
        captchaPointerStart = e.GetPosition(this);
        e.Pointer.Capture(control);
        e.Handled = true;
    }

    private async void CaptchaPointerMoved(object? sender, PointerEventArgs e)
    {
        if (captchaPointerChoice is not { } choice || model.SignInBusy || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var offset = e.GetPosition(this) - captchaPointerStart;
        if (Math.Abs(offset.X) < 6 && Math.Abs(offset.Y) < 6) return;
        captchaPointerChoice = null;
        activeCaptchaDrag = choice;
        e.Pointer.Capture(null);
        var data = new DataTransfer();
        var item = new DataTransferItem(); item.Set(CaptchaFormat, choice.Revision.ToString("N") + ":" + choice.Number);
        data.Add(item);
        try { await DragDrop.DoDragDropAsync(e, data, DragDropEffects.Copy); }
        catch (Exception) { model.SignInError = "The drag could not start. Click the number beneath the item instead."; }
        finally { activeCaptchaDrag = null; }
    }

    private void CaptchaPointerReleased(object? sender, PointerReleasedEventArgs e)
    { captchaPointerChoice = null; e.Pointer.Capture(null); }

    private bool IsCurrentCaptchaDrag(DragEventArgs e) => !model.SignInBusy && model.StageCaptcha && activeCaptchaDrag is { } choice &&
        choice.Revision == model.CaptchaRevision && e.DataTransfer.TryGetValue(CaptchaFormat) == choice.Revision.ToString("N") + ":" + choice.Number;

    private void CaptchaDragOver(object? sender, DragEventArgs e)
    { e.DragEffects = IsCurrentCaptchaDrag(e) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; }

    private async void CaptchaDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!IsCurrentCaptchaDrag(e) || activeCaptchaDrag is not { } choice) { e.DragEffects = DragDropEffects.None; return; }
        e.DragEffects = DragDropEffects.Copy;
        activeCaptchaDrag = null;
        await model.DropCaptchaAsync(choice.Number, choice.Revision);
    }

    private async void ShowGame(string url)
    {
        try
        {
            await EnsureBrowserAsync();
            if (gameWindow is null)
            {
                var coordinator = model.Coordinator;
                var options = coordinator is null ? new GameOptions() : await coordinator.ReadGameOptionsAsync();
                GameWindow? created = null;
                created = new GameWindow(url, async () =>
                {
                    gameWindow = null;
                    packetWindow?.Close(); packetWindow = null;
                    try
                    {
                        if (model.Coordinator is not null) await model.Coordinator.CloseGameAsync();
                        await model.GameEndedAsync(created!.Failure, created.DetailsRequested, created.FullScreenToggled ? created.WindowState == WindowState.FullScreen : null);
                        await model.RefreshAsync();
                    }
                    catch (Exception error) { model.Notice = error.Message; }
                    if (closeAfterGame.Answered) Close();
                }, GameWindowPlacement.Read(coordinator?.LastGameWindow()), placement => coordinator?.RememberGameWindow(placement.ToJson())) { Icon = Icon };
                if (options.FullScreen) created.WindowState = WindowState.FullScreen;
                gameWindow = created;
                gameWindow.Show();
                if (coordinator?.LaunchWarning is { } warning) model.Notice = warning;
              if (coordinator?.PacketLoggingActive == true && string.IsNullOrWhiteSpace(model.PacketPlugin))
              {
                  packetWindow?.Close();
                  var packetBrowser = new AvaloniaCefBrowser { Address = new Uri(new Uri(url), "/packet-log").AbsoluteUri }.OpeningPopupsExternally();
                  packetWindow = new Window { Title = "ClientLab · Packet logger", Width = 1000, Height = 650, Icon = Icon, Content = packetBrowser };
                  packetWindow.Closed += (_, _) => _ = packetBrowser.CloseAsync(TimeSpan.FromSeconds(5));
                  packetWindow.Show();
              }
            }
            gameWindow.Activate();
        }
        catch (Exception error) { model.Notice = "The embedded game could not start: " + error.Message; }
    }

    private async void BrowseImport(object? sender, RoutedEventArgs e)
    {
        var result = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose existing NosTale installation", AllowMultiple = false });
        if (result.Count > 0) model.ImportDirectory = result[0].TryGetLocalPath() ?? "";
    }

    private async void BrowseIdentity(object? sender, RoutedEventArgs e)
    {
        var result = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose captured Gameforge identity", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Gameforge identity") { Patterns = ["*.json"] }]
        });
        if (result.Count > 0) model.IdentityFile = result[0].TryGetLocalPath() ?? "";
    }

    private async void BrowsePacketPlugin(object? sender, RoutedEventArgs e)
    {
        var result = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a packet logger plugin", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Packet logger plugin") { Patterns = ["*.dll"] }]
        });
        if (result.Count > 0) model.PacketPlugin = result[0].TryGetLocalPath() ?? "";
    }

    private void ClearPacketPlugin(object? sender, RoutedEventArgs e) => model.PacketPlugin = "";

    private async void CopyActivity(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard is { } clipboard) await clipboard.SetTextAsync(model.Activity);
            model.ActivityStatus = "Copied to the clipboard.";
        }
        catch (Exception) { model.ActivityStatus = "The activity could not be copied."; }
    }
}
