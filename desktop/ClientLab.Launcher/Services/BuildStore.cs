using System.Reflection;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace NosCore.ClientLab.Launcher.Services;

/// <summary>
/// Finished game builds under <c>builds/</c>, each described by its <c>build.json</c> and found again by the key of
/// everything it was built from: the client executable, its analysis, the runtime revision, the recompiler and the
/// runtime sources. A launcher switched back and forth, or a patch that leaves the executable alone, reuses a build
/// instead of preparing it again. The active build and the most recently used other one are kept.
/// </summary>
public sealed class BuildStore(string dataDirectory)
{
    public const string RecordFile = "build.json";
    public const string LeaseFile = "build.lease";
    public const string ClientLeaseFile = "client.lease";
    private static readonly string[] RuntimeFiles = ["nostale.js", "nostale.wasm", "nostale-game.wasm"];
    private static readonly ConcurrentDictionary<string, string> SourceFingerprints = new(StringComparer.Ordinal);

    public string Root => Path.Combine(dataDirectory, "builds");

    /// <summary>The recompiler's sources, hashed at build time; its assembly differs per commit even when they do not.</summary>
    private static readonly string RecompilerFingerprint =
        typeof(BuildStore).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(item => item.Key == "RecompilerFingerprint")?.Value
        ?? typeof(NosCore.ClientLab.Recompiler.Program).Assembly.ManifestModule.ModuleVersionId.ToString();

    public static string Key(string executableSha256, string symbolsDirectory, string sourceRoot)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var recompiler = RecompilerFingerprint;
        hash.AppendData(Encoding.UTF8.GetBytes($"clientlab-build-v1\0{executableSha256}\0{NosCore.ClientLab.Recompiler.Program.RuntimeRevision}\0{recompiler}\0" +
            SourceFingerprints.GetOrAdd(Path.GetFullPath(sourceRoot), root => WasmCompiler.HostFingerprint(root, "build")) + "\0"));
        foreach (var file in Directory.GetFiles(symbolsDirectory, "*.txt").Order(StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(file) + "\0"));
            hash.AppendData(File.ReadAllBytes(file));
            hash.AppendData([0]);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..32];
    }

    /// <summary>Creates the folder of a new build; the build counts only once its record is written.</summary>
    public string Create()
    {
        var path = BuildWorkspace.Create(dataDirectory);
        File.WriteAllBytes(Path.Combine(path, LeaseFile), []);
        return path;
    }

    /// <summary>Complete builds: a record whose runtime files are all there.</summary>
    public IEnumerable<(string Directory, JsonObject Record)> Builds()
    {
        if (!Directory.Exists(Root)) yield break;
        foreach (var folder in Directory.EnumerateDirectories(Root))
        {
            if (Path.GetFileName(folder).StartsWith('.')) continue;
            JsonObject? record;
            try { record = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, RecordFile))) as JsonObject; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { continue; }
            if (record is not null && IsComplete(record)) yield return (folder, record);
        }
    }

    /// <summary>The executable and every runtime file it names exist. Builds made before the store have no game
    /// module requirement recorded and are checked as they always were.</summary>
    public static bool IsComplete(JsonObject record)
    {
        if (record["executable"]?.GetValue<string>() is not { } executable || !File.Exists(executable) ||
            record["runtime"]?.GetValue<string>() is not { } runtime) return false;
        var files = record["build_key"] is null ? RuntimeFiles[..2] : RuntimeFiles;
        return files.All(file => new FileInfo(Path.Combine(runtime, file)) is { Exists: true, Length: > 0 });
    }

    /// <summary>A finished build of <paramref name="key"/> whose executable still matches its record.</summary>
    public async Task<JsonObject?> FindAsync(string key, Func<string, Task<string>> sha256)
    {
        foreach (var (_, record) in Builds())
            if (record["build_key"]?.GetValue<string>() == key &&
                await sha256(record["executable"]!.GetValue<string>()) == record["executable_sha256"]?.GetValue<string>())
            {
                Touch(record);
                return record;
            }
        return null;
    }

    /// <summary>Brings a build made before the store into it, by hard link: no copy, and the old folder can go.</summary>
    public JsonObject Adopt(JsonObject record, string key)
    {
        var source = record["runtime"]!.GetValue<string>();
        if (!RuntimeFiles.All(file => File.Exists(Path.Combine(source, file)))) return record;
        var folder = Create();
        var runtime = Path.Combine(folder, "wasm", "web");
        Directory.CreateDirectory(runtime);
        foreach (var file in Directory.EnumerateFiles(source)) GameFiles.Link(file, Path.Combine(runtime, Path.GetFileName(file)));
        var executable = Path.Combine(folder, "compiled-client.exe");
        GameFiles.Link(record["executable"]!.GetValue<string>(), executable);
        var adopted = record.DeepClone().AsObject();
        adopted["executable"] = executable; adopted["runtime"] = runtime; adopted["build_key"] = key;
        Write(folder, adopted);
        return adopted;
    }

    public static void Write(string folder, JsonObject record)
    {
        var path = Path.Combine(folder, RecordFile);
        File.WriteAllText(path + ".tmp", record.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <summary>Marks a build as just used: pruning keeps the most recent ones.</summary>
    public static void Touch(JsonObject record)
    {
        try
        {
            if (record["executable"]?.GetValue<string>() is { } executable && Path.Combine(Path.GetDirectoryName(executable)!, RecordFile) is var path && File.Exists(path))
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Holds the build and the game folder a game server is using, so no launcher removes them meanwhile.</summary>
    public static IDisposable Hold(JsonObject active)
    {
        var holds = new List<FileStream>();
        if (active["executable"]?.GetValue<string>() is { } executable && Path.GetDirectoryName(Path.GetFullPath(executable)) is { } build &&
            File.Exists(Path.Combine(build, RecordFile)) && DiskCleanup.Hold(Path.Combine(build, LeaseFile)) is { } buildHold)
            holds.Add(buildHold);
        if (active["client"]?.GetValue<string>() is { } client && Path.GetDirectoryName(Path.GetFullPath(client)) is { } version &&
            File.Exists(Path.Combine(version, "client-files.json")) && DiskCleanup.Hold(Path.Combine(version, ClientLeaseFile)) is { } clientHold)
            holds.Add(clientHold);
        return new Holds(holds);
    }

    private sealed class Holds(List<FileStream> holds) : IDisposable
    {
        public void Dispose() { foreach (var hold in holds) hold.Dispose(); holds.Clear(); }
    }

    /// <summary>Removes unfinished builds and every finished one except those in use and the <paramref name="recent"/>
    /// most recently used others. Returns the records of the builds that remain.</summary>
    public List<JsonObject> Prune(IReadOnlyCollection<string> inUse, int recent, Action<string>? log = null)
    {
        var kept = new List<JsonObject>();
        if (!Directory.Exists(Root)) return kept;
        var complete = Builds().ToDictionary(item => Path.GetFullPath(item.Directory), item => item.Record, StringComparer.OrdinalIgnoreCase);
        bool Used(string folder) => inUse.Any(path => path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        var others = complete.Keys.Where(folder => !Used(folder))
            .OrderByDescending(folder => File.GetLastWriteTimeUtc(Path.Combine(folder, RecordFile))).Take(recent).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in Directory.EnumerateDirectories(Root).Select(Path.GetFullPath))
        {
            if (Path.GetFileName(folder).StartsWith('.')) continue;
            if (complete.TryGetValue(folder, out var record) && (Used(folder) || others.Contains(folder)) ||
                DiskCleanup.IsHeld(Path.Combine(folder, LeaseFile)) || !DiskCleanup.TryRemoveDirectory(dataDirectory, folder, log))
            {
                if (record is not null) kept.Add(record);
            }
        }
        return kept;
    }

    /// <summary>Compiled objects, runtime modules and game modules no kept build was made from. Builds made before
    /// their caches were recorded keep the most recently used cache entries instead.</summary>
    public void EvictCaches(IReadOnlyCollection<JsonObject> kept, Action<string>? log = null)
    {
        var caches = kept.Select(record => record["caches"] as JsonObject).ToList();
        var unrecorded = caches.Any(cache => cache is null);
        string[] Names(string field) => caches.SelectMany(cache => cache?[field] switch
        {
            JsonArray list => list.Select(item => item?.GetValue<string>() ?? ""),
            JsonValue value => [value.GetValue<string>()],
            _ => [],
        }).Where(name => name.Length > 0).ToArray();
        Evict(Path.Combine(dataDirectory, "cache", "wasm-objects"), Names("objects"), unrecorded ? 2 : 0, log);
        Evict(Path.Combine(dataDirectory, "cache", "host-module"), Names("host_module"), unrecorded ? 1 : 0, log);
        Evict(Path.Combine(dataDirectory, "cache", "game-module"), Names("game_module"), unrecorded ? 1 : 0, log);
    }

    private void Evict(string cache, string[] keep, int recent, Action<string>? log)
    {
        if (!Directory.Exists(cache)) return;
        // Names with a dot are links or compiles still being written.
        var entries = Directory.EnumerateDirectories(cache).Where(path => !Path.GetFileName(path).Contains('.')).ToList();
        var newest = entries.OrderByDescending(Directory.GetLastWriteTimeUtc).Take(recent).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in entries)
            if (!keep.Contains(Path.GetFileName(entry), StringComparer.Ordinal) && !newest.Contains(entry))
                DiskCleanup.TryRemoveDirectory(dataDirectory, entry, log);
    }
}
