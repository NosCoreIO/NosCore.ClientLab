using System.Reflection;
using System.Security.Cryptography;

namespace NosCore.ClientLab.Launcher.Services;

internal static class SourceAssets
{
    public const string CompleteMarker = ".complete";
    /// <summary>Held while a launcher runs from the folder, so the cleanup of another launcher leaves it alone.</summary>
    public const string InUseFile = ".in-use";
    private static readonly object gate = new();
    private static FileStream? hold;

    public static string Resolve()
    {
        if (Program.Option("--source-root") is { } configured) return Path.GetFullPath(configured);
        var assembly = Assembly.GetExecutingAssembly();
        var names = assembly.GetManifestResourceNames().Where(name => name.StartsWith("Source/", StringComparison.Ordinal)).Order().ToArray();
        var root = Path.Combine(Program.DataDirectory, "sources", Fingerprint(assembly, names));
        lock (gate)
        {
            if (!File.Exists(Path.Combine(root, CompleteMarker))) Extract(assembly, names, root);
            hold ??= DiskCleanup.Hold(Path.Combine(root, InUseFile));
        }
        return root;
    }

    /// <summary>Computed when the launcher is built (ClientLab.Launcher.csproj); hashed here only when that is missing.</summary>
    private static string Fingerprint(Assembly assembly, string[] names)
    {
        var built = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(item => item.Key == "SourceAssetsFingerprint")?.Value;
        if (built is { Length: >= 16 } && built.All(Uri.IsHexDigit)) return built[..16].ToLowerInvariant();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var name in names)
        {
            using var resource = assembly.GetManifestResourceStream(name)!;
            using var memory = new MemoryStream(); resource.CopyTo(memory); hash.AppendData(memory.ToArray());
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
    }

    /// <summary>Unpacks beside the final folder and moves it into place with its marker, so an interrupted start never
    /// leaves a folder that looks complete. Another launcher unpacking the same sources at the same time wins or loses
    /// the move; either way the folder is complete.</summary>
    private static void Extract(Assembly assembly, string[] names, string root)
    {
        var staging = root + "." + Guid.NewGuid().ToString("N");
        try
        {
            foreach (var name in names)
            {
                var target = Path.Combine(staging, name[7..].Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var resource = assembly.GetManifestResourceStream(name)!;
                using var output = File.Create(target); resource.CopyTo(output);
            }
            File.WriteAllText(Path.Combine(staging, CompleteMarker), "1");
            if (Directory.Exists(root) && !File.Exists(Path.Combine(root, CompleteMarker))) Directory.Delete(root, recursive: true);
            try { Directory.Move(staging, root); }
            catch (IOException) when (File.Exists(Path.Combine(root, CompleteMarker))) { }
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
