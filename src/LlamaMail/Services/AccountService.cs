using LlamaMail.Infrastructure.Background;
using LlamaMail.Infrastructure.Data;
using LlamaMail.Infrastructure.Security;
using LlamaMail.Models;
using DnsClient;
using DnsClient.Protocol;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Net.Smtp;
using MailKit.Security;
using System.Xml.Linq;

namespace LlamaMail.Services;

public sealed record MailServerDiscovery(
    string IncomingProtocol,
    string IncomingHost,
    int IncomingPort,
    bool IncomingSecure,
    string SmtpHost,
    int SmtpPort,
    bool SmtpSecure,
    string Source);

public sealed class AccountService(
    LlamaMailDatabase database,
    ISecretStore secretStore,
    BackgroundJobRunner backgroundJobs,
    DavDiscoveryService davDiscovery,
    DebugLogService logs)
{
    public Task<DavDiscoveryResult> DiscoverDavAsync(
        string email,
        string username,
        string password,
        string? incomingHost = null,
        CancellationToken cancellationToken = default) =>
        davDiscovery.DiscoverAsync(email, username, password, incomingHost, cancellationToken);

    public Task<MailServerDiscovery> DiscoverAsync(
        string email,
        string preferredProtocol,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"account:discover:{email.Trim().ToLowerInvariant()}",
            token => DiscoverCoreAsync(email, preferredProtocol, token),
            cancellationToken);

    public Task<IReadOnlyList<MailAccount>> GetAccountsAsync(CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            "accounts:read",
            GetAccountsCoreAsync,
            cancellationToken);

    private async Task<IReadOnlyList<MailAccount>> GetAccountsCoreAsync(
        CancellationToken cancellationToken)
    {
        var accounts = await database.GetAccountsAsync(cancellationToken);
        foreach (var account in accounts)
        {
            var incomingHost = await ResolveLegacyAutoconfigAliasAsync(
                account.ImapHost,
                cancellationToken);
            var smtpHost = await ResolveLegacyAutoconfigAliasAsync(
                account.SmtpHost,
                cancellationToken);
            if (incomingHost.Equals(
                    account.ImapHost,
                    StringComparison.OrdinalIgnoreCase) &&
                smtpHost.Equals(
                    account.SmtpHost,
                    StringComparison.OrdinalIgnoreCase))
                continue;

            logs.Write(
                "APP",
                "info",
                $"account:{account.Id}:tls-host-migration",
                $"Replaced legacy autoconfig aliases " +
                $"'{account.ImapHost}'/'{account.SmtpHost}' with their " +
                $"canonical TLS hosts '{incomingHost}'/'{smtpHost}'.");
            account.ImapHost = incomingHost;
            account.SmtpHost = smtpHost;
            await database.UpdateAccountMailHostsAsync(
                account.Id,
                incomingHost,
                smtpHost,
                cancellationToken);
        }
        return accounts;
    }

    public Task<long> AddAccountAsync(
        AddMailAccountRequest request,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"account:add:{request.Email.Trim().ToLowerInvariant()}",
            token => AddAccountCoreAsync(request, token),
            cancellationToken);

    private async Task<long> AddAccountCoreAsync(
        AddMailAccountRequest request,
        CancellationToken cancellationToken)
    {
        Validate(request);
        await VerifyAsync(request, cancellationToken);

        var accountId = await database.AddAccountAsync(request, cancellationToken);
        try
        {
            await secretStore.SaveAsync(
                accountId,
                request.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase) ? "pop3" : "imap",
                request.ImapUsername,
                request.ImapPassword);
            await secretStore.SaveAsync(accountId, "smtp", request.SmtpUsername, request.SmtpPassword);
            if (request.SyncContacts)
            {
                await secretStore.SaveAsync(
                    accountId,
                    "carddav",
                    string.IsNullOrWhiteSpace(request.CardDavUsername)
                        ? request.ImapUsername
                        : request.CardDavUsername,
                    string.IsNullOrWhiteSpace(request.CardDavPassword)
                        ? request.ImapPassword
                        : request.CardDavPassword);
            }
            if (request.SyncCalendar)
            {
                await secretStore.SaveAsync(
                    accountId,
                    "caldav",
                    string.IsNullOrWhiteSpace(request.CalDavUsername)
                        ? request.ImapUsername
                        : request.CalDavUsername,
                    string.IsNullOrWhiteSpace(request.CalDavPassword)
                        ? request.ImapPassword
                        : request.CalDavPassword);
            }
            return accountId;
        }
        catch
        {
            await database.DeleteAccountAsync(accountId, cancellationToken);
            await secretStore.RemoveAsync(accountId, "imap");
            await secretStore.RemoveAsync(accountId, "pop3");
            await secretStore.RemoveAsync(accountId, "smtp");
            await secretStore.RemoveAsync(accountId, "carddav");
            await secretStore.RemoveAsync(accountId, "caldav");
            throw;
        }
    }

    public Task DeleteAccountAsync(long accountId, CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"account:{accountId}",
            token => DeleteAccountCoreAsync(accountId, token),
            cancellationToken);

    private async Task DeleteAccountCoreAsync(long accountId, CancellationToken cancellationToken)
    {
        await database.DeleteAccountAsync(accountId, cancellationToken);
        await secretStore.RemoveAsync(accountId, "imap");
        await secretStore.RemoveAsync(accountId, "pop3");
        await secretStore.RemoveAsync(accountId, "smtp");
        await secretStore.RemoveAsync(accountId, "carddav");
        await secretStore.RemoveAsync(accountId, "caldav");
    }

    private async Task VerifyAsync(AddMailAccountRequest request, CancellationToken cancellationToken)
    {
        if (request.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase))
        {
            using var protocolLog = MailProtocolLogging.Create(
                logs,
                "POP3",
                $"verify:{request.Email}");
            using var pop3 = new Pop3Client(protocolLog);
            MailTlsValidation.Configure(
                pop3,
                logs,
                "POP3",
                $"verify:{request.Email}",
                request.ImapHost);
            await pop3.ConnectAsync(
                request.ImapHost,
                request.ImapPort,
                ResolveSecurity(request.ImapSecure),
                cancellationToken);
            await pop3.AuthenticateAsync(request.ImapUsername, request.ImapPassword, cancellationToken);
            await pop3.DisconnectAsync(true, cancellationToken);
        }
        else
        {
            using var protocolLog = MailProtocolLogging.Create(
                logs,
                "IMAP",
                $"verify:{request.Email}");
            using var imap = new ImapClient(protocolLog);
            MailTlsValidation.Configure(
                imap,
                logs,
                "IMAP",
                $"verify:{request.Email}",
                request.ImapHost);
            await imap.ConnectAsync(
                request.ImapHost,
                request.ImapPort,
                ResolveSecurity(request.ImapSecure),
                cancellationToken);
            await imap.AuthenticateAsync(request.ImapUsername, request.ImapPassword, cancellationToken);
            await imap.DisconnectAsync(true, cancellationToken);
        }

        using var smtpProtocolLog = MailProtocolLogging.Create(
            logs,
            "SMTP",
            $"verify:{request.Email}");
        using var smtp = new SmtpClient(smtpProtocolLog);
        MailTlsValidation.Configure(
            smtp,
            logs,
            "SMTP",
            $"verify:{request.Email}",
            request.SmtpHost);
        await smtp.ConnectAsync(
            request.SmtpHost,
            request.SmtpPort,
            ResolveSecurity(request.SmtpSecure),
            cancellationToken);
        await smtp.AuthenticateAsync(request.SmtpUsername, request.SmtpPassword, cancellationToken);
        await smtp.DisconnectAsync(true, cancellationToken);
    }

    private static SecureSocketOptions ResolveSecurity(bool secure) =>
        secure ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;

    internal static void Validate(AddMailAccountRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Email) || !request.Email.Contains('@'))
            throw new ArgumentException("Enter a valid email address.");
        if (request.IncomingProtocol is not ("imap" or "pop3"))
            throw new ArgumentException("Choose IMAP or POP3.");
        if (string.IsNullOrWhiteSpace(request.ImapHost) || request.ImapPort is < 1 or > 65535)
            throw new ArgumentException($"Enter valid {request.IncomingProtocol.ToUpperInvariant()} server settings.");
        if (string.IsNullOrWhiteSpace(request.SmtpHost) || request.SmtpPort is < 1 or > 65535)
            throw new ArgumentException("Enter valid SMTP server settings.");
        if (string.IsNullOrWhiteSpace(request.ImapUsername) || string.IsNullOrEmpty(request.ImapPassword))
            throw new ArgumentException("Incoming-mail username and password are required.");
        if (string.IsNullOrWhiteSpace(request.SmtpUsername) || string.IsNullOrEmpty(request.SmtpPassword))
            throw new ArgumentException("SMTP username and password are required.");
        if (!string.IsNullOrWhiteSpace(request.CardDavUrl) &&
            !DavUri.TryCreateHttp(request.CardDavUrl, out _))
            throw new ArgumentException("CardDAV URL must use HTTP or HTTPS.");
        if (!string.IsNullOrWhiteSpace(request.CalDavUrl) &&
            !DavUri.TryCreateHttp(request.CalDavUrl, out _))
            throw new ArgumentException("CalDAV URL must use HTTP or HTTPS.");
        if (!request.SyncEmail && !request.SyncContacts && !request.SyncCalendar)
            throw new ArgumentException("Select at least one module to synchronize.");
    }

    private async Task<MailServerDiscovery> DiscoverCoreAsync(
        string email,
        string preferredProtocol,
        CancellationToken cancellationToken)
    {
        var address = email.Trim();
        var at = address.LastIndexOf('@');
        if (at <= 0 || at == address.Length - 1)
            throw new ArgumentException("Enter a valid email address before running autodiscovery.");

        var domain = address[(at + 1)..].ToLowerInvariant();
        var protocol = preferredProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase) ? "pop3" : "imap";
        var autoconfigHost = $"autoconfig.{domain}";
        var urls = new List<string>
        {
            $"https://{autoconfigHost}/mail/config-v1.1.xml?emailaddress={Uri.EscapeDataString(address)}",
            $"https://{domain}/.well-known/autoconfig/mail/config-v1.1.xml?emailaddress={Uri.EscapeDataString(address)}"
        };
        try
        {
            var cnameDns = new LookupClient(new LookupClientOptions
            {
                Timeout = TimeSpan.FromSeconds(4),
                Retries = 1,
                UseCache = true
            });
            var cnameResponse = await cnameDns.QueryAsync(
                autoconfigHost,
                QueryType.CNAME,
                cancellationToken: cancellationToken);
            var canonicalHost = cnameResponse.Answers
                .CnameRecords()
                .Select(record =>
                    record.CanonicalName.Value.TrimEnd('.'))
                .FirstOrDefault(host =>
                    !string.IsNullOrWhiteSpace(host) &&
                    !host.Equals(
                        autoconfigHost,
                        StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(canonicalHost))
            {
                urls.Add(
                    $"https://{canonicalHost}/mail/config-v1.1.xml" +
                    $"?emailaddress={Uri.EscapeDataString(address)}");
                logs.Write(
                    "APP",
                    "info",
                    "mail-autodiscovery",
                    $"Autoconfig alias {autoconfigHost} resolves to " +
                    $"{canonicalHost}; trying the canonical TLS host.");
            }
        }
        catch (Exception exception) when (
            exception is DnsResponseException or TaskCanceledException)
        {
            logs.Write(
                "APP",
                "warn",
                "mail-autodiscovery",
                $"CNAME lookup for {autoconfigHost} failed: " +
                exception.Message);
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        foreach (var url in urls.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                logs.Write("APP", "trace", "mail-autodiscovery", $"CLIENT GET {url}");
                using var response = await http.GetAsync(url, cancellationToken);
                logs.Write(
                    "APP",
                    "trace",
                    "mail-autodiscovery",
                    $"SERVER HTTP/{response.Version} {(int)response.StatusCode} {response.ReasonPhrase}");
                if (!response.IsSuccessStatusCode)
                    continue;
                var xml = await response.Content.ReadAsStringAsync(cancellationToken);
                logs.WritePayload("APP", "trace", "mail-autodiscovery", "SERVER XML", xml);
                var document = XDocument.Parse(xml);
                var incoming = document.Descendants()
                    .FirstOrDefault(element =>
                        element.Name.LocalName == "incomingServer" &&
                        string.Equals((string?)element.Attribute("type"), protocol, StringComparison.OrdinalIgnoreCase));
                var outgoing = document.Descendants()
                    .FirstOrDefault(element =>
                        element.Name.LocalName == "outgoingServer" &&
                        string.Equals((string?)element.Attribute("type"), "smtp", StringComparison.OrdinalIgnoreCase));
                if (incoming is null || outgoing is null)
                    continue;

                return new MailServerDiscovery(
                    protocol,
                    Value(incoming, "hostname"),
                    int.Parse(Value(incoming, "port")),
                    IsSecure(Value(incoming, "socketType")),
                    Value(outgoing, "hostname"),
                    int.Parse(Value(outgoing, "port")),
                    IsSecure(Value(outgoing, "socketType")),
                    new Uri(url).Host);
            }
            catch (Exception exception) when (
                exception is HttpRequestException or TaskCanceledException or FormatException)
            {
                logs.Write("APP", "warn", "mail-autodiscovery", exception.ToString());
                // Try the next standard autoconfiguration endpoint.
            }
        }

        try
        {
            var dns = new LookupClient(new LookupClientOptions
            {
                Timeout = TimeSpan.FromSeconds(4),
                Retries = 1,
                UseCache = true
            });
            var response = await dns.QueryAsync(
                domain,
                QueryType.MX,
                cancellationToken: cancellationToken);
            var mxHost = response.Answers
                .MxRecords()
                .OrderBy(record => record.Preference)
                .Select(record => record.Exchange.Value.TrimEnd('.'))
                .FirstOrDefault(host => host.Length > 0);
            if (!string.IsNullOrWhiteSpace(mxHost) &&
                !IsHostedProviderMx(mxHost))
            {
                logs.Write(
                    "APP",
                    "info",
                    "mail-autodiscovery",
                    $"Using published MX fallback {mxHost} for {domain}.");
                return new MailServerDiscovery(
                    protocol,
                    mxHost,
                    protocol == "pop3" ? 995 : 993,
                    true,
                    mxHost,
                    465,
                    true,
                    "domain MX record");
            }
        }
        catch (Exception exception) when (
            exception is DnsResponseException or TaskCanceledException)
        {
            logs.Write(
                "APP",
                "warn",
                "mail-autodiscovery",
                $"MX lookup for {domain} failed: {exception.Message}");
        }

        return new MailServerDiscovery(
            protocol,
            $"{protocol}.{domain}",
            protocol == "pop3" ? 995 : 993,
            true,
            $"smtp.{domain}",
            465,
            true,
            "standard host-name fallback");
    }

    private static bool IsHostedProviderMx(string host) =>
        host.Contains("google.com", StringComparison.OrdinalIgnoreCase) ||
        host.Contains("outlook.com", StringComparison.OrdinalIgnoreCase) ||
        host.Contains("protection.outlook.com", StringComparison.OrdinalIgnoreCase);

    private async Task<string> ResolveLegacyAutoconfigAliasAsync(
        string host,
        CancellationToken cancellationToken)
    {
        if (!host.StartsWith(
                "autoconfig.",
                StringComparison.OrdinalIgnoreCase))
            return host;

        try
        {
            var dns = new LookupClient(new LookupClientOptions
            {
                Timeout = TimeSpan.FromSeconds(4),
                Retries = 1,
                UseCache = true
            });
            var response = await dns.QueryAsync(
                host,
                QueryType.CNAME,
                cancellationToken: cancellationToken);
            return response.Answers
                       .CnameRecords()
                       .Select(record =>
                           record.CanonicalName.Value.TrimEnd('.'))
                       .FirstOrDefault(candidate =>
                           !string.IsNullOrWhiteSpace(candidate)) ??
                   host;
        }
        catch (Exception exception) when (
            exception is DnsResponseException or TaskCanceledException)
        {
            logs.Write(
                "APP",
                "warn",
                "mail-tls-host-migration",
                $"Could not resolve legacy host '{host}': " +
                exception.Message);
            return host;
        }
    }

    private static string Value(XElement parent, string localName) =>
        parent.Elements().First(element => element.Name.LocalName == localName).Value.Trim();

    private static bool IsSecure(string socketType) =>
        socketType.Equals("SSL", StringComparison.OrdinalIgnoreCase) ||
        socketType.Equals("SSL/TLS", StringComparison.OrdinalIgnoreCase);
}
