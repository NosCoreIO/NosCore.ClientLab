using System.Text.Json.Serialization.Metadata;

namespace NosCore.ClientLab.Accounts;

/// <summary>One secret entry (credentials, a kept session, the list of logins) in a vault.</summary>
public interface ISecretStore
{
    Task<T?> ReadAsync<T>(JsonTypeInfo<T> type) where T : class;
    Task SaveAsync<T>(string userName, T value, JsonTypeInfo<T> type);
    Task DeleteAsync();
}
