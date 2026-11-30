using System.Text.Json.Nodes;

namespace NosCore.ClientLab.Accounts;

public interface IGameforgeIdentity
{
    string InstallationId { get; }
    string UserAgent { get; }
    Task<string> CreateAsync(HttpClient http, JsonObject? request = null);
}

public interface IGameforgeVerification
{
    Task CompleteProofOfWorkAsync(string challengeId);
}
