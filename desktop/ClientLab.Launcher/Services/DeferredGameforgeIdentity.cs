using System.Text.Json.Nodes;

namespace NosCore.ClientLab.Launcher.Services;

/// <summary>
/// Starts the identity collector only when Gameforge needs a fingerprint (a password sign-in, a check or a launch
/// code). Resuming a kept session needs only the user agent it was used with, so it does not wait for the collector.
/// </summary>
public sealed class DeferredGameforgeIdentity(string installationId, string? knownUserAgent, Func<Task<IGameforgeIdentity>> start)
    : IGameforgeIdentity, IGameforgeVerification
{
    private Task<IGameforgeIdentity>? started;

    public string InstallationId => installationId;
    public bool Started => started is { IsCompletedSuccessfully: true };

    /// <summary>The collector's user agent once it runs, before that the one the kept session was used with.</summary>
    public string? KnownUserAgent => Started ? started!.Result.UserAgent : knownUserAgent;

    public string UserAgent => KnownUserAgent ?? throw new InvalidOperationException("Gameforge identity browser is still starting.");

    public Task<IGameforgeIdentity> StartAsync()
    {
        if (started is null || started.IsFaulted || started.IsCanceled) started = StartCheckedAsync();
        return started;
    }

    private async Task<IGameforgeIdentity> StartCheckedAsync()
    {
        var identity = await start();
        if (identity.InstallationId != installationId)
            throw new InvalidOperationException("The Gameforge installation ID changed while signing in. Please sign in again.");
        return identity;
    }

    public async Task<string> CreateAsync(HttpClient http, JsonObject? request = null) => await (await StartAsync()).CreateAsync(http, request);

    public async Task CompleteProofOfWorkAsync(string challengeId)
    {
        if (await StartAsync() is not IGameforgeVerification verification)
            throw new InvalidOperationException("Proof-of-work verification requires the launcher's embedded browser.");
        await verification.CompleteProofOfWorkAsync(challengeId);
    }
}
