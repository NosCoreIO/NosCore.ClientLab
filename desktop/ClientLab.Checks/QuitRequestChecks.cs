using NosCore.ClientLab.Launcher.Services;

internal static class QuitRequestChecks
{
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static void Check(bool condition, string error) { if (!condition) throw new Exception(error); }

    public static void Run()
    {
        var clock = new ManualClock();
        var request = new QuitRequest(clock);
        Check(!request.Insisted && !request.Answered, "A game that was never asked to quit counted as asked.");
        request.Ask();
        clock.Now += TimeSpan.FromSeconds(2);
        Check(request.Insisted && request.Answered, "Closing twice in a row did not close at once.");
        clock.Now += TimeSpan.FromSeconds(10);
        Check(!request.Insisted && request.Answered, "A close after the player cancelled dropped the game instead of asking again.");
        clock.Now += TimeSpan.FromMinutes(2);
        Check(!request.Answered, "The launcher still closed with a game that quit long after a cancelled request.");
        Console.WriteLine("PASS: closing twice in a row closes at once, and a cancelled quit is asked again.");
    }
}
