using System.Text.Json.Nodes;

namespace NosCore.ClientLab.Accounts;

public enum SignInStage { NeedCredentials, NeedOtp, NeedCaptcha, ChooseAccount, Ready }

/// <summary>
/// Drives the native sign-in form while the embedded browser runs Gameforge's official identity collector.
/// The same provider is retained for credentials, MFA/CAPTCHA continuation, and account-bound launch.
/// </summary>
public sealed class GameforgeSignIn : IDisposable
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(40) };
    private readonly GameforgeAuthentication auth;
    private readonly IGameforgeIdentity identity;
    private string UserAgent => identity.UserAgent;
    private string? flowId;
    private string? sessionId;
    private string? captchaVersion;

    public SignInStage Stage { get; private set; } = SignInStage.NeedCredentials;
    public JsonArray Accounts { get; private set; } = [];
    public (string Prompt, string Icons, string Target)? Captcha { get; private set; }
    public string? LaunchCode { get; private set; }
    public string? InstallationId { get; private set; }
    public string? ChallengeMessage { get; private set; }
    public string? CaptchaVersion => captchaVersion;

    public static bool IsConfigured(JsonObject settings) =>
        !string.IsNullOrWhiteSpace(settings["identity_file"]?.GetValue<string>());

    public GameforgeSignIn(JsonObject settings, IGameforgeIdentity? provider = null, HttpMessageHandler? handler = null)
    {
        var file = settings["identity_file"]?.GetValue<string>() ?? "";
        if (provider is null && file.Length == 0) throw new InvalidOperationException("A registered Gameforge installation ID is required to sign in.");
        identity = provider ?? new GameforgeIdentity(file, settings["installation_id"]?.GetValue<string>());
        // Kept for every later launch, as long as Gameforge accepts its token.
        auth = new GameforgeAuthentication(settings, handler, identity) { RetainSessions = true };
    }

    public Task SignInAsync(string email, string password) => StepAsync(async () =>
        await ApplyAsync(await auth.LoginAsync(new JsonObject { ["email"] = email.Trim(), ["password"] = password, ["blackbox"] = await BlackboxAsync() }, UserAgent)));

    /// <summary>The token behind the current sign-in, to keep for the next launcher start.</summary>
    public string? SessionToken => sessionId is null ? null : auth.TokenOf(sessionId);

    /// <summary>Signs in with a token kept from an earlier sign-in; throws SessionExpiredException once Gameforge refuses it.</summary>
    public Task ResumeAsync(string token) => StepAsync(async () => await ApplyAsync(await auth.ResumeAsync(token, UserAgent)));

    public Task SubmitOtpAsync(string code) => StepAsync(async () =>
        await ApplyAsync(await auth.ChallengeAsync(new JsonObject { ["flowId"] = flowId, ["otpCode"] = code.Trim(), ["blackbox"] = await BlackboxAsync() })));

    // The on-screen choices are numbered from 1; Gameforge expects a zero-based index, matching the web page.
    public Task SubmitCaptchaAsync(int oneBasedChoice)
    {
        if (oneBasedChoice is < 1 or > 4) throw new InvalidOperationException("Choose one of the four CAPTCHA images.");
        return StepAsync(async () =>
            await ApplyAsync(await auth.ChallengeAsync(new JsonObject { ["flowId"] = flowId, ["answer"] = oneBasedChoice - 1, ["captchaVersion"] = captchaVersion, ["blackbox"] = await BlackboxAsync() })));
    }

    public Task ChooseAccountAsync(string accountId) => StepAsync(async () =>
    {
        var result = await auth.LaunchAsync(new JsonObject { ["sessionId"] = sessionId, ["accountId"] = accountId }, UserAgent, retainSession: true);
        LaunchCode = result["code"]?.GetValue<string>() ?? throw new InvalidOperationException("Gameforge did not return a launch code for this identity.");
        InstallationId = result["installationId"]?.GetValue<string>();
        Stage = SignInStage.Ready;
    });

    /// <summary>Receives what Gameforge actually answered (status, body, request id) when a step fails; the player
    /// sees a plain sentence instead.</summary>
    public Action<string>? Log { get; init; }

    private async Task StepAsync(Func<Task> step)
    {
        try { await step(); }
        catch (Exception error) when (PlainMessage(error) is { } message)
        {
            Log?.Invoke("Gameforge sign-in: " + Details(error));
            if (error is GameforgeAuthentication.GameforgeException failed && GameforgeAuthentication.RefusesCredentials(failed))
                throw new CredentialsRefusedException(message, error);
            throw new InvalidOperationException(message, error);
        }
    }

    /// <summary>The sentence shown to the player for a failed Gameforge request, or null for errors that already read
    /// plainly (they keep their own message).</summary>
    public static string? PlainMessage(Exception error) => error switch
    {
        GameforgeAuthentication.SessionExpiredException => null,
        GameforgeAuthentication.GameforgeException failed => GameforgeMessage(failed),
        HttpRequestException => "ClientLab could not reach Gameforge. Check your internet connection, then try again.",
        TaskCanceledException or TimeoutException => "Gameforge took too long to answer. Check your internet connection, then try again.",
        _ => null,
    };

    private static string GameforgeMessage(GameforgeAuthentication.GameforgeException error)
    {
        // Gameforge refuses launch codes to an account that has never been started from its own client.
        if (((error.Body as JsonObject)?["error"] as JsonObject)?["message"]?.ToString() == "Not allowed to create code")
            return "Gameforge would not start the game for this account yet. Launch NosTale once from the official Gameforge Client with this account, then try again.";
        if (error.Status is 401 or 403 && error.Types.Any(type => type.Contains("OTP"))) return GameforgeAuthentication.OtpRefused;
        return (error.Status, error.Operation) switch
        {
            (429, _) => "Gameforge has seen too many sign-in attempts. Wait a few minutes, then try again.",
            (>= 500, _) => "Gameforge's servers are having trouble right now. Try again in a few minutes.",
            (_, "auth/iovation") => "Gameforge could not verify this device. Wait a moment, then try again.",
            (_, "auth/thin/codes") => "Gameforge would not start the game for this account. Try again, or sign out and sign in again.",
            (401 or 403, "sign-in") => "Gameforge did not accept this email address and password. Check them, then try again.",
            (401 or 403, _) => "Gameforge ended this sign-in. Sign in again.",
            _ => $"Gameforge could not complete the sign-in (error {error.Status}). Try again in a few minutes.",
        };
    }

    private static string Details(Exception error)
    {
        if (error is not GameforgeAuthentication.GameforgeException failed) return error.GetType().Name + ": " + error.Message;
        var body = failed.Body?.ToJsonString() is { Length: > 2 } json ? " " + json[..Math.Min(400, json.Length)] : "";
        var request = failed.RequestId is { Length: > 0 } id ? $" Request {id}." : "";
        return $"{failed.Operation} returned HTTP {failed.Status}.{body}{request}";
    }

    private async Task<string> BlackboxAsync() => await identity.CreateAsync(http);

    private async Task ApplyAsync(JsonObject result)
    {
        for (var attempt = 0; result["challenge"]?.GetValue<string>() == "pow"; attempt++)
        {
            if (attempt >= 2) throw new InvalidOperationException("Gameforge is still requesting device verification. Please wait before trying again.");
            if (identity is not IGameforgeVerification verification)
                throw new InvalidOperationException("Proof-of-work verification requires the launcher's embedded browser.");
            flowId = result["flowId"]!.GetValue<string>();
            await verification.CompleteProofOfWorkAsync(result["challengeId"]!.GetValue<string>());
            // Gameforge validates the proof when credentials are retried; no local success flag grants a session.
            result = await auth.ChallengeAsync(new JsonObject { ["flowId"] = flowId, ["verificationComplete"] = true, ["blackbox"] = await BlackboxAsync() });
        }
        ChallengeMessage = result["message"]?.GetValue<string>();
        switch (result["challenge"]?.GetValue<string>())
        {
            case "otp":
                flowId = result["flowId"]!.GetValue<string>();
                Stage = SignInStage.NeedOtp;
                return;
            case "captcha":
                flowId = result["flowId"]!.GetValue<string>();
                var images = result["images"]!.AsObject();
                captchaVersion = images["version"]?.GetValue<string>();
                Captcha = (images["prompt"]!.GetValue<string>(), images["icons"]!.GetValue<string>(), images["target"]!.GetValue<string>());
                Stage = SignInStage.NeedCaptcha;
                return;
        }
        sessionId = result["sessionId"]?.GetValue<string>() ?? throw new InvalidOperationException("Unexpected sign-in response from Gameforge.");
        Accounts = result["accounts"]!.AsArray().DeepClone().AsArray();
        Stage = SignInStage.ChooseAccount;
    }

    public void Dispose() { http.Dispose(); auth.Dispose(); }

    public sealed class CredentialsRefusedException(string message, Exception inner) : InvalidOperationException(message, inner);
}
