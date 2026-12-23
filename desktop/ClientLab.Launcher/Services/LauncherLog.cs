using System.Text;

namespace NosCore.ClientLab.Launcher.Services;

/// <summary>Writes every Activity line to a daily file under the data folder's logs directory, keeping the newest
/// <see cref="KeptFiles"/> files. A second ClientLab writing the same day gets a file of its own.</summary>
public sealed class LauncherLog : IDisposable
{
    public const int KeptFiles = 10;
    // Outside Windows only an unshared file keeps a second .NET writer out; other programs can read it either way.
    private static readonly FileShare Sharing = OperatingSystem.IsWindows() ? FileShare.Read | FileShare.Delete : FileShare.None;
    private readonly object gate = new();
    private readonly Func<DateTime> clock;
    private StreamWriter? writer;
    private DateOnly day;
    private bool failed;

    public LauncherLog(string dataDirectory, Func<DateTime>? clock = null)
    {
        Directory = Path.Combine(dataDirectory, "logs");
        this.clock = clock ?? (() => DateTime.Now);
    }

    public string Directory { get; }
    public string? FilePath { get; private set; }

    public void Write(string text)
    {
        lock (gate)
        {
            if (failed) return;
            var now = clock();
            try
            {
                if (writer is null || DateOnly.FromDateTime(now) != day) Open(now);
                writer!.WriteLine(now.ToString("HH:mm:ss.fff") + "  " + text);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Logging must never stop the launcher; the Activity page still has the lines.
                failed = true;
                writer?.Dispose(); writer = null;
            }
        }
    }

    private void Open(DateTime now)
    {
        writer?.Dispose(); writer = null;
        System.IO.Directory.CreateDirectory(Directory);
        day = DateOnly.FromDateTime(now);
        var name = "launcher-" + now.ToString("yyyy-MM-dd");
        foreach (var candidate in new[] { name, name + "-" + Environment.ProcessId })
        {
            var path = Path.Combine(Directory, candidate + ".log");
            try
            {
                var stream = new FileStream(path, FileMode.Append, FileAccess.Write, Sharing);
                writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                FilePath = path;
                break;
            }
            catch (IOException) when (candidate == name) { }
        }
        Prune();
    }

    private void Prune()
    {
        foreach (var old in new DirectoryInfo(Directory).EnumerateFiles("launcher-*.log")
                     .OrderByDescending(file => file.LastWriteTimeUtc).ThenByDescending(file => file.Name, StringComparer.Ordinal).Skip(KeptFiles))
        {
            if (string.Equals(old.FullName, FilePath, StringComparison.OrdinalIgnoreCase)) continue;
            try { old.Delete(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Dispose()
    {
        lock (gate) { writer?.Dispose(); writer = null; }
    }
}
