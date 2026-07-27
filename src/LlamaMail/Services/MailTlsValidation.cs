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
                logs.Write(protocol, "error", scope, message);

                // Never turn a certificate error into a successful connection.
                // The diagnostic above makes hostname and trust-chain failures
                // actionable without weakening transport security.
                return false;
            };
    }
}
