namespace LlamaMail.Infrastructure.Security;

public interface ISecretStore
{
    Task SaveAsync(long accountId, string protocol, string username, string secret);
    Task<(string Username, string Secret)?> GetAsync(long accountId, string protocol);
    Task RemoveAsync(long accountId, string protocol);
}
