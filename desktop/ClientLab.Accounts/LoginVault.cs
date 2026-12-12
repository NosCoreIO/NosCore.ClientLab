namespace NosCore.ClientLab.Accounts;

/// <summary>
/// The remembered Gameforge logins: an index entry, and each login's credentials and kept session in entries of
/// their own named by the login's key. The empty key is the single login kept before several could be remembered.
/// </summary>
public sealed class LoginVault(Func<string, ISecretStore> store)
{
    public LoginVault(string dataDirectory, string targetPrefix = CredentialStore.DefaultTargetPrefix)
        : this(kind => new CredentialStore(dataDirectory, kind, targetPrefix))
    {
    }

    public static string CredentialsKind(string key) => key.Length == 0 ? "credentials" : "credentials/" + key;

    public static string SessionKind(string key) => key.Length == 0 ? "session" : "session/" + key;

    public async Task<SavedLogins> ReadLoginsAsync()
    {
        try
        {
            if (await store("logins").ReadAsync(AccountsJsonContext.Default.SavedLogins) is { } saved) return saved;
        }
        catch (Exception) { }
        try
        {
            if (await ReadCredentialsAsync("") is { } single) return new([new(single.Email, "")], single.Email);
        }
        catch (Exception) { }
        return new([], null);
    }

    public Task SaveLoginsAsync(SavedLogins logins) => store("logins").SaveAsync("logins", logins, AccountsJsonContext.Default.SavedLogins);

    public Task<SavedCredentials?> ReadCredentialsAsync(string key) =>
        store(CredentialsKind(key)).ReadAsync(AccountsJsonContext.Default.SavedCredentials);

    public Task SaveCredentialsAsync(string key, string email, string password) =>
        store(CredentialsKind(key)).SaveAsync(email, new SavedCredentials(email, password), AccountsJsonContext.Default.SavedCredentials);

    public Task DeleteCredentialsAsync(string key) => store(CredentialsKind(key)).DeleteAsync();

    public Task<SavedSession?> ReadSessionAsync(string key) =>
        store(SessionKind(key)).ReadAsync(AccountsJsonContext.Default.SavedSession);

    public Task SaveSessionAsync(string key, SavedSession session) =>
        store(SessionKind(key)).SaveAsync("session", session, AccountsJsonContext.Default.SavedSession);

    public Task DeleteSessionAsync(string key) => store(SessionKind(key)).DeleteAsync();

    /// <summary>Removes a login from the index with its credentials and kept session.</summary>
    public async Task ForgetAsync(string key)
    {
        var saved = await ReadLoginsAsync();
        var logins = saved.Logins.Where(login => login.Key != key).ToList();
        var last = logins.Any(login => SameEmail(login.Email, saved.Last)) ? saved.Last : logins.FirstOrDefault()?.Email;
        await SaveLoginsAsync(new(logins, last));
        await DeleteCredentialsAsync(key);
        await DeleteSessionAsync(key);
    }

    public static bool SameEmail(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
