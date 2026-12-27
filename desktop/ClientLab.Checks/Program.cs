using System.Diagnostics;
using NosCore.ClientLab.Launcher.Services;
using NosCore.ClientLab.Recompiler;

if (args is ["--child", var pidFile])
{
    // Written aside and renamed, so the parent never reads a file that exists but is still empty.
    await File.WriteAllTextAsync(pidFile + ".tmp", Environment.ProcessId.ToString());
    File.Move(pidFile + ".tmp", pidFile);
    await Task.Delay(Timeout.Infinite);
    return;
}

if (args is ["--fake-emcc", .. var emccArguments])
{
    FakeEmcc.Run(emccArguments);
    return;
}

static void Check(bool value, string message)
{
    if (!value) throw new Exception(message);
}

if (args is ["--wasm-toolchain", var bundleDirectory, var toolDirectory])
{
    await WasiToolchainChecks.RunAsync(Path.GetFullPath(bundleDirectory), Path.GetFullPath(toolDirectory));
    return;
}

if (args is ["--game-settings"])
{
    await GameSettingsChecks.RunAsync();
    return;
}
if (args is ["--packet-logger"])
{
    PacketCaptureChecks.Run();
    WebPageChecks.Run();
    await PacketCaptureChecks.HostAsync();
    await PacketPluginChecks.RunAsync();
    return;
}

foreach (var path in new[] { "../escape", "/absolute", "C:\\absolute", "a//b", "a/./b", "a/b.", "a/b " })
{
    try { LauncherCoordinator.SafeRelativePath(path); throw new Exception("Accepted unsafe patch path: " + path); }
    catch (InvalidDataException) { }
}
Check(LauncherCoordinator.SafeRelativePath("NostaleData\\file.NOS") == "NostaleData/file.NOS", "Windows manifest path normalization failed.");

// Unaligned leaf methods using EDX/ECX were missed by the old text.Contains("a") heuristic.
foreach (var bytes in new[] { "9089d0c3", "9089c8c3", "90241fc3", "908b02c3" })
{
    var image = new ExecutableImage(Convert.FromHexString(bytes));
    image.RelocationTargets.Add(0x1001);
    Check(new FunctionDiscovery(image).RelocationSeeds([]).Contains(0x1001), "Missed a relocated Delphi argument-register leaf: " + bytes);
}
var junk = new ExecutableImage(Convert.FromHexString("9083c301c3")); // add ebx,1;ret: no argument register
junk.RelocationTargets.Add(0x1001);
Check(new FunctionDiscovery(junk).RelocationSeeds([]).Count == 0, "A mnemonic letter was mistaken for an argument register.");

var directory = Path.Combine(Path.GetTempPath(), "ClientLab-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
List<int> children = [];
try
{
    await using var app = new LauncherCoordinator(directory, directory);
    using var cancel = new CancellationTokenSource();
    var pidFiles = Enumerable.Range(0, 3).Select(index => Path.Combine(directory, index + ".pid")).ToArray();
    var tasks = pidFiles.Select(file =>
    {
        var arguments = new List<string>();
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") arguments.Add(typeof(LauncherCoordinator).Assembly.Location.Replace("ClientLab.dll", "ClientLab.Checks.dll"));
        arguments.AddRange(["--child", file]);
        return app.RunAsync(Environment.ProcessPath!, arguments, cancel.Token);
    }).ToArray();
    var deadline = Stopwatch.StartNew();
    while (!pidFiles.All(File.Exists) && deadline.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(50);
    Check(pidFiles.All(File.Exists), "Compiler process fixtures did not start.");
    foreach (var file in pidFiles) children.Add(int.Parse(await File.ReadAllTextAsync(file)));
    cancel.Cancel();
    try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10)); throw new Exception("Cancellation was not reported."); }
    catch (OperationCanceledException) { }
    foreach (var pid in children)
    {
        try { using var child = Process.GetProcessById(pid); Check(child.HasExited, "Cancellation left a compiler running."); }
        catch (ArgumentException) { }
    }
}
finally
{
    foreach (var pid in children)
        try { using var child = Process.GetProcessById(pid); if (!child.HasExited) child.Kill(true); child.WaitForExit(5000); } catch (ArgumentException) { }
    // A process that just exited can hold its files for a moment on Windows.
    for (var attempt = 0; ; attempt++)
    {
        try { Directory.Delete(directory, recursive: true); break; }
        catch (IOException) when (attempt < 20) { await Task.Delay(100); }
    }
}
Console.WriteLine("PASS: manifest paths, relocated leaf discovery, and cancellation of parallel compiler processes.");
await CaptchaChecks.RunAsync();
await ProofOfWorkChecks.RunAsync();
await AuthFlowChecks.RunAsync();
await PrivateServerChecks.RunAsync();
await LoginVaultChecks.RunAsync();
await BrowserIdentityChecks.RunAsync();
await BuildWorkspaceChecks.RunAsync();
await GameSettingsChecks.RunAsync();
await RelayChecks.RunAsync();
await ServeChecks.RunAsync();
DiscoveryChecks.Run();
QuitRequestChecks.Run();
await StartupChecks.RunAsync();
await AnalysisChecks.RunAsync();
NewsChecks.Run();
await LauncherMessagesChecks.RunAsync();
await CompilationCacheChecks.RunAsync();
await HostBundleChecks.RunAsync();
await StructuredDispatchChecks.RunAsync();
VerifiedClientChecks.Run();
await GameFilesChecks.RunAsync();
await LauncherUpdateChecks.RunAsync();
await BrowserRuntimeChecks.RunAsync();
OfficialSessionChecks.Run();

if (OperatingSystem.IsWindows())
{
    // An isolated target in the real Windows vault; never reads or changes the user's launcher login.
    var vaultDirectory = Path.Combine(Path.GetTempPath(), "ClientLab-vault-test-" + Guid.NewGuid().ToString("N"));
    var vault = new CredentialStore(vaultDirectory);
    try
    {
        Check(await vault.ReadAsync() is null, "A fresh credential target was not empty.");
        await vault.SaveAsync("test@example.invalid", "test-only-密碼-🔒");
        var credential = await vault.ReadAsync();
        Check(credential == new SavedCredentials("test@example.invalid", "test-only-密碼-🔒"), "Credential vault round-trip failed.");
        await vault.SaveAsync("other@example.invalid", "updated-test-password");
        Check((await vault.ReadAsync())?.Email == "other@example.invalid", "Credential vault update failed.");
        var sessions = new CredentialStore(vaultDirectory, "session");
        await sessions.SaveAsync("session", new SavedSession("test-token", "test-account"), AccountsJsonContext.Default.SavedSession);
        Check(await sessions.ReadAsync(AccountsJsonContext.Default.SavedSession) == new SavedSession("test-token", "test-account") && (await vault.ReadAsync())?.Email == "other@example.invalid",
            "The kept Gameforge session did not round-trip beside the saved account.");
        await sessions.DeleteAsync();
        Check(await sessions.ReadAsync(AccountsJsonContext.Default.SavedSession) is null && await vault.ReadAsync() is not null, "Forgetting the session touched the saved account.");
        // Several remembered logins: an index, and each login's own credentials and session beside the original entries.
        var logins = new CredentialStore(vaultDirectory, "logins");
        var second = new CredentialStore(vaultDirectory, "credentials/0123456789abcdef");
        var secondSession = new CredentialStore(vaultDirectory, "session/0123456789abcdef");
        await logins.SaveAsync("logins", new SavedLogins([new("other@example.invalid", ""), new("second@example.invalid", "0123456789abcdef")], "second@example.invalid"), AccountsJsonContext.Default.SavedLogins);
        await second.SaveAsync("second@example.invalid", "second-password");
        await secondSession.SaveAsync("session", new SavedSession("second-token", "second-account"), AccountsJsonContext.Default.SavedSession);
        var index = await logins.ReadAsync(AccountsJsonContext.Default.SavedLogins);
        Check(index is { Last: "second@example.invalid", Logins.Count: 2 } && index.Logins[1] == new SavedLogin("second@example.invalid", "0123456789abcdef"),
            "The remembered logins did not round-trip.");
        Check((await vault.ReadAsync())?.Email == "other@example.invalid" && (await second.ReadAsync())?.Password == "second-password" &&
              (await secondSession.ReadAsync(AccountsJsonContext.Default.SavedSession))?.Token == "second-token", "A second login's entries were not kept apart from the first.");
        await second.DeleteAsync(); await secondSession.DeleteAsync();
        Check(await second.ReadAsync() is null && await vault.ReadAsync() is not null, "Forgetting a second login touched the first.");
        await vault.DeleteAsync();
        Check(await vault.ReadAsync() is null, "Credential vault delete failed.");
        Console.WriteLine("PASS: Windows credential store save, read, update and delete, with the Gameforge session kept apart from the account and each remembered login kept apart from the others.");
    }
    finally
    {
        foreach (var kind in new[] { "credentials", "session", "logins", "credentials/0123456789abcdef", "session/0123456789abcdef" })
            await new CredentialStore(vaultDirectory, kind).DeleteAsync();
    }
}
