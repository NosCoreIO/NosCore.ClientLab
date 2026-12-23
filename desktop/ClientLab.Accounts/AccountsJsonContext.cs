using System.Text.Json.Serialization;

namespace NosCore.ClientLab.Accounts;

[JsonSerializable(typeof(SavedCredentials))]
[JsonSerializable(typeof(SavedSession))]
[JsonSerializable(typeof(SavedLogins))]
public sealed partial class AccountsJsonContext : JsonSerializerContext;
