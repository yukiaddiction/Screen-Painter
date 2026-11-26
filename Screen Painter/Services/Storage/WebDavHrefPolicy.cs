using System;

namespace Screen_Painter.Services.Storage;

/// <summary>
/// Decides which URLs may receive the account's Basic credentials, always measured against the account's
/// own origin (not the URL being fetched). Off-origin hrefs are dropped, and scheme/port must match so https
/// can't be downgraded.
/// </summary>
public static class WebDavHrefPolicy
{
    public static Uri? GetOrigin(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsHttpUri(uri))
            return null;

        return new Uri(uri.GetLeftPart(UriPartial.Authority), UriKind.Absolute);
    }

    /// <summary>A null origin matches nothing, so callers that can't establish it send no credentials.</summary>
    public static bool IsSameOrigin(Uri? accountOrigin, string? candidateUrl)
    {
        if (accountOrigin is null)
            return false;

        if (!Uri.TryCreate(candidateUrl, UriKind.Absolute, out var candidate) || !IsHttpUri(candidate))
            return false;

        return string.Equals(candidate.Scheme, accountOrigin.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.Host, accountOrigin.Host, StringComparison.OrdinalIgnoreCase)
            && candidate.Port == accountOrigin.Port;
    }

    /// <summary>Resolves a PROPFIND href against the requested directory; null if malformed, non-http(s) or off-origin.</summary>
    public static Uri? Resolve(Uri? accountOrigin, string? requestBaseUrl, string? href)
    {
        if (accountOrigin is null || string.IsNullOrWhiteSpace(href))
            return null;

        if (!Uri.TryCreate(requestBaseUrl, UriKind.Absolute, out var pageUri) || !IsHttpUri(pageUri))
            return null;

        // Without a trailing slash the last segment is treated as a file and hrefs resolve one level too high.
        var baseUri = new Uri(pageUri.ToString().TrimEnd('/') + "/", UriKind.Absolute);

        Uri? resolved;
        try
        {
            if (!Uri.TryCreate(baseUri, href, out resolved))
                return null;
        }
        catch (UriFormatException)
        {
            return null;
        }

        if (resolved is null || !IsHttpUri(resolved))
            return null;

        return IsSameOrigin(accountOrigin, resolved.AbsoluteUri) ? resolved : null;
    }

    /// <summary>
    /// Redirects are followed manually because auto-follow drops the Basic auth header; shared so the
    /// PROPFIND and download loops agree on which codes count.
    /// </summary>
    public static bool IsRedirectStatus(int statusCode)
        => statusCode is 301 or 302 or 303 or 307 or 308;

    /// <summary>A malformed location throws, deliberately matching the direct <see cref="Uri"/> construction it replaced.</summary>
    public static string ResolveRedirect(string currentUrl, Uri location)
        => new Uri(new Uri(currentUrl), location).ToString();

    private static bool IsHttpUri(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp;
}
