using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MailKit;

namespace LlamaMail.Services;

internal static class MailTlsValidation
{
    public static void Configure(
        MailService client,
        DebugLogService logs,
        string protocol,
        string scope,
        string host)
    {
        client.ServerCertificateValidationCallback =
            (_, certificate, chain, errors) =>
            {
                if (errors == SslPolicyErrors.None)
                    return true;

                var certificate2 = certificate as X509Certificate2 ??
                                   (certificate is null
                                       ? null
                                       : new X509Certificate2(certificate));
                var chainStatus = chain is null
                    ? "<no chain supplied>"
                    : string.Join(
                        "; ",
                        chain.ChainStatus.Select(status =>
                            $"{status.Status}: {status.StatusInformation.Trim()}"));
                var fingerprint = certificate2 is null
                    ? "<unavailable>"
                    : Convert.ToHexString(
                        SHA256.HashData(certificate2.RawData));
                var message =
                    $"TLS validation failed for {protocol.ToUpperInvariant()} " +
                    $"host '{host}'. Errors: {errors}. " +
                    $"Subject: {certificate2?.Subject ?? "<unavailable>"}. " +
                    $"Issuer: {certificate2?.Issuer ?? "<unavailable>"}. " +
                    $"Valid: {certificate2?.NotBefore:O} - " +
                    $"{certificate2?.NotAfter:O}. SHA-256: {fingerprint}. " +
                    $"Chain: {chainStatus}";

                if (HasOnlyUnavailableRevocationStatus(errors, chain))
                {
                    logs.Write(
                        protocol,
                        "warning",
                        scope,
                        message + " Continuing because the certificate " +
                        "chain is otherwise valid and only the revocation " +
                        "service was unavailable.");
                    return true;
                }

                logs.Write(protocol, "error", scope, message);

                // Hostname, validity, and trust-chain failures remain fatal.
                // Only an otherwise valid chain whose revocation service
                // cannot be reached is accepted above.
                return false;
            };
    }

    internal static bool HasOnlyUnavailableRevocationStatus(
        SslPolicyErrors errors,
        X509Chain? chain)
    {
        if (errors != SslPolicyErrors.RemoteCertificateChainErrors ||
            chain is null ||
            chain.ChainStatus.Length == 0)
            return false;

        return HasOnlyUnavailableRevocationFlags(
            chain.ChainStatus.Select(status => status.Status));
    }

    internal static bool HasOnlyUnavailableRevocationFlags(
        IEnumerable<X509ChainStatusFlags> statuses)
    {
        const X509ChainStatusFlags allowed =
            X509ChainStatusFlags.RevocationStatusUnknown |
            X509ChainStatusFlags.OfflineRevocation;

        var values = statuses.ToArray();
        return values.Length > 0 &&
               values.All(status =>
                   status != X509ChainStatusFlags.NoError &&
                   (status & ~allowed) == X509ChainStatusFlags.NoError);
    }
}
