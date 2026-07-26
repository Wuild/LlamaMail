using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using LlamaMail.Infrastructure.Background;

namespace LlamaMail.Services;

public sealed record DavDiscoveryResult(string? CardDavUrl, string? CalDavUrl);

public sealed class DavDiscoveryService(
    BackgroundJobRunner backgroundJobs,
    DebugLogService logs)
{
    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace CardDav = "urn:ietf:params:xml:ns:carddav";
    private static readonly XNamespace CalDav = "urn:ietf:params:xml:ns:caldav";

    public Task<DavDiscoveryResult> DiscoverAsync(
        string email,
        string username,
        string password,
        string? incomingHost = null,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"dav:discover:{email.Trim().ToLowerInvariant()}",
            token => DiscoverCoreAsync(email, username, password, incomingHost, token),
            cancellationToken);

    private async Task<DavDiscoveryResult> DiscoverCoreAsync(
        string email,
        string username,
        string password,
        string? incomingHost,
        CancellationToken cancellationToken)
    {
        var domain = email.Split('@').LastOrDefault();
        if (string.IsNullOrWhiteSpace(domain))
            return new DavDiscoveryResult(null, null);

        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));

        // Match the Electron client: the verified incoming-mail host is the
        // strongest DAV hint, followed by its parent domains and finally the
        // email domain.
        var hosts = new[] { incomingHost, domain }
            .Where(host => !string.IsNullOrWhiteSpace(host))
            .SelectMany(host => ExpandHostCandidates(host!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var cardDav = await DiscoverHomeAsync(
            client, hosts, email, "carddav",
            CardDav + "addressbook-home-set", cancellationToken);
        var calDav = await DiscoverHomeAsync(
            client, hosts, email, "caldav",
            CalDav + "calendar-home-set", cancellationToken);
        return new DavDiscoveryResult(cardDav?.ToString(), calDav?.ToString());
    }

    private async Task<Uri?> DiscoverHomeAsync(
        HttpClient client,
        IEnumerable<string> hosts,
        string email,
        string kind,
        XName homeProperty,
        CancellationToken cancellationToken)
    {
        foreach (var host in hosts)
        {
            var candidates = BuildCandidates(host, email, kind);
            foreach (var candidate in candidates)
            {
                try
                {
                    var response = await PropFindAsync(client, candidate, cancellationToken);
                    var home = FindHref(response.Document, homeProperty);
                    if (home is not null)
                        return Resolve(response.FinalUri, home);

                    if (IsCollection(response.Document, kind) ||
                        candidate.AbsolutePath.Contains(
                            "/radicale/",
                            StringComparison.OrdinalIgnoreCase))
                        return EnsureTrailingSlash(response.FinalUri);

                    var principal = FindHref(response.Document, Dav + "current-user-principal");
                    if (principal is null)
                        continue;
                    var principalResponse = await PropFindAsync(
                        client,
                        Resolve(response.FinalUri, principal),
                        cancellationToken);
                    home = FindHref(principalResponse.Document, homeProperty);
                    if (home is not null)
                        return Resolve(principalResponse.FinalUri, home);
                }
                catch (Exception exception) when (
                    exception is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
                {
                    logs.Write(
                        kind.Equals("caldav", StringComparison.OrdinalIgnoreCase) ? "CALDAV" : "CARDDAV",
                        "warning",
                        $"DISCOVER {candidate}",
                        exception.Message);
                }
            }
        }
        return null;
    }

    private static IReadOnlyList<Uri> BuildCandidates(
        string host,
        string email,
        string kind)
    {
        var normalizedEmail = email.Trim().ToLowerInvariant();
        var encodedEmail = Uri.EscapeDataString(normalizedEmail);
        return new[]
            {
                $"https://{host}/radicale/{normalizedEmail}/",
                $"https://{host}/radicale/{encodedEmail}/",
                $"https://{host}/.well-known/{kind}",
                $"https://{kind}.{host}/",
                $"https://{kind}.{host}/.well-known/{kind}",
                $"https://{host}/"
            }
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(value => new Uri(value))
            .ToArray();
    }

    private static bool IsCollection(XDocument document, string kind)
    {
        var collectionName = kind.Equals(
            "caldav",
            StringComparison.OrdinalIgnoreCase)
            ? CalDav + "calendar"
            : CardDav + "addressbook";
        return document.Descendants(collectionName).Any();
    }

    private static Uri EnsureTrailingSlash(Uri uri) =>
        uri.AbsolutePath.EndsWith("/", StringComparison.Ordinal)
            ? uri
            : new Uri(uri.ToString() + "/");

    private static IEnumerable<string> ExpandHostCandidates(string value)
    {
        var host = value.Trim().TrimEnd('.');
        if (Uri.TryCreate(host, UriKind.Absolute, out var uri))
            host = uri.Host;
        if (host.Length == 0)
            yield break;

        yield return host;
        var labels = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length >= 3)
            yield return string.Join('.', labels.Skip(1));
    }

    private async Task<(Uri FinalUri, XDocument Document)> PropFindAsync(
        HttpClient client,
        Uri initial,
        CancellationToken cancellationToken)
    {
        var current = initial;
        for (var redirects = 0; redirects < 6; redirects++)
        {
            var source = initial.AbsolutePath.Contains(
                "caldav",
                StringComparison.OrdinalIgnoreCase)
                ? "CALDAV"
                : "CARDDAV";
            var scope = $"PROPFIND {current}";
            logs.Write(source, "trace", scope, "CLIENT Depth: 0");
            logs.WritePayload(source, "trace", scope, "CLIENT XML", DiscoveryBody);
            using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), current)
            {
                Content = new StringContent(DiscoveryBody, Encoding.UTF8, "application/xml")
            };
            request.Headers.TryAddWithoutValidation("Depth", "0");
            using var response = await client.SendAsync(request, cancellationToken);
            logs.Write(
                source,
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
                    throw new HttpRequestException("DAV redirect did not include a location.");
                current = Resolve(current, response.Headers.Location.ToString());
                continue;
            }
            var xml = await response.Content.ReadAsStringAsync(cancellationToken);
            logs.WritePayload(source, "trace", scope, "SERVER XML", xml);
            if (!response.IsSuccessStatusCode && response.StatusCode != (HttpStatusCode)207)
                throw new HttpRequestException($"DAV discovery failed with {(int)response.StatusCode}.");
            return (current, XDocument.Parse(xml));
        }
        throw new HttpRequestException("DAV discovery exceeded the redirect limit.");
    }

    private static string? FindHref(XDocument document, XName property) =>
        document.Descendants(property)
            .Elements(Dav + "href")
            .Select(element => element.Value.Trim())
            .FirstOrDefault(value => value.Length > 0);

    private static Uri Resolve(Uri baseUri, string href) =>
        Uri.TryCreate(href, UriKind.Absolute, out var absolute) ? absolute : new Uri(baseUri, href);

    private const string DiscoveryBody =
        """
        <?xml version="1.0" encoding="utf-8"?>
        <d:propfind xmlns:d="DAV:"
                    xmlns:card="urn:ietf:params:xml:ns:carddav"
                    xmlns:cal="urn:ietf:params:xml:ns:caldav">
          <d:prop>
            <d:current-user-principal />
            <card:addressbook-home-set />
            <cal:calendar-home-set />
          </d:prop>
        </d:propfind>
        """;
}
