using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using NosCore.ClientLab.Launcher.Services;

internal static class StartupChecks
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ClientLab-startup-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var compiler = Path.Combine(directory, "compiler"); File.WriteAllText(compiler, "test marker");
            File.WriteAllText(Path.Combine(directory, "settings.json"), new JsonObject { ["provider"] = "gameforge", ["emcc"] = compiler }.ToJsonString());
            string id;
            await using (var check = new LauncherCoordinator(directory, directory, new PatchServer()))
            {
                await check.StartAndWaitAsync("check");
                id = check.Snapshot()["remote"]!["id"]!.ToString();
            }
            var executable = Path.Combine(directory, "previous.exe"); File.WriteAllText(executable, "initial invalid PE fixture");
            var runtime = Path.Combine(directory, "previous-runtime"); Directory.CreateDirectory(runtime);
            File.WriteAllText(Path.Combine(runtime, "nostale.js"), "previous runtime"); File.WriteAllText(Path.Combine(runtime, "nostale.wasm"), "previous wasm fixture");
            var active = new JsonObject { ["id"] = id, ["build"] = "previous", ["client"] = directory, ["runtime"] = runtime, ["executable"] = executable,
                ["executable_sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(executable))),
                ["runtime_revision"] = NosCore.ClientLab.Recompiler.Program.RuntimeRevision,
                ["source_version"] = "a previous launcher installation", ["toolchain_version"] = "a previous UI assembly" };
            File.WriteAllText(Path.Combine(directory, "active.json"), active.ToJsonString());
            File.Delete(compiler); // A ready runtime must not reinstall or invoke compilers.
            var unchanged = new PatchServer { ReverseOrder = true, DifferentCdn = true };
            await using (var app = new LauncherCoordinator(directory, directory, unchanged))
            {
                await app.StartAndWaitAsync("startup");
                await app.StartAndWaitAsync("startup");
                if (unchanged.Manifests != 2 || unchanged.Downloads != 0 || app.Snapshot()["stage"]!.ToString() != "ready")
                    throw new Exception("Startup did not check the patch manifest and reuse the unchanged complete build.");
            }
            string assetPatchId;
            var legacyStore = Path.Combine(directory, "content"); Directory.CreateDirectory(legacyStore);
            File.WriteAllText(Path.Combine(legacyStore, "0000"), "a game file the old layout kept twice");
            var assetPatch = new PatchServer { AssetChanged = true };
            await using (var app = new LauncherCoordinator(directory, directory, assetPatch))
            {
                await app.StartAndWaitAsync("startup");
                var snapshot = app.Snapshot();
                assetPatchId = snapshot["active"]!["id"]!.ToString();
                if (assetPatch.Downloads != 2 || assetPatchId == id || snapshot["active"]!["runtime"]!.ToString() != runtime || File.Exists(compiler))
                    throw new Exception("An asset-only patch rebuilt the unchanged executable or did not install assets.");
                if (Directory.Exists(legacyStore)) throw new Exception("The legacy duplicate content store was not removed.");
            }
            File.WriteAllText(compiler, "test marker");
            var changed = new PatchServer { Changed = true };
            await using (var app = new LauncherCoordinator(directory, directory, changed))
            {
                // The changed fixture deliberately isn't PE: preparation must start on startup,
                // report the failed new build, and keep the previous runtime active.
                // This patch also reverts the asset to bytes no prepared version holds, so both files are fetched.
                try { await app.StartAndWaitAsync("startup"); throw new Exception("Invalid changed executable was accepted."); }
                catch (InvalidOperationException) when (changed.Downloads == 2) { }
                if (app.Snapshot()["active"]!["id"]!.ToString() != assetPatchId || File.ReadAllText(Path.Combine(runtime, "nostale.js")) != "previous runtime")
                    throw new Exception("Failed startup preparation replaced the previous working build.");
            }
            var retried = new PatchServer { Changed = true };
            await using (var app = new LauncherCoordinator(directory, directory, retried))
            {
                try { await app.StartAndWaitAsync("startup"); throw new Exception("Invalid PE retry was accepted."); }
                catch (InvalidOperationException) when (retried.Downloads == 0) { }
                if (!app.Snapshot()["logs"]!.AsArray().Any(line => line!.ToString().Contains("already verified")))
                    throw new Exception("An interrupted build retry did not reuse verified patch files.");
            }
            Console.WriteLine("PASS: UI/source-path/CDN/order changes and asset-only patches do not recompile; changed executables prepare before Play and failures preserve the active build.");
        }
        finally { Directory.Delete(directory, recursive: true); }
        await BuildStoreAsync();
        await QuietCheckAsync();
    }

    private static readonly byte[] Executable = Encoding.UTF8.GetBytes("initial invalid PE fixture");

    /// <summary>Source root with the runtime sources and the analysis of <see cref="Executable"/>; returns the key a
    /// build of it has.</summary>
    private static string SourceRoot(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "recomp/runtime")); Directory.CreateDirectory(Path.Combine(root, "recomp/port"));
        File.WriteAllText(Path.Combine(root, "recomp/runtime/rt.h"), "int rt;");
        File.WriteAllText(Path.Combine(root, "recomp/port/web.c"), "int web;");
        var symbols = Path.Combine(root, "symbols", Convert.ToHexStringLower(MD5.HashData(Executable)));
        Directory.CreateDirectory(symbols);
        File.WriteAllText(Path.Combine(symbols, "ghidra-functions.txt"), "00401000 entry 00401000-00401010\n");
        return BuildStore.Key(Convert.ToHexStringLower(SHA256.HashData(Executable)), symbols, root);
    }

    /// <summary>A finished build in the store, as a preparation leaves it.</summary>
    private static JsonObject StoredBuild(string data, string key, DateTime used, string id, string[] objects, string game)
    {
        var folder = new BuildStore(data).Create();
        var runtime = Path.Combine(folder, "wasm", "web"); Directory.CreateDirectory(runtime);
        foreach (var file in new[] { "nostale.js", "nostale.wasm", "nostale-game.wasm" }) File.WriteAllText(Path.Combine(runtime, file), key + file);
        var executable = Path.Combine(folder, "compiled-client.exe"); File.WriteAllBytes(executable, Executable);
        var record = new JsonObject { ["id"] = id, ["build"] = "stored", ["client"] = Path.Combine(data, "versions", id, "client"), ["executable"] = executable, ["runtime"] = runtime,
            ["executable_sha256"] = Convert.ToHexStringLower(SHA256.HashData(Executable)), ["runtime_revision"] = NosCore.ClientLab.Recompiler.Program.RuntimeRevision,
            ["build_key"] = key, ["caches"] = new BuildCaches(objects, null, game).ToJson() };
        BuildStore.Write(folder, record);
        File.SetLastWriteTimeUtc(Path.Combine(folder, BuildStore.RecordFile), used);
        return record;
    }

    /// <summary>Switching between launchers whose builds differ reuses the build each one made; pruning keeps the
    /// active build and the previous one, and the compiler caches, versions and attempts nothing else uses go.</summary>
    private static async Task BuildStoreAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "ClientLab-build-store-check-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "data"); var sources = Path.Combine(root, "sources");
        Directory.CreateDirectory(data);
        try
        {
            var key = SourceRoot(sources);
            File.WriteAllText(Path.Combine(data, "settings.json"), new JsonObject { ["provider"] = "gameforge", ["emcc"] = Path.Combine(root, "missing-emcc") }.ToJsonString());
            var server = new PatchServer();
            string id;
            await using (var check = new LauncherCoordinator(sources, data, server)) { await check.StartAndWaitAsync("check"); id = check.Snapshot()["remote"]!["id"]!.ToString(); }
            var mine = StoredBuild(data, key, DateTime.UtcNow.AddHours(-3), "older-id", ["set-mine"], "game-mine");
            var other = StoredBuild(data, new string('0', 32), DateTime.UtcNow.AddHours(-2), id, ["set-other"], "game-other");
            var oldest = StoredBuild(data, new string('1', 32), DateTime.UtcNow.AddHours(-4), id, ["set-oldest"], "game-oldest");
            var unfinished = new BuildStore(data).Create();
            foreach (var cache in new[] { "wasm-objects/set-mine", "wasm-objects/set-other", "wasm-objects/set-oldest", "wasm-objects/set-stale", "game-module/game-mine",
                         "game-module/game-other", "game-module/game-stale", "host-module/host-stale", "game-module/linking.1234" })
                Directory.CreateDirectory(Path.Combine(data, "cache", cache));
            var stale = Path.Combine(data, "versions", "stale-version", "client"); Directory.CreateDirectory(stale);
            File.WriteAllText(Path.Combine(stale, "..", "client-files.json"), "{}");
            var served = Path.Combine(data, "versions", "served-version", "client"); Directory.CreateDirectory(served);
            File.WriteAllText(Path.Combine(served, "..", "client-files.json"), "{}");
            // Another launcher of the same data folder (its game server) still uses the served version.
            using var serving = BuildStore.Hold(new JsonObject { ["client"] = served });
            File.WriteAllText(Path.Combine(data, "active.json"), other.ToJsonString());

            await using (var app = new LauncherCoordinator(sources, data, server))
            {
                await app.StartAndWaitAsync("startup");
                var active = app.Snapshot()["active"]!;
                Check(active["runtime"]!.ToString() == mine["runtime"]!.ToString() && active["id"]!.ToString() == id &&
                      active["client"]!.ToString() == Path.Combine(data, "versions", id, "client"), "A launcher switched back did not reuse the build of its own key.");
                Check(app.Snapshot()["logs"]!.AsArray().Any(line => line!.ToString().StartsWith("Reused the finished build", StringComparison.Ordinal)), "The reuse was not reported.");
                Check(Directory.Exists(Path.GetDirectoryName(other["executable"]!.ToString())) && !Directory.Exists(Path.GetDirectoryName(oldest["executable"]!.ToString())) &&
                      !Directory.Exists(unfinished), "Pruning did not keep exactly the active and the previous build.");
                foreach (var (cache, kept) in new[] { ("wasm-objects/set-mine", true), ("wasm-objects/set-other", true), ("wasm-objects/set-oldest", false), ("wasm-objects/set-stale", false),
                             ("game-module/game-mine", true), ("game-module/game-other", true), ("game-module/game-stale", false), ("host-module/host-stale", false), ("game-module/linking.1234", true) })
                    Check(Directory.Exists(Path.Combine(data, "cache", cache)) == kept, $"Cache entry {cache} was {(kept ? "removed" : "kept")}.");
                Check(!Directory.Exists(Path.GetDirectoryName(stale)) && Directory.Exists(served), "Versions nothing uses were kept, or one in use was removed.");
                Check(!Directory.Exists(Path.Combine(data, DiskCleanup.TrashFolder)) || !Directory.EnumerateFileSystemEntries(Path.Combine(data, DiskCleanup.TrashFolder)).Any(),
                    "Removed folders were left in the trash.");
                var downloads = server.Downloads;
                await app.StartAndWaitAsync("startup");
                Check(server.Downloads == downloads && app.Snapshot()["active"]!["runtime"]!.ToString() == mine["runtime"]!.ToString() && app.Snapshot()["stage"]!.ToString() == "ready",
                    "An unchanged second start did not reuse the active build.");
            }
            // The launcher of the other build reuses that one again, without preparing.
            Check(new BuildStore(data).Builds().Count() == 2, "The store does not hold both launchers' builds.");
        }
        finally { Directory.Delete(root, recursive: true); }
        Console.WriteLine("PASS: builds are found again by client, analysis, runtime revision, recompiler and runtime sources; the previous build, its caches and anything in use survive pruning.");
    }

    /// <summary>The periodic check stays out of sight until it finds work: Play stays available, the player's own check
    /// takes it over, and Play wins over it.</summary>
    private static async Task QuietCheckAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "ClientLab-quiet-check-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "data"); var sources = Path.Combine(root, "sources");
        Directory.CreateDirectory(data);
        try
        {
            var key = SourceRoot(sources);
            Directory.CreateDirectory(Path.Combine(sources, "recomp", "web"));
            File.WriteAllText(Path.Combine(data, "settings.json"), new JsonObject { ["provider"] = "noscore" }.ToJsonString());
            var server = new PatchServer();
            await using var app = new LauncherCoordinator(sources, data, server) { UpdateInterval = TimeSpan.FromMilliseconds(50), AnalysisRetryInterval = TimeSpan.FromMilliseconds(50) };
            await app.StartAndWaitAsync("check");
            StoredBuild(data, key, DateTime.UtcNow, app.Snapshot()["remote"]!["id"]!.ToString(), ["set"], "game");
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.Gate = gate;
            async Task WaitForAsync(Func<bool> condition, string what)
            {
                for (var waited = 0; !condition(); waited += 20)
                {
                    if (waited > 10000) throw new Exception("Timed out waiting for " + what + ".");
                    await Task.Delay(20);
                }
            }
            app.Start("startup");
            gate.SetResult();
            await WaitForAsync(() => app.Snapshot()["stage"]!.ToString() == "ready" && !app.Snapshot()["busy"]!.GetValue<bool>(), "the first startup");
            var message = app.Snapshot()["message"]!.ToString();

            gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var before = server.Manifests;
            server.Gate = gate;
            await WaitForAsync(() => Volatile.Read(ref server.Manifests) > before, "a background check");
            var quiet = app.Snapshot();
            Check(!quiet["busy"]!.GetValue<bool>() && quiet["message"]!.ToString() == message, "A background check that found nothing yet made the launcher busy.");
            app.Start("startup");
            Check(app.Snapshot()["busy"]!.GetValue<bool>(), "The player's check did not take over the background one.");
            gate.SetResult();
            await WaitForAsync(() => !app.Snapshot()["busy"]!.GetValue<bool>(), "the taken-over check");
            Check(app.Snapshot()["stage"]!.ToString() == "ready" && app.Snapshot()["error"] is null, "The taken-over check did not finish.");

            gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            before = server.Manifests;
            server.Gate = gate;
            await WaitForAsync(() => Volatile.Read(ref server.Manifests) > before, "another background check");
            var url = await app.LaunchAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) && app.Snapshot()["running"]!.GetValue<bool>(), "Play waited for, or failed behind, a background check.");
            var build = Path.GetDirectoryName(app.Snapshot()["active"]!["executable"]!.ToString())!;
            Check(DiskCleanup.IsHeld(Path.Combine(build, BuildStore.LeaseFile)), "The running game does not hold its build.");
            await app.CloseGameAsync();
            Check(!DiskCleanup.IsHeld(Path.Combine(build, BuildStore.LeaseFile)), "A closed game still holds its build.");
            server.Gate = null;
            gate.SetResult();
        }
        finally { Directory.Delete(root, recursive: true); }
        Console.WriteLine("PASS: background checks stay quiet until they find work, the player's check takes one over, and Play cancels one.");
    }

    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }

    private sealed class PatchServer : HttpMessageHandler
    {
        public bool Changed;
        public bool ReverseOrder, DifferentCdn;
        public bool AssetChanged;
        public int Manifests, Downloads;
        /// <summary>While set, manifest requests are counted and then wait for it.</summary>
        public volatile TaskCompletionSource? Gate;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == "spark.gameforge.com" && Gate is { } gate)
            {
                Interlocked.Increment(ref Manifests);
                await gate.Task.WaitAsync(token);
                Interlocked.Decrement(ref Manifests);
            }
            return await Respond(request);
        }

        private Task<HttpResponseMessage> Respond(HttpRequestMessage request)
        {
            var contents = Encoding.UTF8.GetBytes(Changed ? "changed invalid PE fixture" : "initial invalid PE fixture");
            byte[] assetContents = AssetChanged ? [3, 4] : [1, 2];
            if (request.RequestUri!.Host == "spark.gameforge.com")
            {
                Interlocked.Increment(ref Manifests);
                var exe = new JsonObject { ["file"] = "NostaleClientX.exe", ["sha1"] = Convert.ToHexStringLower(SHA1.HashData(contents)), ["path"] = DifferentCdn ? "/new-cdn/executable" : "/fixture/executable", ["size"] = contents.Length, ["folder"] = false };
                var asset = new JsonObject { ["file"] = "data.txt", ["sha1"] = Convert.ToHexStringLower(SHA1.HashData(assetContents)), ["path"] = "/fixture/asset", ["size"] = 2, ["folder"] = false };
                var json = new JsonObject { ["build"] = "fixture", ["entries"] = ReverseOrder ? new JsonArray(asset, exe) : new JsonArray(exe, asset) };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json") });
            }
            if (request.RequestUri.Host != "patches.gameforge.com") throw new Exception("Unexpected startup request.");
            Interlocked.Increment(ref Downloads);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(request.RequestUri.AbsolutePath.EndsWith("/asset") ? assetContents : contents) });
        }
    }
}
