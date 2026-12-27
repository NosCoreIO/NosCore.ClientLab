using System.IO.Compression;
using System.Security.Cryptography;

namespace NosCore.ClientLab.Launcher.Services;

public static class ToolchainInstaller
{
    public const string EmsdkVersion = "4.0.19";
    /// <summary>Written once the emsdk scripts are completely unpacked.</summary>
    public const string CompleteMarker = ".clientlab-complete";

    public static async Task<Dictionary<string, string>> InstallAsync(string directory, LauncherCoordinator app, CancellationToken token)
    {
        var tools = Path.Combine(directory, "tools"); Directory.CreateDirectory(tools);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NosCore.ClientLab/0.1");
        app.Status("tools", "Getting the tools ClientLab needs to build NosTale (first time only)…");
        var python = await PythonBootstrap.EnsureAsync(directory, text => app.Status("tools", text));
        token.ThrowIfCancellationRequested();
        var sdk = Path.Combine(tools, "emsdk-" + EmsdkVersion);
        if (!File.Exists(Path.Combine(sdk, CompleteMarker)))
        {
            app.Status("tools", "Downloading the game build tools (first time only)…");
            var archive = Path.Combine(tools, "emsdk.zip");
            await DownloadAsync(http, $"https://github.com/emscripten-core/emsdk/archive/refs/tags/{EmsdkVersion}.zip", archive, null, app, token);
            await InstallScriptsAsync(archive, tools, sdk, token);
            File.Delete(archive);
        }
        var environment = new Dictionary<string, string> { ["EMSDK_PYTHON"] = python };
        app.Status("tools", "Setting up the game build tools (first time only)…");
        await app.RunAsync(python, [Path.Combine(sdk, "emsdk.py"), "install", EmsdkVersion], token, environment);
        await app.RunAsync(python, [Path.Combine(sdk, "emsdk.py"), "activate", EmsdkVersion], token, environment);
        var wrapper = Path.Combine(tools, OperatingSystem.IsWindows() ? "emcc.cmd" : "emcc");
        var compiler = Path.Combine(sdk, "upstream/emscripten/emcc.py");
        if (OperatingSystem.IsWindows())
            await File.WriteAllTextAsync(wrapper, $"@echo off\r\n\"{python}\" \"{compiler}\" %*\r\n", token);
        else
        {
            static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";
            await File.WriteAllTextAsync(wrapper, $"#!/bin/sh\nexec {Quote(python)} {Quote(compiler)} \"$@\"\n", token);
            File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return new() { ["python"] = python, ["emcc"] = wrapper };
    }

    private static async Task DownloadAsync(HttpClient http, string url, string path, string? checksum, LauncherCoordinator app, CancellationToken token)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https") throw new InvalidDataException("Build tools must be downloaded over HTTPS.");
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token); response.EnsureSuccessStatusCode();
        await using (var output = File.Create(path + ".part"))
        await using (var input = await response.Content.ReadAsStreamAsync(token))
        {
            var buffer = new byte[1024 * 1024]; long done = 0; var size = response.Content.Headers.ContentLength ?? 0;
            int length;
            while ((length = await input.ReadOrStallAsync(buffer, token)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, length), token); done += length;
                app.Progress(size > 0 ? done / (double)size : 0);
            }
        }
        if (!string.IsNullOrWhiteSpace(checksum))
        {
            await using var input = File.OpenRead(path + ".part");
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token)) != checksum)
                throw new InvalidDataException("The downloaded tool checksum did not match.");
        }
        File.Move(path + ".part", path, overwrite: true);
    }

    /// <summary>The emsdk scripts (the archive holds one <c>emsdk-&lt;version&gt;</c> folder). A new install unpacks beside the
    /// final folder and moves into place; a folder without the marker (unpacked before the marker existed, or interrupted)
    /// is unpacked over again, keeping the compilers <c>emsdk install</c> already downloaded into it.</summary>
    public static async Task InstallScriptsAsync(string archive, string tools, string sdk, CancellationToken token)
    {
        if (Directory.Exists(sdk)) await ExtractAsync(archive, tools, token);
        else
        {
            var staging = Path.Combine(tools, ".emsdk-" + Guid.NewGuid().ToString("N"));
            try
            {
                await ExtractAsync(archive, staging, token);
                Directory.Move(Path.Combine(staging, Path.GetFileName(sdk)), sdk);
            }
            finally { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
        }
        if (!File.Exists(Path.Combine(sdk, "emsdk.py"))) throw new InvalidDataException("The WebAssembly compiler package is incomplete.");
        await File.WriteAllTextAsync(Path.Combine(sdk, CompleteMarker), EmsdkVersion, token);
    }

    private static async Task ExtractAsync(string archive, string directory, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        if (archive.EndsWith(".zip", StringComparison.Ordinal))
        {
            using var zip = ZipFile.OpenRead(archive);
            var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                var path = Path.GetFullPath(Path.Combine(directory, entry.FullName.Replace('\\', '/')));
                if (!path.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) throw new InvalidDataException("Unsafe tool archive path.");
                var mode = entry.ExternalAttributes >> 16;
                if ((mode & 0xF000) == 0xA000) throw new InvalidDataException("Tool archive contains a symbolic link.");
                if (entry.FullName.EndsWith('/')) { Directory.CreateDirectory(path); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using (var input = entry.Open()) await using (var output = File.Create(path)) await input.CopyToAsync(output, token);
                if (!OperatingSystem.IsWindows() && (mode & 0x49) != 0)
                    File.SetUnixFileMode(path, (UnixFileMode)(mode & 0x1FF));
            }
        }
        else
        {
            await using var file = File.OpenRead(archive); await using var gzip = new GZipStream(file, CompressionMode.Decompress);
            await System.Formats.Tar.TarFile.ExtractToDirectoryAsync(gzip, directory, overwriteFiles: true, cancellationToken: token);
        }
    }
}
