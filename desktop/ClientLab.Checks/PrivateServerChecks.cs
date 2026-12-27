using System.Net;
using System.Text.Json.Nodes;
using NosCore.ClientLab.Accounts;

internal static class PrivateServerChecks
{
    public static async Task RunAsync()
    {
        var plain = new Server();
        var session = await PrivateServerSession.SignInAsync("http://server.invalid", " alice ", "right", handler: plain);
        Check(await session.RequestLaunchCodeAsync() == "code-1" && await session.RequestLaunchCodeAsync() == "code-2" && plain.SignIns == 1,
            "A second launch did not get its own code from the same sign-in.");
        plain.Restarted = true;
        await Fails<PrivateServerSession.SessionExpiredException>(session.RequestLaunchCodeAsync, "Sign in again");

        var refused = await Fails<InvalidOperationException>(() => PrivateServerSession.SignInAsync("http://server.invalid", "alice", "wrong", handler: new Server()), "account and password");
        Check(!refused.Contains("HTTP") && !refused.Contains("400"), "A wrong password still reads as a raw error: " + refused);

        var guarded = new Server { Code = "123456" };
        await Fails<PrivateServerSession.CodeNeededException>(() => PrivateServerSession.SignInAsync("http://server.invalid", "alice", "right", handler: guarded), "authenticator");
        Check(guarded.SignIns == 0, "Finding out that a code is needed counted as a wrong try.");
        await Fails<InvalidOperationException>(() => PrivateServerSession.SignInAsync("http://server.invalid", "alice", "right", "000000", guarded), "works only once");
        session = await PrivateServerSession.SignInAsync("http://server.invalid", "alice", "right", " 123456 ", guarded);
        Check(await session.RequestLaunchCodeAsync() == "code-1", "The right code did not sign in.");

        await Fails<InvalidOperationException>(() => PrivateServerSession.SignInAsync("http://server.invalid", "alice", "right", handler: new Server { Down = true }), "Nothing answers at http://server.invalid/");
        await Fails<InvalidOperationException>(() => PrivateServerSession.SignInAsync("http://server.invalid", "alice", "right", handler: new Server { Busy = true }), "too many requests");
        Console.WriteLine("PASS: a private server's sign-in asks for a code when the account has one, mints a code per launch and explains its refusals.");
    }

    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }

    private static async Task<string> Fails<T>(Func<Task> action, string expected) where T : Exception
    {
        try { await action(); }
        catch (T error) when (error.Message.Contains(expected)) { return error.Message; }
        throw new Exception($"Expected {typeof(T).Name} saying \"{expected}\".");
    }

    // Leaves the sign-ins that share it usable after one of them failed.
    private sealed class Server : HttpMessageHandler
    {
        public string? Code { get; init; }
        public bool Down { get; init; }
        public bool Busy { get; init; }
        public bool Restarted { get; set; }
        public int SignIns { get; private set; }
        private int codes;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            if (Down) throw new HttpRequestException("Connection refused");
            if (Busy) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/MfaEnabled")) return Reply(Code is null ? "false" : "true");
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancel))!;
            if (path.EndsWith("/sessions"))
            {
                SignIns++;
                return body["identity"]!.ToString() == "alice" && body["password"]!.ToString() == "right" && body["mfa"]?.ToString() == Code
                    ? Reply("""{"token":"t","platformGameAccountId":"g"}""") : new HttpResponseMessage(HttpStatusCode.BadRequest);
            }
            return !Restarted && request.Headers.Authorization?.Parameter == "t" && body["platformGameAccountId"]!.ToString() == "g"
                ? Reply($$"""{"code":"code-{{++codes}}"}""") : new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        private static HttpResponseMessage Reply(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}
