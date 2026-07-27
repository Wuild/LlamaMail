namespace LlamaMail.Services;

/// <summary>
/// Keeps DAV endpoints on HTTP(S). On Unix, a leading-slash DAV href can be
/// interpreted as an absolute file URI, while it is normally intended to be
/// resolved against the DAV server.
/// </summary>
internal static class DavUri
{
    public static bool TryCreateHttp(string? value, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(
                value.Trim(),
                new UriCreationOptions
                {
                    DangerousDisablePathAndQueryCanonicalization = true
                },
                out var candidate) ||
            !IsHttp(candidate) ||
            string.IsNullOrWhiteSpace(candidate.Host))
            return false;

        uri = candidate;
        return true;
    }

    public static Uri EnsureHttp(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || !IsHttp(uri) ||
            string.IsNullOrWhiteSpace(uri.Host))
            throw new UriFormatException(
                $"DAV endpoint must be an absolute HTTP or HTTPS URL: '{uri}'.");
        return uri;
    }

    public static Uri CreateHttp(string value) =>
        TryCreateHttp(value, out var uri)
            ? uri
            : throw new UriFormatException(
                $"DAV endpoint must be an absolute HTTP or HTTPS URL: '{value}'.");

    public static Uri Resolve(Uri baseUri, string href)
    {
        EnsureHttp(baseUri);
        if (TryCreateHttp(href, out var absolute))
            return absolute;
        if (string.IsNullOrWhiteSpace(href))
            return baseUri;

        // A DAV response commonly returns "/principals/..." or
        // "/calendars/...". Never let Unix turn that into file:///....
        if (Uri.TryCreate(href.Trim(), UriKind.Absolute, out var nonHttp) &&
            nonHttp.IsAbsoluteUri &&
            !nonHttp.Scheme.Equals(Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
            throw new UriFormatException(
                $"DAV resource URL must use HTTP or HTTPS: '{href}'.");

        return EnsureHttp(new Uri(baseUri, href.Trim()));
    }

    private static bool IsHttp(Uri uri) =>
        uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
        uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
}
