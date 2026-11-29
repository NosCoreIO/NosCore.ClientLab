using System.Text.Json.Nodes;

namespace NosCore.ClientLab.Launcher.Services;

/// <summary>
/// The cleanup a launcher makes once per start, in the background: what earlier versions left behind and nothing
/// uses any more. Builds and compiler caches are pruned by the preparation itself, which owns the build lease.
/// </summary>
public static class DataCleanup
{
    public static long Run(string dataDirectory, string sourceRoot, Action<string> log)
    {
        long freed = 0;
        void Remove(string path)
        {
            var size = DiskCleanup.SizeOf(path);
            if (File.Exists(path) ? DiskCleanup.TryRemoveFile(path) : DiskCleanup.TryRemoveDirectory(dataDirectory, path)) freed += size;
        }
        try
        {
            DiskCleanup.EmptyTrash(dataDirectory);
            foreach (var folder in UnusedSources(dataDirectory, sourceRoot)) Remove(folder);
            foreach (var path in UnusedTools(dataDirectory)) Remove(path);
            freed += PacketCapture.Prune(Path.Combine(dataDirectory, "packet-logs"));
            DiskCleanup.EmptyTrash(dataDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { log("Cleanup stopped early: " + error.Message); }
        if (freed > 0) log($"Freed {DiskCleanup.FormatSize(freed)} of files earlier versions left behind.");
        return freed;
    }

    /// <summary>Embedded sources of other launcher versions that no running launcher holds.</summary>
    public static IEnumerable<string> UnusedSources(string dataDirectory, string sourceRoot)
    {
        var sources = Path.Combine(dataDirectory, "sources");
        if (!Directory.Exists(sources)) yield break;
        var current = Path.GetFullPath(sourceRoot).TrimEnd(Path.DirectorySeparatorChar);
        foreach (var folder in Directory.EnumerateDirectories(sources))
        {
            // A dot marks a folder another launcher is unpacking right now.
            if (Path.GetFileName(folder).Contains('.') || string.Equals(Path.GetFullPath(folder), current, StringComparison.OrdinalIgnoreCase) ||
                DiskCleanup.IsHeld(Path.Combine(folder, SourceAssets.InUseFile))) continue;
            yield return folder;
        }
    }

    /// <summary>Java (and its download) from when the launcher ran Ghidra, and archives whose contents are installed.</summary>
    public static IEnumerable<string> UnusedTools(string dataDirectory)
    {
        var tools = Path.Combine(dataDirectory, "tools");
        if (!Directory.Exists(tools)) yield break;
        var java = Path.Combine(tools, "java");
        var configured = "";
        try { configured = JsonNode.Parse(File.ReadAllText(Path.Combine(dataDirectory, "settings.json")))?["java"]?.GetValue<string>() ?? ""; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { }
        var javaConfigured = configured.Length > 0 && Path.GetFullPath(configured).StartsWith(Path.GetFullPath(java) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (!javaConfigured)
        {
            if (Directory.Exists(java)) yield return java;
            if (File.Exists(java + ".zip")) yield return java + ".zip";
        }
        if (File.Exists(Path.Combine(tools, "emsdk.zip")) && File.Exists(Path.Combine(tools, "emsdk-" + ToolchainInstaller.EmsdkVersion, ToolchainInstaller.CompleteMarker)))
            yield return Path.Combine(tools, "emsdk.zip");
        if (File.Exists(Path.Combine(tools, "python-download.tar.gz")) &&
            File.Exists(Path.Combine(tools, "python", OperatingSystem.IsWindows() ? "python.exe" : "bin/python3")))
            yield return Path.Combine(tools, "python-download.tar.gz");
    }
}
