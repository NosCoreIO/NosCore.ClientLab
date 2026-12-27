using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace NosCore.ClientLab.Accounts;

/// <summary>An account signed in at a NosCore web API: it hands out a fresh launch code for every start of the game.</summary>
public sealed class PrivateServerSession
{
    /// <summary>The account asks for the code of its authenticator app and none was given.</summary>
    public sealed class CodeNeededException() : InvalidOperationException("This account asks for the code from its authenticator app.");

    /// <summary>The web API no longer knows this sign-in: it lasts an hour, and a restart of the web API ends it.</summary>
    public sealed class SessionExpiredException() : InvalidOperationException("The server ended this sign-in. Sign in again.");

    private readonly HttpClient http;
    private readonly JsonNode account;

    private PrivateServerSession(HttpClient http, JsonNode account) => (this.http, this.account) = (http, account);

    public static async Task<PrivateServerSession> SignInAsync(string address, string username, string password, string? code = null, HttpMessageHandler? handler = null)
    {
        if (!Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("Enter the private server's authentication URL.");
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            throw new InvalidOperationException("Enter your private-server account and password.");
        // Local NosCore development uses a self-signed HTTPS certificate. Remote servers
        // retain normal certificate validation.
        handler ??= new HttpClientHandler { ServerCertificateCustomValidationCallback = (request, certificate, chain, errors) =>
            errors == System.Net.Security.SslPolicyErrors.None || request.RequestUri?.IsLoopback == true };
        var http = new HttpClient(handler) { BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            username = username.Trim();
            code = code?.Trim();
            // Asked first: a sign-in without its code counts as a wrong try.
            if (string.IsNullOrEmpty(code) && await AsksForCodeAsync(http, username)) throw new CodeNeededException();
            using var response = await SendAsync(http, "api/v1/auth/thin/sessions", new JsonObject {
                ["identity"] = username, ["password"] = password, ["gfLang"] = "EN", ["locale"] = "en-GB", ["mfa"] = string.IsNullOrEmpty(code) ? null : code });
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidOperationException(string.IsNullOrEmpty(code)
                    ? "The server did not accept this account and password. Check them, then try again. After several wrong tries, wait five minutes."
                    : "The server did not accept this password and code. A code works only once, so try again with the next one. After several wrong tries, wait five minutes.");
            var session = await ReadAsync(response);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session["token"]?.GetValue<string>()
                ?? throw new InvalidDataException("The private server did not return a session token."));
            return new PrivateServerSession(http, session["platformGameAccountId"]?.DeepClone()
                ?? throw new InvalidDataException("The private server did not return a game account."));
        }
        catch { http.Dispose(); throw; }
    }

    /// <summary>A launch code: it works once and only for two minutes, so ask for it right before the game starts.</summary>
    public async Task<string> RequestLaunchCodeAsync()
    {
        using var response = await SendAsync(http, "api/v1/auth/thin/codes", new JsonObject { ["platformGameAccountId"] = account.DeepClone() });
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new SessionExpiredException();
        return (await ReadAsync(response))["code"]?.GetValue<string>() ?? throw new InvalidDataException("The private server did not return a launch code.");
    }

    private static async Task<bool> AsksForCodeAsync(HttpClient http, string username)
    {
        using var response = await SendAsync(http, "api/v1/auth/thin/MfaEnabled?username=" + Uri.EscapeDataString(username));
        return response.IsSuccessStatusCode && await response.Content.ReadAsStringAsync() == "true";
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, string path, JsonObject? body = null)
    {
        try
        {
            return body is null ? await http.GetAsync(path) : await http.PostAsync(path, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        }
        catch (HttpRequestException error)
        {
            throw new InvalidOperationException($"Nothing answers at {http.BaseAddress}. Check the authentication URL in Settings, or try again once the server is up. ({error.Message})", error);
        }
        catch (TaskCanceledException error)
        {
            throw new InvalidOperationException($"{http.BaseAddress} took too long to answer. Try again in a moment.", error);
        }
    }

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException((int)response.StatusCode switch
            {
                429 => "The server has seen too many requests from here. Wait a moment, then try again.",
                >= 500 => "The server is having trouble right now. Try again in a few minutes.",
                var status => $"The server could not complete the sign-in (error {status}). Check the authentication URL in Settings.",
            });
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(), new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject
            ?? throw new InvalidDataException("The private server returned an empty response.");
    }
}
