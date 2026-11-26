using System;

namespace Screen_Painter.Services.Storage;

/// <summary>
/// Decides which URLs a WebDAV account may send its Basic credentials to, and how a PROPFIND
/// <c>href</c> becomes a request URL.
///
/// <para>
/// The account's own origin — never the URL currently being fetched — is what every request is
/// measured against. The previous check compared a URL with itself and so always agreed: an
/// absolute <c>http://elsewhere/…</c> href returned by a listing was fetched with the account's
/// username and password attached.
/// </para>
///
/// <para>
/// An <c>href</c> that leaves the account's origin is dropped rather than fetched without
/// credentials: it cannot be part of this account's pictures, and a broken download is worse than
/// a missing one. Scheme and port are part of the match, so an <c>https</c> account cannot be
/// downgraded to <c>http</c>.
/// </para>
///
/// <para>
/// Pure BCL only — no MAUI, Android or I/O dependency — so it compile-links into the unit-test
/// assembly and is exercised directly.
/// </para>
/// </summary>
public static class WebDavHrefPolicy
{
    /// <summary>
    /// The <c>scheme://host:port</c> an account is anchored to, or <c>null</c> when the configured
    /// URL is not an absolute http(s) URL.
    /// </summary>
    public static Uri? GetOrigin(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsHttpUri(uri))
            return null;

        return new Uri(uri.GetLeftPart(UriPartial.Authority), UriKind.Absolute);
    }

    /// <summary>
    /// True only when <paramref name="candidateUrl"/> is an absolute http(s) URL on exactly the
    /// account's scheme, host and port. A missing or unknown origin matches nothing, so callers
    /// that cannot establish the account's origin send no credentials at all.
    /// </summary>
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

    /// <summary>
    /// Resolves one PROPFIND <c>href</c> against the directory that was requested, returning
    /// <c>null</c> for anything that is malformed, not http(s), or outside the account's origin.
    /// </summary>
    /// <param name="accountOrigin">The account's anchor, from <see cref="GetOrigin"/>.</param>
    /// <param name="requestBaseUrl">The URL the listing came back from (a directory).</param>
    /// <param name="href">The raw href from the response document.</param>
    public static Uri? Resolve(Uri? accountOrigin, string? requestBaseUrl, string? href)
    {
        if (accountOrigin is null || string.IsNullOrWhiteSpace(href))
            return null;

        if (!Uri.TryCreate(requestBaseUrl, UriKind.Absolute, out var pageUri) || !IsHttpUri(pageUri))
            return null;

        // Hrefs are relative to a directory. Without the trailing slash the last segment of the
        // request URL is treated as a file name and the href resolves one level too high.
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
    /// True for the status codes a WebDAV client must follow itself: automatic redirect following
    /// would drop the Basic auth header, so both the PROPFIND and download loops handle these
    /// explicitly. Kept here so the two loops cannot disagree about which codes count.
    /// </summary>
    public static bool IsRedirectStatus(int statusCode)
        => statusCode is 301 or 302 or 303 or 307 or 308;

    /// <summary>
    /// Resolves a redirect <c>Location</c> against the URL that produced it. A malformed location
    /// throws, exactly as the direct <see cref="Uri"/> construction it replaces did.
    /// </summary>
    public static string ResolveRedirect(string currentUrl, Uri location)
        => new Uri(new Uri(currentUrl), location).ToString();

    private static bool IsHttpUri(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp;
}
