using System.Text.Json.Nodes;

namespace NosCore.ClientLab.Launcher.Services;

/// <summary>
/// <c>ClientLab --prepare [--game &lt;install&gt;] [--emcc &lt;compiler&gt;] [--data-dir &lt;folder&gt;]</c>: the launcher's
/// Prepare without its window. It brings the data folder's game to the current official client (copying what
/// <c>--game</c> already has), recompiles it from the committed symbols and compiles the runtime, then prints
/// <c>CLIENTLAB_RUNTIME=&lt;folder&gt;</c>. <c>ClientLab --serve</c> with the same data folder then serves it.
/// </summary>
internal static class PrepareCommand
{
    public static async Task<int> RunAsync(string dataDirectory)
    {
        await using var app = new LauncherCoordinator(SourceAssets.Resolve(), dataDirectory);
        var changes = new JsonObject();
        if (Program.Option("--game") is { Length: > 0 } game)
        {
            if (!Directory.Exists(game))
            {
                Console.Error.WriteLine($"Game folder not found: {game}");
                return 2;
            }
            changes["import_dir"] = Path.GetFullPath(game);
        }
        if (Program.Option("--emcc") is { Length: > 0 } emcc) changes["emcc"] = Path.GetFullPath(emcc);
        if (changes.Count > 0) app.SaveSettings(changes);

        app.Logged += line => Console.WriteLine(line);
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); app.Cancel(); };
        // Download and compile progress only lives in the status line, so it is echoed when it changes.
        var reporter = Task.Run(async () =>
        {
            var last = "";
            while (!stop.IsCancellationRequested)
            {
                var snapshot = app.Snapshot();
                var line = $"[{snapshot["stage"]}] {snapshot["message"]} ({snapshot["progress"]?.GetValue<double>() ?? 0:P0})";
                if (line != last) { Console.WriteLine(line); last = line; }
                try { await Task.Delay(TimeSpan.FromSeconds(5), stop.Token); } catch (OperationCanceledException) { }
            }
        });
        try
        {
            await app.StartAndWaitAsync("prepare");
            var active = app.Snapshot()["active"];
            Console.WriteLine("CLIENTLAB_RUNTIME=" + active?["runtime"]);
            Console.WriteLine("CLIENTLAB_GAME=" + active?["client"]);
            return 0;
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or OperationCanceledException)
        {
            Console.Error.WriteLine("clientlab --prepare: " + error.Message);
            return 1;
        }
        finally
        {
            stop.Cancel();
            await reporter;
        }
    }
}
