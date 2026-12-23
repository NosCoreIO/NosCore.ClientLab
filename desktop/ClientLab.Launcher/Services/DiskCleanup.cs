namespace NosCore.ClientLab.Launcher.Services;

/// <summary>
/// Best-effort removal that never pulls files out from under another launcher, game server or download. Folders
/// move into the data folder's trash in one step before they are deleted: Windows refuses to move a folder with an
/// open file, so a folder in use stays whole for a later pass instead of being half deleted. Folders that a process
/// uses for a while carry a hold file (<see cref="Hold"/>) that is checked first.
/// </summary>
public static class DiskCleanup
{
    public const string TrashFolder = ".trash";

    public static bool TryRemoveDirectory(string dataDirectory, string path, Action<string>? log = null)
    {
        if (!Directory.Exists(path)) return true;
        var size = log is null ? 0 : SizeOf(path);
        var moved = Path.Combine(dataDirectory, TrashFolder, Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
            Directory.Move(path, moved);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        TryDelete(moved);
        log?.Invoke($"Removed {Path.GetRelativePath(dataDirectory, path)} ({FormatSize(size)}).");
        return true;
    }

    public static bool TryRemoveFile(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Removes folders an interrupted earlier removal left in the trash.</summary>
    public static void EmptyTrash(string dataDirectory)
    {
        var trash = Path.Combine(dataDirectory, TrashFolder);
        if (!Directory.Exists(trash)) return;
        foreach (var folder in Directory.EnumerateDirectories(trash)) TryDelete(folder);
        try { Directory.Delete(trash); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A shared hold: any number of processes may hold the same file, and <see cref="IsHeld"/> sees them all
    /// (Windows sharing modes; an advisory flock elsewhere).</summary>
    public static FileStream? Hold(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    public static bool IsHeld(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Deletes a lock file nobody holds. The exclusive open fails while it is held, and the file goes with the
    /// handle, so a process that waits for the lock simply creates a new one.</summary>
    public static bool TryRemoveLockFile(string path)
    {
        try
        {
            using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    public static long SizeOf(string path)
    {
        try
        {
            if (File.Exists(path)) return new FileInfo(path).Length;
            return Directory.Exists(path) ? new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length) : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0; }
    }

    public static string FormatSize(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):F1} GB" : $"{bytes / (double)(1L << 20):F0} MB";

    private static void TryDelete(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
