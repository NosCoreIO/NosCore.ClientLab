using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

internal static class LoginVaultChecks
{
    private sealed class MemoryStore(Dictionary<string, string> entries, string kind) : ISecretStore
    {
        public Task<T?> ReadAsync<T>(JsonTypeInfo<T> type) where T : class =>
            Task.FromResult(entries.TryGetValue(kind, out var json) ? JsonSerializer.Deserialize(json, type) : null);

        public Task SaveAsync<T>(string userName, T value, JsonTypeInfo<T> type)
        {
            entries[kind] = JsonSerializer.Serialize(value, type);
            return Task.CompletedTask;
        }

        public Task DeleteAsync()
        {
            entries.Remove(kind);
            return Task.CompletedTask;
        }
    }

    public static async Task RunAsync()
    {
        var entries = new Dictionary<string, string>();
        var vault = new LoginVault(kind => new MemoryStore(entries, kind));

        Check((await vault.ReadLoginsAsync()).Logins.Count == 0, "A fresh login vault was not empty.");

        await vault.SaveCredentialsAsync("", "legacy@example.invalid", "legacy-password");
        var legacy = await vault.ReadLoginsAsync();
        Check(legacy is { Last: "legacy@example.invalid", Logins: [{ Key: "" }] }, "The single login kept before several could be remembered was not found.");

        await vault.SaveLoginsAsync(new([new("first@example.invalid", "aaaa"), new("second@example.invalid", "bbbb")], "second@example.invalid"));
        await vault.SaveCredentialsAsync("aaaa", "first@example.invalid", "first-password");
        await vault.SaveCredentialsAsync("bbbb", "second@example.invalid", "second-password");
        await vault.SaveSessionAsync("bbbb", new SavedSession("second-token", "second-account"));

        var logins = await vault.ReadLoginsAsync();
        Check(logins is { Last: "second@example.invalid", Logins.Count: 2 }, "The remembered logins did not round-trip.");
        Check((await vault.ReadCredentialsAsync("aaaa"))?.Password == "first-password", "The first login's credentials did not round-trip.");
        Check((await vault.ReadSessionAsync("bbbb"))?.Token == "second-token", "The second login's session did not round-trip.");
        Check(await vault.ReadSessionAsync("aaaa") is null, "A login without a kept session reported one.");

        await vault.ForgetAsync("bbbb");
        var remaining = await vault.ReadLoginsAsync();
        Check(remaining.Logins is [{ Key: "aaaa" }] && remaining.Last == "first@example.invalid", "Forgetting a login did not remove only that login.");
        Check(await vault.ReadCredentialsAsync("bbbb") is null && await vault.ReadSessionAsync("bbbb") is null, "Forgetting a login left its credentials or session behind.");
        Check((await vault.ReadCredentialsAsync("aaaa"))?.Email == "first@example.invalid", "Forgetting a login touched another login.");

        Console.WriteLine("PASS: login vault keeps several logins apart, finds the legacy single login, and forgets one login completely.");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}
