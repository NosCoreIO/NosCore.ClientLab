using NosCore.ClientLab.Launcher;
using NosCore.ClientLab.Launcher.Services;
using NosCore.ClientLab.Launcher.ViewModels;

internal static class LauncherMessagesChecks
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ClientLab-log-checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var now = new DateTime(2026, 11, 1, 9, 0, 0);
            var logs = Path.Combine(directory, "logs");
            Directory.CreateDirectory(logs);
            for (var day = 1; day <= 12; day++)
            {
                var old = Path.Combine(logs, $"launcher-2026-10-{day:00}.log");
                await File.WriteAllTextAsync(old, "old");
                File.SetLastWriteTimeUtc(old, new DateTime(2026, 10, day, 0, 0, 0, DateTimeKind.Utc));
            }
            using (var log = new LauncherLog(directory, () => now))
            {
                log.Write("first line");
                now = now.AddDays(1);
                log.Write("next day");
                using var second = new LauncherLog(directory, () => now);
                second.Write("another ClientLab");
                Check(second.FilePath!.EndsWith($"launcher-2026-11-02-{Environment.ProcessId}.log", StringComparison.Ordinal),
                    "A second ClientLab did not get a log file of its own.");
            }
            var first = await File.ReadAllTextAsync(Path.Combine(logs, "launcher-2026-11-01.log"));
            var next = await File.ReadAllTextAsync(Path.Combine(logs, "launcher-2026-11-02.log"));
            Check(first.Contains("09:00:00.000  first line") && !first.Contains("next day") && next.Contains("next day"),
                "Activity lines were not written to one timestamped file per day.");
            Check(Directory.GetFiles(logs, "launcher-*.log").Length == LauncherLog.KeptFiles && !File.Exists(Path.Combine(logs, "launcher-2026-10-01.log")),
                "Old launcher logs were not pruned to the newest files.");

            var data = Path.Combine(directory, "coordinator");
            string activityFile;
            await using (var app = new LauncherCoordinator(data, data))
            {
                for (var index = 0; index < 600; index++) app.Log("Game: profile: frame " + index);
                app.Log("Game: FATAL: the reason it stopped");
                var activity = app.Snapshot()["logs"]!.AsArray().Select(line => line!.GetValue<string>()).ToArray();
                Check(activity.Length == 1 && activity[0].Contains("FATAL"), "The game's profile lines pushed other lines out of the Activity page.");
                activityFile = Directory.GetFiles(app.LogDirectory, "launcher-*.log").Single();
            }
            var file = await File.ReadAllTextAsync(activityFile);
            Check(file.Contains("Game: profile: frame 599") && file.Contains("FATAL"), "Profile lines or failures were missing from the log file.");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }

        var saved = new GameWindowPlacement(1280, 800, 100, 50, 900, 700, Maximized: true);
        Check(GameWindowPlacement.Read(saved.ToJson()) == saved, "The game window's position, size and state did not round-trip.");
        Check(GameWindowPlacement.Read(new GameWindowPlacement(1024, 768).ToJson()) is { HasResolution: true, HasBounds: false },
            "A resolution saved before the window had bounds did not read back alone.");
        (int, int, int, int)[] screens = [(0, 0, 1920, 1040)];
        Check(saved.IsOnScreen(screens, 1) && !(saved with { X = 2500 }).IsOnScreen(screens, 1) && !(saved with { Y = 1030 }).IsOnScreen(screens, 1)
              && (saved with { X = -500 }).IsOnScreen(screens, 1) && !(saved with { X = -1750 }).IsOnScreen(screens, 2),
            "A remembered game window would open off screen, or a reachable one was not restored.");

        Check(NewsPageHeightConverter.Height(508, 1000) > 400 && NewsPageHeightConverter.Height(508, 480) == 480 - NewsPageHeightConverter.HeroRoom &&
              NewsPageHeightConverter.Height(508, 200) == NewsPageHeightConverter.Minimum && NewsPageHeightConverter.Height(null, null) == NewsPageHeightConverter.Minimum,
            "The news carousel was not capped to leave the hero title its room.");

        Check(MainViewModel.StageLabel("translating").Contains("step 2 of 3") && MainViewModel.StageLabel("compiling").Contains("step 3 of 3") &&
              MainViewModel.StageLabel("downloading").Contains("step 1 of 3") && !MainViewModel.StageLabel("compiling").Contains("ompil"),
            "Preparation steps did not read as numbered plain steps.");
        Check(MainViewModel.GameFailureNotice("start").StartsWith("NosTale could not start.") && MainViewModel.GameFailureNotice("crash").StartsWith("NosTale stopped unexpectedly.") &&
              MainViewModel.GameFailureNotice("exit 3").Contains("exit code 3") && MainViewModel.GameFailureNotice("crash").Contains("Activity") &&
              MainViewModel.GameFailureNotice("refused:The password is wrong. (failc 5)") == "The password is wrong. (failc 5)",
            "A game that failed did not tell the player what happened and where to look.");
        Check(LauncherCoordinator.PlainError(new HttpRequestException("No connection could be made (127.0.0.1:9)")).Contains("internet connection") &&
              LauncherCoordinator.PlainError(new TaskCanceledException("The operation has timed out.")).Contains("too long") &&
              LauncherCoordinator.PlainError(new HttpIOException(HttpRequestError.ResponseEnded, "The server sent nothing for 60 seconds.")).Contains("internet connection") &&
              LauncherCoordinator.PlainError(new InvalidDataException("The client executable changed.")) == "The client executable changed.",
            "A failed update showed a raw network error instead of a plain sentence.");
        var view = new MainViewModel();
        Check(view.PlayIsDefault, "Enter no longer plays from Home.");
        view.CurrentPage = "settings";
        Check(!view.PlayIsDefault, "Enter in a Settings field would launch the game.");
        view.CurrentPage = "library"; view.SignInVisible = true;
        Check(!view.PlayIsDefault, "Enter in the sign-in dialog would launch the game.");
        Console.WriteLine("PASS: Activity lines go to a daily log file (pruned to the newest 10) without the game's profile lines crowding the Activity page; the game window's placement round-trips and is only restored on screen; the news carousel leaves the hero room; steps and game failures read plainly; and Enter plays only from Home.");
    }

    private static void Check(bool condition, string error) { if (!condition) throw new Exception(error); }
}
