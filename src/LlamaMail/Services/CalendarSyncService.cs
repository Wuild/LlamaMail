using System.Globalization;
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

public sealed record CalendarSyncResult(long AccountId, int CalendarCount, int EventCount);
public sealed record NewCalendarEventRequest(
    string Summary,
    string? Description,
    string? Location,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    bool IsAllDay,
    string? SourceUid = null);

public sealed partial class CalendarSyncService(
    LlamaMailDatabase database,
    ISecretStore secretStore,
    BackgroundJobRunner backgroundJobs,
    DavDiscoveryService davDiscovery,
    DebugLogService logs)
{
    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace CalDav = "urn:ietf:params:xml:ns:caldav";

    public Task<CalendarSyncResult> SyncAccountAsync(
        long accountId,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"caldav:{accountId}",
            token => SyncAccountCoreAsync(accountId, token),
            cancellationToken);

    public Task<CalendarSyncResult> CreateEventAsync(
        long accountId,
        NewCalendarEventRequest calendarEvent,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"caldav:{accountId}",
            async token =>
            {
                await CreateEventCoreAsync(accountId, calendarEvent, token);
                return await SyncAccountCoreAsync(accountId, token);
            },
            cancellationToken);

    public Task<CalendarSyncResult> UpdateEventAsync(
        long accountId,
        CalendarEvent existingEvent,
        NewCalendarEventRequest calendarEvent,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"caldav:{accountId}",
            async token =>
            {
                await MutateEventCoreAsync(
                    accountId,
                    existingEvent,
                    calendarEvent,
                    delete: false,
                    token);
                return await SyncAccountCoreAsync(accountId, token);
            },
            cancellationToken);

    public Task<CalendarSyncResult> DeleteEventAsync(
        long accountId,
        CalendarEvent calendarEvent,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            $"caldav:{accountId}",
            async token =>
            {
                await MutateEventCoreAsync(
                    accountId,
                    calendarEvent,
                    replacement: null,
                    delete: true,
                    token);
                return await SyncAccountCoreAsync(accountId, token);
            },
            cancellationToken);

    private async Task CreateEventCoreAsync(
        long accountId,
        NewCalendarEventRequest calendarEvent,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(calendarEvent.Summary))
            throw new ArgumentException("Enter an event title.");
        if (calendarEvent.EndsAt <= calendarEvent.StartsAt)
            throw new ArgumentException("The event must end after it starts.");

        var account = await database.GetAccountAsync(accountId, cancellationToken) ??
                      throw new InvalidOperationException($"Account {accountId} was not found.");
        var credential = await secretStore.GetAsync(accountId, "caldav") ??
                         await secretStore.GetAsync(
                             accountId,
                             account.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase)
                                 ? "pop3"
                                 : "imap") ??
                         throw new InvalidOperationException(
                             "The CalDAV password is missing from the system keyring.");

        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(35) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{credential.Username}:{credential.Secret}")));

        var discovery = await PropFindAsync(
            client,
            ResolveInitialEndpoint(account),
            DiscoveryBody,
            "0",
            cancellationToken);
        var homeHref = FindHref(discovery.Document, CalDav + "calendar-home-set");
        if (homeHref is null)
        {
            var principalHref = FindHref(discovery.Document, Dav + "current-user-principal");
            if (principalHref is not null)
            {
                discovery = await PropFindAsync(
                    client,
                    ResolveUri(discovery.FinalUri, principalHref),
                    DiscoveryBody,
                    "0",
                    cancellationToken);
                homeHref = FindHref(discovery.Document, CalDav + "calendar-home-set");
            }
        }

        var homeUri = homeHref is null
            ? discovery.FinalUri
            : ResolveUri(discovery.FinalUri, homeHref);
        var calendarResponse = await PropFindAsync(
            client,
            homeUri,
            CalendarListBody,
            "1",
            cancellationToken);
        var calendars = ParseCalendars(
            calendarResponse.Document,
            calendarResponse.FinalUri);
        var targetCalendar = calendars.FirstOrDefault()?.Uri ??
                             EnsureTrailingSlash(homeUri);
        var uid = string.IsNullOrWhiteSpace(calendarEvent.SourceUid)
            ? $"{Guid.NewGuid():N}@llamamail"
            : calendarEvent.SourceUid;
        var eventUri = new Uri(
            EnsureTrailingSlash(targetCalendar),
            $"{Uri.EscapeDataString(uid)}.ics");
        var icalendar = CreateICalendar(uid, calendarEvent);
        var scope = $"PUT {eventUri}";
        logs.WritePayload("CALDAV", "trace", scope, "CLIENT ICS", icalendar);
        using var request = new HttpRequestMessage(HttpMethod.Put, eventUri)
        {
            Content = new StringContent(
                icalendar,
                Encoding.UTF8,
                "text/calendar")
        };
        request.Headers.TryAddWithoutValidation("If-None-Match", "*");
        using var response = await client.SendAsync(request, cancellationToken);
        logs.Write(
            "CALDAV",
            "trace",
            scope,
            $"SERVER HTTP/{response.Version} {(int)response.StatusCode} {response.ReasonPhrase}");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"CalDAV event creation failed with {(int)response.StatusCode} {response.ReasonPhrase}.");
    }

    private async Task MutateEventCoreAsync(
        long accountId,
        CalendarEvent existingEvent,
        NewCalendarEventRequest? replacement,
        bool delete,
        CancellationToken cancellationToken)
    {
        if (!delete)
        {
            if (replacement is null || string.IsNullOrWhiteSpace(replacement.Summary))
                throw new ArgumentException("Enter an event title.");
            if (replacement.EndsAt <= replacement.StartsAt)
                throw new ArgumentException("The event must end after it starts.");
        }

        var account = await database.GetAccountAsync(accountId, cancellationToken) ??
                      throw new InvalidOperationException($"Account {accountId} was not found.");
        var credential = await secretStore.GetAsync(accountId, "caldav") ??
                         await secretStore.GetAsync(
                             accountId,
                             account.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase)
                                 ? "pop3"
                                 : "imap") ??
                         throw new InvalidOperationException(
                             "The CalDAV password is missing from the system keyring.");

        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(35) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{credential.Username}:{credential.Secret}")));

        var calendars = await DiscoverCalendarsAsync(client, account, cancellationToken);
        var targetCalendar = calendars.FirstOrDefault(calendar =>
                                 calendar.DisplayName.Equals(
                                     existingEvent.CalendarName,
                                     StringComparison.OrdinalIgnoreCase)) ??
                             calendars.FirstOrDefault() ??
                             throw new InvalidOperationException(
                                 "No writable CalDAV calendar was discovered.");
        var eventUri = await FindEventUriAsync(
                           client,
                           targetCalendar,
                           existingEvent,
                           cancellationToken) ??
                       new Uri(
                           EnsureTrailingSlash(targetCalendar.Uri),
                           $"{Uri.EscapeDataString(existingEvent.SourceUid)}.ics");

        using var request = new HttpRequestMessage(
            delete ? HttpMethod.Delete : HttpMethod.Put,
            eventUri);
        if (!delete)
        {
            var icalendar = CreateICalendar(existingEvent.SourceUid, replacement!);
            logs.WritePayload(
                "CALDAV",
                "trace",
                $"PUT {eventUri}",
                "CLIENT ICS",
                icalendar);
            request.Content = new StringContent(
                icalendar,
                Encoding.UTF8,
                "text/calendar");
        }

        using var response = await client.SendAsync(request, cancellationToken);
        logs.Write(
            "CALDAV",
            "trace",
            $"{request.Method} {eventUri}",
            $"SERVER HTTP/{response.Version} {(int)response.StatusCode} {response.ReasonPhrase}");
        if (!response.IsSuccessStatusCode &&
            !(delete && response.StatusCode == HttpStatusCode.NotFound))
        {
            throw new HttpRequestException(
                $"CalDAV event {(delete ? "deletion" : "update")} failed with " +
                $"{(int)response.StatusCode} {response.ReasonPhrase}.");
        }
    }

    private async Task<IReadOnlyList<RemoteCalendar>> DiscoverCalendarsAsync(
        HttpClient client,
        MailAccount account,
        CancellationToken cancellationToken)
    {
        var discovery = await PropFindAsync(
            client,
            ResolveInitialEndpoint(account),
            DiscoveryBody,
            "0",
            cancellationToken);
        var homeHref = FindHref(discovery.Document, CalDav + "calendar-home-set");
        if (homeHref is null)
        {
            var principalHref = FindHref(discovery.Document, Dav + "current-user-principal");
            if (principalHref is not null)
            {
                discovery = await PropFindAsync(
                    client,
                    ResolveUri(discovery.FinalUri, principalHref),
                    DiscoveryBody,
                    "0",
                    cancellationToken);
                homeHref = FindHref(discovery.Document, CalDav + "calendar-home-set");
            }
        }

        var homeUri = homeHref is null
            ? discovery.FinalUri
            : ResolveUri(discovery.FinalUri, homeHref);
        var response = await PropFindAsync(
            client,
            homeUri,
            CalendarListBody,
            "1",
            cancellationToken);
        var calendars = ParseCalendars(response.Document, response.FinalUri);
        if (calendars.Count == 0 &&
            response.Document.Descendants(CalDav + "calendar").Any())
        {
            calendars.Add(new RemoteCalendar(response.FinalUri, "Calendar"));
        }
        return calendars;
    }

    private async Task<Uri?> FindEventUriAsync(
        HttpClient client,
        RemoteCalendar calendar,
        CalendarEvent calendarEvent,
        CancellationToken cancellationToken)
    {
        var query = CreateCalendarQuery(
            calendarEvent.StartsAt.AddDays(-2),
            calendarEvent.EndsAt.AddDays(2));
        var response = await ReportAsync(
            client,
            calendar.Uri,
            query,
            "1",
            cancellationToken);
        foreach (var item in response.Document.Descendants(Dav + "response"))
        {
            var calendarData = item.Descendants(CalDav + "calendar-data")
                .FirstOrDefault()?.Value;
            if (string.IsNullOrWhiteSpace(calendarData))
                continue;
            var matches = ParseICalendar(
                calendarData,
                calendar.DisplayName,
                string.Empty,
                null).Any(candidate =>
                candidate.SourceUid.Equals(
                    calendarEvent.SourceUid,
                    StringComparison.OrdinalIgnoreCase));
            var href = item.Element(Dav + "href")?.Value.Trim();
            if (matches && !string.IsNullOrWhiteSpace(href))
                return ResolveUri(response.FinalUri, href);
        }
        return null;
    }

    private async Task<CalendarSyncResult> SyncAccountCoreAsync(
        long accountId,
        CancellationToken cancellationToken)
    {
        var account = await database.GetAccountAsync(accountId, cancellationToken) ??
                      throw new InvalidOperationException($"Account {accountId} was not found.");
        if (!account.SyncCalendar)
            return new CalendarSyncResult(accountId, 0, 0);

        var credential = await secretStore.GetAsync(accountId, "caldav") ??
                         await secretStore.GetAsync(
                             accountId,
                             account.IncomingProtocol.Equals("pop3", StringComparison.OrdinalIgnoreCase)
                                 ? "pop3"
                                 : "imap") ??
                         throw new InvalidOperationException(
                             "The CalDAV password is missing from the system keyring.");
        var endpoint = ResolveInitialEndpoint(account);
        if (string.IsNullOrWhiteSpace(account.CalDavUrl))
        {
            var discovered = await davDiscovery.DiscoverAsync(
                account.Email,
                credential.Username,
                credential.Secret,
                account.ImapHost,
                cancellationToken);
            if (DavUri.TryCreateHttp(discovered.CalDavUrl, out var discoveredEndpoint))
                endpoint = discoveredEndpoint;
        }

        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(35) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{credential.Username}:{credential.Secret}")));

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
            !string.IsNullOrWhiteSpace(account.CalDavUrl) &&
            exception.StatusCode is
                HttpStatusCode.Unauthorized or
                HttpStatusCode.Forbidden or
                HttpStatusCode.NotFound)
        {
            logs.Write(
                "CALDAV",
                "warning",
                $"DISCOVER account:{accountId}",
                $"Stored CalDAV endpoint '{endpoint}' returned " +
                $"{(int)exception.StatusCode.Value}. Rediscovering it.");
            var rediscovered = await davDiscovery.DiscoverAsync(
                account.Email,
                credential.Username,
                credential.Secret,
                account.ImapHost,
                cancellationToken);
            if (!DavUri.TryCreateHttp(
                    rediscovered.CalDavUrl,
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
        var homeHref = FindHref(discovery.Document, CalDav + "calendar-home-set");
        if (homeHref is null)
        {
            var principalHref = FindHref(discovery.Document, Dav + "current-user-principal");
            if (principalHref is not null)
            {
                var principal = await PropFindAsync(
                    client,
                    ResolveUri(discovery.FinalUri, principalHref),
                    DiscoveryBody,
                    "0",
                    cancellationToken);
                homeHref = FindHref(principal.Document, CalDav + "calendar-home-set");
                discovery = principal;
            }
        }

        var homeUri = homeHref is null
            ? discovery.FinalUri
            : ResolveUri(discovery.FinalUri, homeHref);
        var calendarResponse = await PropFindAsync(
            client,
            homeUri,
            CalendarListBody,
            "1",
            cancellationToken);
        var calendars = ParseCalendars(
            calendarResponse.Document,
            calendarResponse.FinalUri);
        if (calendars.Count == 0 &&
            calendarResponse.Document.Descendants(CalDav + "calendar").Any())
        {
            calendars.Add(new RemoteCalendar(
                calendarResponse.FinalUri,
                "Calendar"));
        }

        var events = new List<RemoteCalendarEvent>();
        var rangeStart = DateTimeOffset.UtcNow.AddYears(-1);
        var rangeEnd = DateTimeOffset.UtcNow.AddYears(2);
        var query = CreateCalendarQuery(rangeStart, rangeEnd);
        foreach (var calendar in calendars)
        {
            var result = await ReportAsync(
                client,
                calendar.Uri,
                query,
                "1",
                cancellationToken);
            events.AddRange(ParseEvents(
                result.Document,
                calendar.DisplayName));
        }

        var deduplicated = events
            .GroupBy(
                calendarEvent =>
                    $"{calendarEvent.CalendarName}\n{calendarEvent.SourceUid}",
                StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        await database.ReplaceCalDavEventsAsync(
            accountId,
            deduplicated,
            cancellationToken);
        await database.SetCalDavUrlAsync(
            accountId,
            homeUri.ToString(),
            cancellationToken);
        return new CalendarSyncResult(
            accountId,
            calendars.Count,
            deduplicated.Count);
    }

    private static Uri ResolveInitialEndpoint(MailAccount account)
    {
        if (DavUri.TryCreateHttp(account.CalDavUrl, out var configured))
            return configured;
        var domain = account.Email.Split('@').LastOrDefault();
        if (string.IsNullOrWhiteSpace(domain))
            throw new InvalidOperationException(
                "Cannot discover CalDAV without a valid email domain.");
        return new Uri($"https://{domain}/.well-known/caldav");
    }

    private Task<DavResponse> PropFindAsync(
        HttpClient client,
        Uri uri,
        string body,
        string depth,
        CancellationToken cancellationToken) =>
        SendDavAsync(
            client,
            new HttpMethod("PROPFIND"),
            uri,
            body,
            depth,
            cancellationToken);

    private Task<DavResponse> ReportAsync(
        HttpClient client,
        Uri uri,
        string body,
        string depth,
        CancellationToken cancellationToken) =>
        SendDavAsync(
            client,
            new HttpMethod("REPORT"),
            uri,
            body,
            depth,
            cancellationToken);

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
            logs.Write("CALDAV", "trace", scope, $"CLIENT Depth: {depth}");
            logs.WritePayload("CALDAV", "trace", scope, "CLIENT XML", body);
            using var request = new HttpRequestMessage(method, current)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/xml")
            };
            request.Headers.TryAddWithoutValidation("Depth", depth);
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            logs.Write(
                "CALDAV",
                "trace",
                scope,
                $"SERVER HTTP/{response.Version} {(int)response.StatusCode} " +
                $"{response.ReasonPhrase}");
            if (response.StatusCode is HttpStatusCode.MovedPermanently or
                HttpStatusCode.Redirect or
                HttpStatusCode.TemporaryRedirect or
                HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is null)
                    throw new HttpRequestException(
                        $"CalDAV endpoint {current} redirected without a location.");
                current = ResolveUri(current, response.Headers.Location.ToString());
                continue;
            }

            var xml = await response.Content.ReadAsStringAsync(cancellationToken);
            logs.WritePayload("CALDAV", "trace", scope, "SERVER XML", xml);
            if (!response.IsSuccessStatusCode &&
                response.StatusCode != (HttpStatusCode)207)
            {
                throw new HttpRequestException(
                    $"CalDAV request to {current} failed with " +
                    $"{(int)response.StatusCode} {response.ReasonPhrase}.",
                    null,
                    response.StatusCode);
            }
            return new DavResponse(current, XDocument.Parse(xml));
        }
        throw new HttpRequestException("CalDAV discovery exceeded the redirect limit.");
    }

    private static string? FindHref(XDocument document, XName propertyName) =>
        document.Descendants(propertyName)
            .Elements(Dav + "href")
            .Select(element => element.Value.Trim())
            .FirstOrDefault(value => value.Length > 0);

    private static List<RemoteCalendar> ParseCalendars(
        XDocument document,
        Uri baseUri) =>
        document.Descendants(Dav + "response")
            .Where(response => response
                .Descendants(Dav + "resourcetype")
                .Elements(CalDav + "calendar")
                .Any())
            .Select(response =>
            {
                var href = response.Element(Dav + "href")?.Value.Trim();
                if (string.IsNullOrWhiteSpace(href))
                    return null;
                var name = response.Descendants(Dav + "displayname")
                    .FirstOrDefault()?.Value.Trim();
                return new RemoteCalendar(
                    ResolveUri(baseUri, href),
                    string.IsNullOrWhiteSpace(name) ? "Calendar" : name);
            })
            .OfType<RemoteCalendar>()
            .DistinctBy(calendar => calendar.Uri)
            .ToList();

    private static IEnumerable<RemoteCalendarEvent> ParseEvents(
        XDocument document,
        string calendarName)
    {
        foreach (var response in document.Descendants(Dav + "response"))
        {
            var fallbackUid =
                response.Element(Dav + "href")?.Value.Trim() ??
                Guid.NewGuid().ToString("N");
            var etag = response.Descendants(Dav + "getetag")
                .FirstOrDefault()?.Value.Trim();
            var calendarData = response.Descendants(CalDav + "calendar-data")
                .FirstOrDefault()?.Value;
            if (string.IsNullOrWhiteSpace(calendarData))
                continue;
            foreach (var calendarEvent in ParseICalendar(
                         calendarData,
                         calendarName,
                         fallbackUid,
                         etag))
            {
                yield return calendarEvent;
            }
        }
    }

    internal static IReadOnlyList<RemoteCalendarEvent> ParseICalendar(
        string calendarData,
        string calendarName,
        string fallbackUid,
        string? etag)
    {
        var unfolded = FoldedLineRegex().Replace(
            calendarData.Replace("\r\n", "\n", StringComparison.Ordinal),
            "");
        var events = new List<RemoteCalendarEvent>();
        foreach (Match match in EventRegex().Matches(unfolded))
        {
            var lines = match.Groups[1].Value
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var properties = lines
                .Select(line =>
                {
                    var colon = line.IndexOf(':');
                    return colon <= 0
                        ? default
                        : new IcalProperty(
                            line[..colon],
                            Unescape(line[(colon + 1)..]));
                })
                .Where(property => property is not null)
                .Cast<IcalProperty>()
                .ToList();
            var startProperty = properties.FirstOrDefault(
                property => property.Name.Equals("DTSTART", StringComparison.OrdinalIgnoreCase));
            if (startProperty is null ||
                !TryParseDate(startProperty, out var startsAt, out var allDay))
                continue;
            var endProperty = properties.FirstOrDefault(
                property => property.Name.Equals("DTEND", StringComparison.OrdinalIgnoreCase));
            var endsAt = endProperty is not null &&
                         TryParseDate(endProperty, out var parsedEnd, out _)
                ? parsedEnd
                : startsAt.Add(allDay ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1));
            if (endsAt <= startsAt)
                endsAt = startsAt.Add(allDay ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1));

            string? Value(string name) => properties.FirstOrDefault(
                property => property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;
            events.Add(new RemoteCalendarEvent(
                calendarName,
                Value("UID") ?? fallbackUid,
                Value("SUMMARY") ?? "(Untitled event)",
                Value("DESCRIPTION"),
                Value("LOCATION"),
                startsAt,
                endsAt,
                allDay,
                etag));
        }
        return events;
    }

    private static bool TryParseDate(
        IcalProperty property,
        out DateTimeOffset value,
        out bool isAllDay)
    {
        var text = property.Value.Trim();
        isAllDay =
            property.RawName.Contains("VALUE=DATE", StringComparison.OrdinalIgnoreCase) ||
            text.Length == 8;
        if (isAllDay &&
            DateTime.TryParseExact(
                text,
                "yyyyMMdd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date))
        {
            value = new DateTimeOffset(
                date,
                TimeZoneInfo.Local.GetUtcOffset(date));
            return true;
        }
        if (DateTimeOffset.TryParseExact(
                text,
                ["yyyyMMdd'T'HHmmss'Z'", "yyyyMMdd'T'HHmm'Z'"],
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out value))
            return true;
        if (DateTime.TryParseExact(
                text,
                ["yyyyMMdd'T'HHmmss", "yyyyMMdd'T'HHmm"],
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var local))
        {
            value = new DateTimeOffset(
                local,
                TimeZoneInfo.Local.GetUtcOffset(local));
            return true;
        }
        return DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal,
            out value);
    }

    private static string Unescape(string value) =>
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

    private static string CreateICalendar(
        string uid,
        NewCalendarEventRequest calendarEvent)
    {
        static string Escape(string value) =>
            value.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\r\n", "\\n", StringComparison.Ordinal)
                .Replace("\n", "\\n", StringComparison.Ordinal)
                .Replace(",", "\\,", StringComparison.Ordinal)
                .Replace(";", "\\;", StringComparison.Ordinal);
        static string DateTimeValue(DateTimeOffset value) =>
            value.UtcDateTime.ToString(
                "yyyyMMdd'T'HHmmss'Z'",
                CultureInfo.InvariantCulture);
        static string DateValue(DateTimeOffset value) =>
            value.LocalDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        var start = calendarEvent.IsAllDay
            ? $"DTSTART;VALUE=DATE:{DateValue(calendarEvent.StartsAt)}"
            : $"DTSTART:{DateTimeValue(calendarEvent.StartsAt)}";
        var end = calendarEvent.IsAllDay
            ? $"DTEND;VALUE=DATE:{DateValue(calendarEvent.EndsAt)}"
            : $"DTEND:{DateTimeValue(calendarEvent.EndsAt)}";
        var lines = new List<string>
        {
            "BEGIN:VCALENDAR",
            "VERSION:2.0",
            "PRODID:-//LlamaMail//Calendar//EN",
            "CALSCALE:GREGORIAN",
            "BEGIN:VEVENT",
            $"UID:{uid}",
            $"DTSTAMP:{DateTimeValue(DateTimeOffset.UtcNow)}",
            start,
            end,
            $"SUMMARY:{Escape(calendarEvent.Summary.Trim())}"
        };
        if (!string.IsNullOrWhiteSpace(calendarEvent.Location))
            lines.Add($"LOCATION:{Escape(calendarEvent.Location.Trim())}");
        if (!string.IsNullOrWhiteSpace(calendarEvent.Description))
            lines.Add($"DESCRIPTION:{Escape(calendarEvent.Description.Trim())}");
        lines.Add("END:VEVENT");
        lines.Add("END:VCALENDAR");
        return string.Join("\r\n", lines) + "\r\n";
    }

    private static string CreateCalendarQuery(
        DateTimeOffset start,
        DateTimeOffset end) =>
        $$"""
        <?xml version="1.0" encoding="utf-8" ?>
        <cal:calendar-query xmlns:d="DAV:" xmlns:cal="urn:ietf:params:xml:ns:caldav">
          <d:prop>
            <d:getetag />
            <cal:calendar-data />
          </d:prop>
          <cal:filter>
            <cal:comp-filter name="VCALENDAR">
              <cal:comp-filter name="VEVENT">
                <cal:time-range start="{{start.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}}"
                                end="{{end.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}}" />
              </cal:comp-filter>
            </cal:comp-filter>
          </cal:filter>
        </cal:calendar-query>
        """;

    private sealed record DavResponse(Uri FinalUri, XDocument Document);
    private sealed record RemoteCalendar(Uri Uri, string DisplayName);
    private sealed record IcalProperty(string RawName, string Value)
    {
        public string Name => RawName.Split(';')[0].Trim();
    }

    private const string DiscoveryBody =
        """
        <?xml version="1.0" encoding="utf-8" ?>
        <d:propfind xmlns:d="DAV:" xmlns:cal="urn:ietf:params:xml:ns:caldav">
          <d:prop>
            <d:current-user-principal />
            <cal:calendar-home-set />
          </d:prop>
        </d:propfind>
        """;

    private const string CalendarListBody =
        """
        <?xml version="1.0" encoding="utf-8" ?>
        <d:propfind xmlns:d="DAV:" xmlns:cal="urn:ietf:params:xml:ns:caldav">
          <d:prop>
            <d:displayname />
            <d:resourcetype />
            <d:getetag />
          </d:prop>
        </d:propfind>
        """;

    [GeneratedRegex(@"\n[ \t]")]
    private static partial Regex FoldedLineRegex();

    [GeneratedRegex(
        @"BEGIN:VEVENT\s*\n(.*?)\nEND:VEVENT",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex EventRegex();
}
