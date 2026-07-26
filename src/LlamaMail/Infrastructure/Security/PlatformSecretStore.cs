using System.Security.Cryptography;
using System.Text;
using ktsu.CredentialCache;
using ktsu.CredentialCache.Storage;
using ktsu.Semantics.Strings;

namespace LlamaMail.Infrastructure.Security;

public sealed class PlatformSecretStore : ISecretStore, IDisposable
{
    private readonly CredentialCache _cache =
        new(CredentialStoreFactory.CreateDefault("LlamaMail"));

    public Task SaveAsync(long accountId, string protocol, string username, string secret) =>
        Task.Run(() =>
        {
            _cache.AddOrReplace(CreateKey(accountId, protocol), new CredentialWithUsernamePassword
            {
                Username = SemanticString<CredentialUsername>.Create(username),
                Password = SemanticString<CredentialPassword>.Create(secret)
            });
        });

    public Task<(string Username, string Secret)?> GetAsync(long accountId, string protocol) =>
        Task.Run<(string Username, string Secret)?>(() =>
        {
            if (!_cache.TryGet(CreateKey(accountId, protocol), out var value) ||
                value is not CredentialWithUsernamePassword credential)
            {
                return null;
            }

            return (credential.Username.ToString(), credential.Password.ToString());
        });

    public Task RemoveAsync(long accountId, string protocol) =>
        Task.Run(() => _cache.Remove(CreateKey(accountId, protocol)));

    public void Dispose() => _cache.Dispose();

    private static PersonaGUID CreateKey(long accountId, string protocol)
    {
        var source = Encoding.UTF8.GetBytes($"LlamaMail:{accountId}:{protocol.Trim().ToLowerInvariant()}");
        var hash = SHA256.HashData(source);
        var guidBytes = hash[..16];
        var guid = new Guid(guidBytes);
        return SemanticString<PersonaGUID>.Create(guid.ToString("D"));
    }
}
