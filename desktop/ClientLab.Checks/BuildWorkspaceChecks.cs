using System.IO.MemoryMappedFiles;
using NosCore.ClientLab.Launcher.Services;

internal static class BuildWorkspaceChecks
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ClientLab-workspace-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var version = Path.Combine(directory, "versions", "same-client-version");
            var first = BuildWorkspace.Create(version);
            var mappedPath = Path.Combine(first, "fn_004b0000.c");
            await File.WriteAllTextAsync(mappedPath, "previous generated file");
            using (var mapped = MemoryMappedFile.CreateFromFile(mappedPath, FileMode.Open, null, 0, MemoryMappedFileAccess.Read))
            using (var view = mapped.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
            {
                var next = BuildWorkspace.Create(version);
                if (first == next) throw new Exception("A new build reused mapped output.");
                await File.WriteAllTextAsync(Path.Combine(next, "fn_004b0000.c"), "replacement generated file");
                if (await File.ReadAllTextAsync(mappedPath) != "previous generated file") throw new Exception("A new build changed the mapped old output.");
            }
            using (var firstLease = await BuildWorkspace.AcquireLeaseAsync(directory, default))
            {
                using var cancellation = new CancellationTokenSource(150);
                try
                {
                    using var secondLease = await BuildWorkspace.AcquireLeaseAsync(directory, cancellation.Token);
                    throw new Exception("Two launcher instances acquired the build lease.");
                }
                catch (OperationCanceledException) { }
            }
            using var releasedLease = await BuildWorkspace.AcquireLeaseAsync(directory, default);
        }
        finally { Directory.Delete(directory, recursive: true); }
        Console.WriteLine("PASS: build retry with mapped previous C output, exclusive build lease and cancellation while waiting.");
        await CleanupAsync();
        await ToolchainAsync();
        SingleInstanceCheck();
    }

    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }

    /// <summary>The startup cleanup removes what nothing uses and leaves alone what any process holds.</summary>
    private static async Task CleanupAsync()
    {
        var data = Path.Combine(Path.GetTempPath(), "ClientLab-cleanup-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Holds, locks and in-use folders.
            Directory.CreateDirectory(data);
            var lockFile = Path.Combine(data, "a.lock"); File.WriteAllText(lockFile, "");
            using (DiskCleanup.Hold(lockFile))
                Check(DiskCleanup.IsHeld(lockFile) && !DiskCleanup.TryRemoveLockFile(lockFile) && File.Exists(lockFile), "A held lock was removed.");
            Check(!DiskCleanup.IsHeld(lockFile) && DiskCleanup.TryRemoveLockFile(lockFile) && !File.Exists(lockFile), "A released lock was kept.");
            var busy = Path.Combine(data, "busy"); Directory.CreateDirectory(Path.Combine(busy, "inner"));
            File.WriteAllText(Path.Combine(busy, "inner", "a.bin"), "a"); File.WriteAllText(Path.Combine(busy, "z.bin"), "z");
            if (OperatingSystem.IsWindows())
                using (File.OpenRead(Path.Combine(busy, "z.bin")))
                    Check(!DiskCleanup.TryRemoveDirectory(data, busy) && File.Exists(Path.Combine(busy, "inner", "a.bin")), "A folder with an open file was partly removed.");
            Check(DiskCleanup.TryRemoveDirectory(data, busy) && !Directory.Exists(busy), "An unused folder was not removed.");

            var sources = Path.Combine(data, "sources");
            var current = Path.Combine(sources, "aaaaaaaaaaaaaaaa"); var old = Path.Combine(sources, "bbbbbbbbbbbbbbbb");
            var running = Path.Combine(sources, "cccccccccccccccc"); var unpacking = Path.Combine(sources, "dddddddddddddddd.0123");
            foreach (var folder in new[] { current, old, running, unpacking }) { Directory.CreateDirectory(folder); File.WriteAllText(Path.Combine(folder, "rt.c"), new string('x', 4096)); }
            var tools = Path.Combine(data, "tools");
            Directory.CreateDirectory(Path.Combine(tools, "java", "bin")); File.WriteAllText(Path.Combine(tools, "java", "bin", "java.exe"), "java");
            File.WriteAllText(Path.Combine(tools, "java.zip"), "zip");
            Directory.CreateDirectory(Path.Combine(tools, "emsdk-" + ToolchainInstaller.EmsdkVersion)); File.WriteAllText(Path.Combine(tools, "emsdk.zip"), "zip");
            Directory.CreateDirectory(Path.Combine(tools, "python", "bin"));
            File.WriteAllText(Path.Combine(tools, "python", OperatingSystem.IsWindows() ? "python.exe" : "bin/python3"), "python");
            File.WriteAllText(Path.Combine(tools, "python-download.tar.gz"), "archive");
            var logs = Path.Combine(data, "packet-logs"); Directory.CreateDirectory(logs);
            for (var index = 0; index < 14; index++)
            {
                var log = Path.Combine(logs, $"packets-{index:00}.jsonl"); File.WriteAllText(log, "{}");
                File.SetLastWriteTimeUtc(log, DateTime.UtcNow.AddMinutes(index - 100));
            }
            Directory.CreateDirectory(Path.Combine(data, DiskCleanup.TrashFolder, "left-over"));
            var lines = new List<string>();
            using (DiskCleanup.Hold(Path.Combine(running, ".in-use")))
                Check(DataCleanup.Run(data, current, lines.Add) > 0, "The cleanup reported nothing freed.");
            Check(Directory.Exists(current) && !Directory.Exists(old) && Directory.Exists(running) && Directory.Exists(unpacking),
                "Sources other launchers use were removed, or unused ones kept.");
            Check(!Directory.Exists(Path.Combine(tools, "java")) && !File.Exists(Path.Combine(tools, "java.zip")) && !File.Exists(Path.Combine(tools, "python-download.tar.gz")),
                "Java or an installed archive was kept.");
            Check(File.Exists(Path.Combine(tools, "emsdk.zip")), "The compiler archive was removed before its unpacking was known complete.");
            var kept = Directory.GetFiles(logs).Select(Path.GetFileName).Order().ToArray();
            Check(kept.Length == PacketCapture.KeptLogs && kept[0] == "packets-04.jsonl", "Packet logs were not rotated to the newest ones.");
            Check(!Directory.Exists(Path.Combine(data, DiskCleanup.TrashFolder)), "The trash was not emptied.");
            Check(lines.Any(line => line.StartsWith("Freed", StringComparison.Ordinal)), "The freed space was not reported.");
            File.WriteAllText(Path.Combine(data, "settings.json"), $$"""{"java":{{System.Text.Json.JsonSerializer.Serialize(Path.Combine(tools, "java", "bin", "java.exe"))}}}""");
            Directory.CreateDirectory(Path.Combine(tools, "java", "bin"));
            Check(!DataCleanup.UnusedTools(data).Any(path => path.StartsWith(Path.Combine(tools, "java"), StringComparison.Ordinal)), "A configured Java was removed.");
            Check(PacketCapture.Prune(logs, files: 10, bytes: 1) > 0 && Directory.GetFiles(logs).Length == 1, "The packet log size cap did not keep only the newest log.");
        }
        finally { Directory.Delete(data, recursive: true); }
        Console.WriteLine("PASS: cleanup removes unused sources, Java, installed archives, old packet logs and trash, and keeps whatever a process holds.");
    }

    /// <summary>The compiler scripts count as installed only once unpacked completely; an interrupted unpack is redone
    /// without losing what <c>emsdk install</c> downloaded into the folder.</summary>
    private static async Task ToolchainAsync()
    {
        var tools = Path.Combine(Path.GetTempPath(), "ClientLab-toolchain-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tools);
            var archive = Path.Combine(tools, "emsdk.zip");
            var folder = "emsdk-" + ToolchainInstaller.EmsdkVersion;
            using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Create))
                foreach (var name in new[] { folder + "/emsdk.py", folder + "/emsdk_manifest.json" })
                    await using (var entry = zip.CreateEntry(name).Open()) await entry.WriteAsync("x"u8.ToArray());
            var sdk = Path.Combine(tools, folder);
            await ToolchainInstaller.InstallScriptsAsync(archive, tools, sdk, default);
            Check(File.Exists(Path.Combine(sdk, "emsdk.py")) && File.Exists(Path.Combine(sdk, ToolchainInstaller.CompleteMarker)) &&
                  Directory.GetDirectories(tools).Length == 1, "A fresh install did not move the complete scripts into place.");
            File.Delete(Path.Combine(sdk, ToolchainInstaller.CompleteMarker)); File.Delete(Path.Combine(sdk, "emsdk.py"));
            Directory.CreateDirectory(Path.Combine(sdk, "upstream")); File.WriteAllText(Path.Combine(sdk, "upstream", "clang"), "downloaded");
            await ToolchainInstaller.InstallScriptsAsync(archive, tools, sdk, default);
            Check(File.Exists(Path.Combine(sdk, "emsdk.py")) && File.Exists(Path.Combine(sdk, ToolchainInstaller.CompleteMarker)) &&
                  File.ReadAllText(Path.Combine(sdk, "upstream", "clang")) == "downloaded", "An interrupted unpack was not repaired in place.");
        }
        finally { Directory.Delete(tools, recursive: true); }
        Console.WriteLine("PASS: the compiler scripts install completely or are unpacked again, keeping downloaded compilers.");
    }

    private static void SingleInstanceCheck()
    {
        var data = Path.Combine(Path.GetTempPath(), "ClientLab-instance-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(data);
        try
        {
            using var activated = new ManualResetEventSlim();
            var messages = new List<string>();
            using (var first = SingleInstance.Acquire(data, messages.Add) ?? throw new Exception("The first launcher did not start."))
            {
                first.Activated += activated.Set;
                Check(SingleInstance.Acquire(data, messages.Add) is null, "A second launcher started on the same data folder.");
                Check(activated.Wait(TimeSpan.FromSeconds(10)) && messages.Count == 0, "The running launcher was not asked to come forward. " + string.Join(" | ", messages));
                var other = Path.Combine(data, "other"); Directory.CreateDirectory(other);
                using var separate = SingleInstance.Acquire(other, messages.Add);
                Check(separate is not null, "A launcher with its own data folder was refused.");
            }
            using var after = SingleInstance.Acquire(data, messages.Add);
            Check(after is not null, "A launcher could not start after the previous one closed.");
        }
        finally { Directory.Delete(data, recursive: true); }
        Console.WriteLine("PASS: one launcher per data folder; a second start brings the first forward.");
    }
}
