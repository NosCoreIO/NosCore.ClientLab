using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace NosCore.ClientLab.Launcher;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Diagnostics: --game-url opens only the game window on a local game server, as Play would.
            if (Program.Option("--game-url") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var game) && game.Host == "127.0.0.1")
            {
                Services.BrowserRuntime.EnsureAsync(Program.DataDirectory).GetAwaiter().GetResult();
                Program.InitializeBrowser();
                desktop.MainWindow = new GameWindow(url, () => Task.CompletedTask);
            }
            else desktop.MainWindow = new MainWindow();
            if (Services.SingleInstance.Current is { } instance)
                instance.Activated += () => Dispatcher.UIThread.Post(() => BringForward(desktop));
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static void BringForward(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var window = desktop.MainWindow is { IsVisible: true } main ? main : desktop.Windows.LastOrDefault(item => item.IsVisible);
        if (window is null) return;
        if (window.WindowState == Avalonia.Controls.WindowState.Minimized) window.WindowState = Avalonia.Controls.WindowState.Normal;
        window.Activate();
    }
}
