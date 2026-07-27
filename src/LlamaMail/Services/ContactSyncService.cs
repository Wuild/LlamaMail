using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LlamaMail.Infrastructure.Background;
using LlamaMail.Infrastructure.Data;
using LlamaMail.Infrastructure.Security;
using LlamaMail.Models;

namespace LlamaMail.Services;

public sealed record ContactSyncResult(long AccountId, int AddressBookCount, int ContactCount);
public sealed record ContactMutation(
    string FullName,
    string Email,
    string? Phone = null,
    string? Organization = null,
    string? Title = null,
    string? Note = null,
    string? SourceUid = null,
    IReadOnlyList<string>? Emails = null,
    IReadOnlyList<string>? Phones = null,
    IReadOnlyList<string>? Addresses = null,
    IReadOnlyList<string>? Websites = null);

public sealed partial class ContactSyncService(
    LlamaMailDatabase database,
    ISecretStore secretStore,
    BackgroundJobRunner backgroundJobs,
    DavDiscoveryService davDiscovery,
    DebugLogService logs)
{
    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace CardDav = "urn:ietf:params:xml:ns:carddav";

    public Task<ContactSyncResult> SyncAccountAsync(
        long accountId,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"carddav:{accountId}",
            token => SyncAccountCoreAsync(accountId, token),
            cancellationToken);

    public Task<ContactSyncResult> CreateContactAsync(
        long accountId,
        string? addressBookUrl,
        ContactMutation mutation,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"carddav:{accountId}",
            token => MutateAndSynchronizeAsync(
                accountId,
                addressBookUrl,
                null,
                null,
                HttpMethod.Put,
                mutation,
                token),
            cancellationToken);

    public Task<ContactSyncResult> UpdateContactAsync(
        Contact contact,
        ContactMutation mutation,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(contact.ResourceUrl))
            throw new InvalidOperationException(
                "This contact does not have a CardDAV resource URL and cannot be updated remotely.");

        return backgroundJobs.RunAsync(
            $"carddav:{contact.AccountId}",
            token => MutateAndSynchronizeAsync(
                contact.AccountId,
                contact.AddressBookUrl,
                contact.ResourceUrl,
                contact.ETag,
                HttpMethod.Put,
                mutation,
                token),
            cancellationToken);
    }

    public Task<ContactSyncResult> DeleteContactAsync(
        Contact contact,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(contact.ResourceUrl))
            throw new InvalidOperationException(
                "This contact does not have a CardDAV resource URL and cannot be deleted remotely.");

        return backgroundJobs.RunAsync(
            $"carddav:{contact.AccountId}",
            token => MutateAndSynchronizeAsync(
                contact.AccountId,
                contact.AddressBookUrl,
                contact.ResourceUrl,
                contact.ETag,
                HttpMethod.Delete,
                null,
                token),
            cancellationToken);
    }

    private async Task<ContactSyncResult> MutateAndSynchronizeAsync(
        long accountId,
        string? addressBookUrl,
        string? resourceUrl,
        string? etag,
        HttpMethod method,
        ContactMutation? mutation,
        CancellationToken cancellationToken)
    {
        var account = await database.GetAccountAsync(accountId, cancellationToken) ??
                      throw new InvalidOperationException($"Account {accountId} was not found.");
        if (resourceUrl is null && string.IsNullOrWhiteSpace(addressBookUrl))
        {
            await SyncAccountCoreAsync(accountId, cancellationToken);
            addressBookUrl = (await database.GetContactAddressBooksAsync(
                    accountId,
                    cancellationToken))
                .FirstOrDefault()?.Url;
        }
        var credential = await ResolveCredentialAsync(account, cancellationToken);
        var target = ResolveMutationTarget(addressBookUrl, resourceUrl);

        using var client = CreateClient(credential.Username, credential.Secret);
        await SendMutationAsync(
            client,
            method,
            target,
            mutation is null ? null : BuildVCard(mutation),
            resourceUrl is null ? "*" : etag,
            cancellationToken);
        return await SyncAccountCoreAsync(accountId, cancellationToken);
    }

    private async Task<ContactSyncResult> SyncAccountCoreAsync(
        long accountId,
        CancellationToken cancellationToken)
    {
        var account = await database.GetAccountAsync(accountId, cancellationToken) ??
                      throw new InvalidOperationException($"Account {accountId} was not found.");
        if (!account.SyncContacts)
            return new ContactSyncResult(accountId, 0, 0);

        var credential = await ResolveCredentialAsync(account, cancellationToken);
        var endpoint = ResolveInitialEndpoint(account);
        if (string.IsNullOrWhiteSpace(account.CardDavUrl))
        {
            var discovered = await davDiscovery.DiscoverAsync(
                account.Email,
                credential.Username,
                credential.Secret,
                account.ImapHost,
                cancellationToken);
            if (DavUri.TryCreateHttp(discovered.CardDavUrl, out var discoveredEndpoint))
                endpoint = discoveredEndpoint;
        }

        using var client = CreateClient(credential.Username, credential.Secret);

        DavResponse discovery;
        try
        {
            discovery = await PropFindAsync(
                client,
                endpoint,
                DiscoveryBody,
                "0",
                cancellationToken);
        }
        catch (HttpRequestException exception) when (
            !string.IsNullOrWhiteSpace(account.CardDavUrl) &&
            exception.StatusCode is
                HttpStatusCode.Unauthorized or
                HttpStatusCode.Forbidden or
                HttpStatusCode.NotFound)
        {
            logs.Write(
                "CARDDAV",
                "warning",
                $"DISCOVER account:{accountId}",
                $"Stored CardDAV endpoint '{endpoint}' returned " +
                $"{(int)exception.StatusCode.Value}. Rediscovering it.");
            var rediscovered = await davDiscovery.DiscoverAsync(
                account.Email,
                credential.Username,
                credential.Secret,
                account.ImapHost,
                cancellationToken);
            if (!DavUri.TryCreateHttp(
                    rediscovered.CardDavUrl,
                    out var rediscoveredEndpoint))
                throw;

            endpoint = rediscoveredEndpoint;
            discovery = await PropFindAsync(
                client,
                endpoint,
                DiscoveryBody,
                "0",
                cancellationToken);
        }
        var homeHref = FindHref(discovery.Document, CardDav + "addressbook-home-set");
        if (homeHref is null)
        {
            var principalHref = FindHref(discovery.Document, Dav + "current-user-principal");
            if (principalHref is not null)
            {
                var principalUri = ResolveUri(discovery.FinalUri, principalHref);
                var principal = await PropFindAsync(client, principalUri, DiscoveryBody, "0", cancellationToken);
                homeHref = FindHref(principal.Document, CardDav + "addressbook-home-set");
                discovery = principal;
            }
        }

        var homeUri = homeHref is null ? discovery.FinalUri : ResolveUri(discovery.FinalUri, homeHref);
        var booksDocument = await PropFindAsync(client, homeUri, AddressBookListBody, "1", cancellationToken);
        var addressBooks = ParseAddressBooks(
            accountId,
            booksDocument.Document,
            booksDocument.FinalUri);
        if (addressBooks.Count == 0)
        {
            addressBooks.Add(new ContactAddressBook(
                accountId,
                EnsureTrailingSlash(booksDocument.FinalUri).ToString(),
                "Contacts"));
        }

        var contacts = new List<RemoteContact>();
        var synchronizedAddressBooks = new List<ContactAddressBook>();
        var successfulAddressBooks = 0;
        Exception? lastAddressBookError = null;
        foreach (var addressBook in addressBooks)
        {
            try
            {
                var addressBookUri = DavUri.EnsureHttp(new Uri(addressBook.Url));
                var result = await ReportAsync(
                    client,
                    addressBookUri,
                    AddressBookQueryBody,
                    "1",
                    cancellationToken);
                contacts.AddRange(ParseContacts(result.Document, addressBook.Url));
                synchronizedAddressBooks.Add(addressBook);
                successfulAddressBooks++;
            }
            catch (Exception exception) when (
                exception is HttpRequestException or System.Xml.XmlException)
            {
                lastAddressBookError = exception;
                logs.Write(
                    "CARDDAV",
                    "warning",
                    $"SYNC {addressBook.Url}",
                    exception.Message);
            }
        }
        if (successfulAddressBooks == 0 && lastAddressBookError is not null)
            throw new InvalidOperationException(
                "None of the discovered CardDAV address books could be read.",
                lastAddressBookError);

        var deduplicated = contacts
            .Where(contact => !string.IsNullOrWhiteSpace(contact.Email))
            .GroupBy(
                contact => $"{contact.SourceUid}\n{contact.Email}",
                StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        await database.ReplaceCardDavContactsAsync(
            accountId,
            synchronizedAddressBooks,
            deduplicated,
            cancellationToken);
        await database.SetCardDavUrlAsync(accountId, homeUri.ToString(), cancellationToken);
        logs.Write(
            "CARDDAV",
            "info",
            $"SYNC account:{accountId}",
            $"Address books={successfulAddressBooks}; contacts={deduplicated.Count}");
        return new ContactSyncResult(accountId, successfulAddressBooks, deduplicated.Count);
    }

    private static Uri ResolveInitialEndpoint(MailAccount account)
    {
        if (DavUri.TryCreateHttp(account.CardDavUrl, out var configured))
            return configured;

        var domain = account.Email.Split('@').LastOrDefault();
        if (string.IsNullOrWhiteSpace(domain))
            throw new InvalidOperationException("Cannot discover CardDAV without a valid email domain.");
        return new Uri($"https://{domain}/.well-known/carddav");
    }

    private async Task<(string Username, string Secret)> ResolveCredentialAsync(
        MailAccount account,
        CancellationToken cancellationToken) =>
        await secretStore.GetAsync(account.Id, "carddav") ??
        await secretStore.GetAsync(
            account.Id,
            account.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase)
                ? "pop3"
                : "imap") ??
        throw new InvalidOperationException(
            "The CardDAV password is missing from the system keyring.");

    private static HttpClient CreateClient(string username, string secret)
    {
        var client = new HttpClient(
            new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{secret}")));
        return client;
    }

    private static Uri ResolveMutationTarget(string? addressBookUrl, string? resourceUrl)
    {
        if (DavUri.TryCreateHttp(resourceUrl, out var existing))
            return existing;
        if (!DavUri.TryCreateHttp(addressBookUrl, out var addressBook))
            throw new InvalidOperationException("Select a CardDAV address book first.");
        return new Uri(
            EnsureTrailingSlash(addressBook),
            $"{Guid.NewGuid():N}.vcf");
    }

    private async Task SendMutationAsync(
        HttpClient client,
        HttpMethod method,
        Uri uri,
        string? body,
        string? precondition,
        CancellationToken cancellationToken)
    {
        var current = uri;
        for (var redirects = 0; redirects < 6; redirects++)
        {
            var scope = $"{method.Method} {current}";
            logs.WritePayload("CARDDAV", "trace", scope, "CLIENT VCARD", body ?? "");
            using var request = new HttpRequestMessage(method, current);
            if (body is not null)
                request.Content = new StringContent(body, Encoding.UTF8, "text/vcard");
            if (!string.IsNullOrWhiteSpace(precondition))
            {
                request.Headers.TryAddWithoutValidation(
                    precondition == "*" ? "If-None-Match" : "If-Match",
                    precondition);
            }

            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or
                HttpStatusCode.Redirect or
                HttpStatusCode.TemporaryRedirect or
                HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is null)
                    throw new HttpRequestException(
                        $"CardDAV endpoint {current} redirected without a location.");
                current = ResolveUri(current, response.Headers.Location.ToString());
                continue;
            }

            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            logs.WritePayload("CARDDAV", "trace", scope, "SERVER BODY", responseBody);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"CardDAV {method.Method} failed with {(int)response.StatusCode} " +
                    $"{response.ReasonPhrase}.");
            }

            return;
        }

        throw new HttpRequestException("CardDAV mutation exceeded the redirect limit.");
    }

    internal static string BuildVCard(ContactMutation mutation)
    {
        var uid = string.IsNullOrWhiteSpace(mutation.SourceUid)
            ? Guid.NewGuid().ToString("N")
            : mutation.SourceUid;
        var lines = new List<string>
        {
            "BEGIN:VCARD",
            "VERSION:3.0",
            $"UID:{uid}",
            $"FN:{EscapeVCard(mutation.FullName)}"
        };
        foreach (var email in NormalizeValues(mutation.Emails, mutation.Email))
            lines.Add($"EMAIL;TYPE=INTERNET:{EscapeVCard(email)}");
        foreach (var phone in NormalizeValues(mutation.Phones, mutation.Phone))
            AddVCardLine(lines, "TEL", phone);
        foreach (var address in NormalizeValues(mutation.Addresses))
            lines.Add($"ADR;TYPE=OTHER:;;{EscapeVCard(address)};;;;");
        foreach (var website in NormalizeValues(mutation.Websites))
            AddVCardLine(lines, "URL", website);
        AddVCardLine(lines, "ORG", mutation.Organization);
        AddVCardLine(lines, "TITLE", mutation.Title);
        AddVCardLine(lines, "NOTE", mutation.Note);
        lines.Add("END:VCARD");
        return string.Join("\r\n", lines) + "\r\n";
    }

    private static void AddVCardLine(List<string> lines, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            lines.Add($"{name}:{EscapeVCard(value)}");
    }

    private static IReadOnlyList<string> NormalizeValues(
        IReadOnlyList<string>? values,
        string? primary = null) =>
        new[] { primary }
            .Concat(values ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string EscapeVCard(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\r\n", "\\n", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace(";", "\\;", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal);

    private async Task<DavResponse> PropFindAsync(
        HttpClient client,
        Uri uri,
        string body,
        string depth,
        CancellationToken cancellationToken) =>
        await SendDavAsync(client, new HttpMethod("PROPFIND"), uri, body, depth, cancellationToken);

    private async Task<DavResponse> ReportAsync(
        HttpClient client,
        Uri uri,
        string body,
        string depth,
        CancellationToken cancellationToken) =>
        await SendDavAsync(client, new HttpMethod("REPORT"), uri, body, depth, cancellationToken);

    private async Task<DavResponse> SendDavAsync(
        HttpClient client,
        HttpMethod method,
        Uri uri,
        string body,
        string depth,
        CancellationToken cancellationToken)
    {
        var current = uri;
        for (var redirects = 0; redirects < 6; redirects++)
        {
            var scope = $"{method.Method} {current}";
            logs.Write("CARDDAV", "trace", scope, $"CLIENT Depth: {depth}");
            logs.WritePayload("CARDDAV", "trace", scope, "CLIENT XML", body);
            using var request = new HttpRequestMessage(method, current)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/xml")
            };
            request.Headers.TryAddWithoutValidation("Depth", depth);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            logs.Write(
                "CARDDAV",
                "trace",
                scope,
                $"SERVER HTTP/{response.Version} {(int)response.StatusCode} {response.ReasonPhrase}; " +
                string.Join("; ", response.Headers.Select(header => $"{header.Key}: {string.Join(", ", header.Value)}")));

            if (response.StatusCode is HttpStatusCode.MovedPermanently or
                HttpStatusCode.Redirect or
                HttpStatusCode.TemporaryRedirect or
                HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is null)
                    throw new HttpRequestException($"CardDAV endpoint {current} redirected without a location.");
                current = ResolveUri(current, response.Headers.Location.ToString());
                continue;
            }

            var xml = await response.Content.ReadAsStringAsync(cancellationToken);
            logs.WritePayload("CARDDAV", "trace", scope, "SERVER XML", xml);
            if (!response.IsSuccessStatusCode && response.StatusCode != (HttpStatusCode)207)
            {
                throw new HttpRequestException(
                    $"CardDAV request to {current} failed with " +
                    $"{(int)response.StatusCode} {response.ReasonPhrase}.",
                    null,
                    response.StatusCode);
            }

            return new DavResponse(current, XDocument.Parse(xml));
        }

        throw new HttpRequestException("CardDAV discovery exceeded the redirect limit.");
    }

    private static string? FindHref(XDocument document, XName propertyName) =>
        document.Descendants(propertyName)
            .Elements(Dav + "href")
            .Select(element => element.Value.Trim())
            .FirstOrDefault(value => value.Length > 0);

    private static List<ContactAddressBook> ParseAddressBooks(
        long accountId,
        XDocument document,
        Uri baseUri) =>
        document.Descendants(Dav + "response")
            .Where(response => response
                .Descendants(Dav + "resourcetype")
                .Elements(CardDav + "addressbook")
                .Any())
            .Select(response =>
            {
                var href = response.Element(Dav + "href")?.Value.Trim();
                if (string.IsNullOrWhiteSpace(href))
                    return null;
                var url = EnsureTrailingSlash(ResolveUri(baseUri, href)).ToString();
                var name = response
                    .Descendants(Dav + "displayname")
                    .Select(element => element.Value.Trim())
                    .FirstOrDefault(value => value.Length > 0);
                return new ContactAddressBook(
                    accountId,
                    url,
                    string.IsNullOrWhiteSpace(name) ? AddressBookNameFromUrl(url) : name);
            })
            .Where(book => book is not null)
            .Cast<ContactAddressBook>()
            .GroupBy(book => book.Url, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

    private static IEnumerable<RemoteContact> ParseContacts(
        XDocument document,
        string addressBookUrl)
    {
        foreach (var response in document.Descendants(Dav + "response"))
        {
            var href = response.Element(Dav + "href")?.Value.Trim() ?? Guid.NewGuid().ToString("N");
            var resourceUrl = ResolveUri(new Uri(addressBookUrl), href).ToString();
            var etag = response.Descendants(Dav + "getetag").FirstOrDefault()?.Value.Trim();
            var cardData = response.Descendants(CardDav + "address-data").FirstOrDefault()?.Value;
            if (string.IsNullOrWhiteSpace(cardData))
                continue;

            foreach (var contact in ParseVCard(cardData, href, etag))
                yield return contact with
                {
                    AddressBookUrl = addressBookUrl,
                    ResourceUrl = resourceUrl
                };
        }
    }

    internal static IReadOnlyList<RemoteContact> ParseVCard(string vcard, string fallbackUid, string? etag)
    {
        var unfolded = FoldedLineRegex().Replace(vcard.Replace("\r\n", "\n"), "");
        var values = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in unfolded.Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            var property = line[..colon].Split(';')[0].Trim();
            var groupSeparator = property.LastIndexOf('.');
            if (groupSeparator >= 0)
                property = property[(groupSeparator + 1)..];
            var value = UnescapeVCard(line[(colon + 1)..].Trim());
            if (property.Equals("EMAIL", StringComparison.OrdinalIgnoreCase) &&
                value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                value = value["mailto:".Length..];
            if (!values.TryGetValue(property, out var list))
            {
                list = [];
                values[property] = list;
            }
            if (!string.IsNullOrWhiteSpace(value))
                list.Add(value);
        }

        var uid = First(values, "UID") ?? fallbackUid;
        var name = First(values, "FN");
        var emails = Distinct(values, "EMAIL");
        var phones = Distinct(values, "TEL");
        var addresses = Distinct(values, "ADR")
            .Select(FormatAddress)
            .Where(value => value.Length > 0)
            .ToArray();
        var websites = Distinct(values, "URL");
        var organization = FormatStructuredValue(First(values, "ORG"));
        var title = First(values, "TITLE");
        var note = First(values, "NOTE");

        return
        [
            new RemoteContact(
                uid,
                name,
                emails.FirstOrDefault() ?? "",
                phones.FirstOrDefault(),
                organization,
                title,
                note,
                etag,
                Emails: emails,
                Phones: phones,
                Addresses: addresses,
                Websites: websites)
        ];
    }

    private static string? First(Dictionary<string, List<string>> values, string name) =>
        values.TryGetValue(name, out var items) ? items.FirstOrDefault() : null;

    private static string[] Distinct(
        Dictionary<string, List<string>> values,
        string name) =>
        (values.GetValueOrDefault(name) ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string FormatAddress(string value) =>
        string.Join(
            ", ",
            value.Split(';')
                .Select(part => part.Trim())
                .Where(part => part.Length > 0));

    private static string? FormatStructuredValue(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : string.Join(
                " · ",
                value.Split(';')
                    .Select(part => part.Trim())
                    .Where(part => part.Length > 0));

    private static string UnescapeVCard(string value) =>
        value.Replace("\\n", "\n", StringComparison.OrdinalIgnoreCase)
            .Replace("\\,", ",", StringComparison.Ordinal)
            .Replace("\\;", ";", StringComparison.Ordinal)
            .Replace("\\\\", "\\", StringComparison.Ordinal);

    private static Uri ResolveUri(Uri baseUri, string href) =>
        DavUri.Resolve(baseUri, href);

    private static Uri EnsureTrailingSlash(Uri uri) =>
        uri.AbsolutePath.EndsWith("/", StringComparison.Ordinal)
            ? uri
            : new Uri(uri.ToString() + "/");

    private static string AddressBookNameFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return "Contacts";
        var segment = uri.Segments
            .Select(value => Uri.UnescapeDataString(value.Trim('/')))
            .LastOrDefault(value => value.Length > 0);
        return string.IsNullOrWhiteSpace(segment) ? "Contacts" : segment;
    }

    private sealed record DavResponse(Uri FinalUri, XDocument Document);

    private const string DiscoveryBody =
        """
        <?xml version="1.0" encoding="utf-8" ?>
        <d:propfind xmlns:d="DAV:" xmlns:card="urn:ietf:params:xml:ns:carddav">
          <d:prop>
            <d:current-user-principal />
            <card:addressbook-home-set />
          </d:prop>
        </d:propfind>
        """;

    private const string AddressBookListBody =
        """
        <?xml version="1.0" encoding="utf-8" ?>
        <d:propfind xmlns:d="DAV:" xmlns:card="urn:ietf:params:xml:ns:carddav">
          <d:prop>
            <d:displayname />
            <d:resourcetype />
            <d:getetag />
          </d:prop>
        </d:propfind>
        """;

    private const string AddressBookQueryBody =
        """
        <?xml version="1.0" encoding="utf-8" ?>
        <card:addressbook-query xmlns:d="DAV:" xmlns:card="urn:ietf:params:xml:ns:carddav">
          <d:prop>
            <d:getetag />
            <card:address-data />
          </d:prop>
        </card:addressbook-query>
        """;

    [GeneratedRegex(@"\n[ \t]")]
    private static partial Regex FoldedLineRegex();
}
