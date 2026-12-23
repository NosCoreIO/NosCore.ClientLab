using System.Security.Cryptography;
using System.Text;
using NosCore.ClientLab.Launcher.Services;

internal static class CompilationCacheChecks
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "ClientLab-compilation-cache-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var first = Path.Combine(root, "attempt-one"); var second = Path.Combine(root, "attempt-two");
            Directory.CreateDirectory(first); Directory.CreateDirectory(second);
            var sourceOne = Path.Combine(first, "module.c"); var sourceTwo = Path.Combine(second, "module.c");
            await File.WriteAllTextAsync(sourceOne, "original source"); await File.WriteAllTextAsync(sourceTwo, "original source");
            var cacheRoot = Path.Combine(root, "cache"); var compiles = 0;
            Task Compile(string path, CancellationToken token) { compiles++; return File.WriteAllTextAsync(path, "complete object", token); }
            var original = await new CompilationCache(cacheRoot, "compiler-flags-and-headers-A").GetOrCompileAsync(sourceOne, Compile, default);
            var reused = await new CompilationCache(cacheRoot, "compiler-flags-and-headers-A").GetOrCompileAsync(sourceTwo, Compile, default);
            if (original.Reused || !reused.Reused || original.Path != reused.Path || compiles != 1)
                throw new Exception("A new build attempt did not reuse identical completed compilation output.");
            await File.WriteAllTextAsync(sourceTwo, "changed source");
            var changed = await new CompilationCache(cacheRoot, "compiler-flags-and-headers-A").GetOrCompileAsync(sourceTwo, Compile, default);
            var headersChanged = await new CompilationCache(cacheRoot, "compiler-flags-and-headers-B").GetOrCompileAsync(sourceTwo, Compile, default);
            if (changed.Reused || headersChanged.Reused || compiles != 3 || original.Path == changed.Path || headersChanged.Path == changed.Path)
                throw new Exception("Changed compilation inputs incorrectly reused a cached object.");
            var cancelledCache = new CompilationCache(cacheRoot, "cancelled-build");
            try
            {
                await cancelledCache.GetOrCompileAsync(sourceOne, async (path, token) =>
                { await File.WriteAllTextAsync(path, "partial output", token); throw new OperationCanceledException(); }, default);
                throw new Exception("Cancelled output was accepted.");
            }
            catch (OperationCanceledException) { }
            var retried = await cancelledCache.GetOrCompileAsync(sourceOne, Compile, default);
            if (retried.Reused || await File.ReadAllTextAsync(retried.Path) != "complete object" || Directory.EnumerateFiles(cacheRoot, "*.partial.o", SearchOption.AllDirectories).Any())
                throw new Exception("Cancelled compilation left a reusable partial object.");
            try
            {
                await new CompilationCache(cacheRoot, "empty-output").GetOrCompileAsync(sourceOne, (path, token) => File.WriteAllTextAsync(path, "", token), default);
                throw new Exception("Empty compiler output was cached.");
            }
            catch (InvalidDataException) { }
            Console.WriteLine("PASS: compiled objects survive new attempts, changed inputs invalidate them, and cancelled/empty output is never cached.");
        }
        finally { Directory.Delete(root, recursive: true); }
        await LinkCacheAsync();
    }

    /// <summary>Both modules are linked once per distinct set of objects, and a build reports the caches it used.</summary>
    private static async Task LinkCacheAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "ClientLab-link-cache-check-" + Guid.NewGuid().ToString("N"));
        var log = Path.Combine(root, "emcc.log");
        Environment.SetEnvironmentVariable(FakeEmcc.LogVariable, log);
        try
        {
            var sources = Path.Combine(root, "sources");
            Directory.CreateDirectory(Path.Combine(sources, "recomp/runtime")); Directory.CreateDirectory(Path.Combine(sources, "recomp/port"));
            await File.WriteAllTextAsync(Path.Combine(sources, "recomp/runtime/rt.h"), "int rt_value;");
            await File.WriteAllTextAsync(Path.Combine(sources, "recomp/runtime/rt.c"), "int rt_value;");
            await File.WriteAllTextAsync(Path.Combine(sources, "recomp/port/web.c"), "int web;");
            var generated = Path.Combine(root, "generated"); Directory.CreateDirectory(generated);
            await File.WriteAllTextAsync(Path.Combine(generated, "fn_00401000.c"), "int a;");
            await File.WriteAllTextAsync(Path.Combine(generated, "fn_00402000.c"), "int b;");
            var compiler = await FakeEmcc.CreateAsync(Path.Combine(root, "emcc"));
            var noBundle = HostBundle.FromDirectory(Path.Combine(root, "no-bundle"));
            await using var app = new LauncherCoordinator(sources, Path.Combine(root, "data"));
            int Links() => File.Exists(log) ? File.ReadAllLines(log).Count(line => line == "link") : 0;
            Task<BuildCaches> BuildAsync(string output) => WasmCompiler.BuildAsync(sources, generated, Path.Combine(root, output), CompilerChoice.Emscripten,
                _ => Task.FromResult(compiler), app, default, noBundle);

            var first = await BuildAsync("first");
            Check(Links() == 2 && first.HostModule is not null && first.ObjectSets.Count == 2, "A first build did not link the game and runtime modules once each.");
            var second = await BuildAsync("second");
            Check(Links() == 2, "Unchanged objects were linked again.");
            Check(second.GameModule == first.GameModule && second.HostModule == first.HostModule && second.ObjectSets.SequenceEqual(first.ObjectSets),
                "An identical build reported other caches.");
            foreach (var file in new[] { "nostale-game.wasm", "nostale.js", "nostale.wasm" })
                Check(await File.ReadAllTextAsync(Path.Combine(root, "second", file)) == await File.ReadAllTextAsync(Path.Combine(root, "first", file)),
                    $"The reused {file} differs from the linked one.");
            await File.WriteAllTextAsync(Path.Combine(generated, "fn_00402000.c"), "int b_changed;");
            var changed = await BuildAsync("changed");
            Check(Links() == 3 && changed.GameModule != first.GameModule && changed.HostModule == first.HostModule,
                "A changed game object did not relink only the game module.");
            Check(await File.ReadAllTextAsync(Path.Combine(root, "first", "nostale-game.wasm")) != await File.ReadAllTextAsync(Path.Combine(root, "changed", "nostale-game.wasm")),
                "A relinked game module changed an earlier build's module.");
            var json = changed.ToJson();
            Check(json["objects"]!.AsArray().Count == 2 && json["game_module"]!.GetValue<string>() == changed.GameModule, "The caches a build used are not recorded.");
            Check(!Directory.EnumerateDirectories(Path.Combine(root, "data", "cache", "game-module")).Any(path => Path.GetFileName(path).Contains('.')),
                "A game module link left its staging folder.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(FakeEmcc.LogVariable, null);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
        Console.WriteLine("PASS: game and runtime modules are linked once per distinct object list and shared by later builds.");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}

/// <summary>An emcc stand-in that compiles and links by writing marker files, and logs each run.</summary>
internal static class FakeEmcc
{
    public const string LogVariable = "CLIENTLAB_FAKE_EMCC_LOG";

    public static async Task<string> CreateAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var viaDotnet = Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet";
        string[] command = viaDotnet ? [Environment.ProcessPath!, typeof(FakeEmcc).Assembly.Location] : [Environment.ProcessPath!];
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(directory, "emcc.cmd");
            await File.WriteAllTextAsync(script, "@echo off\r\n" + string.Join(' ', command.Select(part => $"\"{part}\"")) + " --fake-emcc %*\r\n");
            return script;
        }
        var shell = Path.Combine(directory, "emcc");
        await File.WriteAllTextAsync(shell, "#!/bin/sh\nexec " + string.Join(' ', command.Select(part => $"'{part}'")) + " --fake-emcc \"$@\"\n");
        File.SetUnixFileMode(shell, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return shell;
    }

    public static void Run(string[] args)
    {
        if (args is ["--version"])
        {
            Console.WriteLine("emcc (Emscripten gcc/clang-like replacement + linker emulating GNU ld) 4.0.19 (0000000000000000000000000000000000000000)");
            return;
        }
        var link = args.Length == 1 && args[0].StartsWith('@');
        var values = link ? File.ReadAllLines(args[0][1..]).Select(line => line.Trim().Trim('"')).ToArray() : args;
        var target = values[Array.IndexOf(values, "-o") + 1];
        var inputs = values.Where(value => value.EndsWith(link ? ".o" : ".c", StringComparison.Ordinal)).ToArray();
        var content = (link ? "linked:" : "object:") + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', inputs.Select(File.ReadAllText)))));
        File.WriteAllText(target, content);
        if (link && target.EndsWith(".js", StringComparison.Ordinal))
        {
            File.WriteAllText(Path.ChangeExtension(target, ".wasm"), content);
            File.WriteAllText(target + ".symbols", content);
        }
        if (Environment.GetEnvironmentVariable(LogVariable) is not { Length: > 0 } log) return;
        // Compiles run in parallel, and Windows refuses a second writer.
        using var turn = new Mutex(false, "ClientLab-fake-emcc-log");
        turn.WaitOne();
        try { File.AppendAllText(log, (link ? "link" : "compile") + "\n"); }
        finally { turn.ReleaseMutex(); }
    }
}
