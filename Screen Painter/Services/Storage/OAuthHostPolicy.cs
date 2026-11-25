using System;

namespace Screen_Painter.Services.Storage;

/// <summary>
/// Which hosts may receive an OAuth access token.
///
/// <para>
/// The token is the account's password equivalent, and the URLs it is attached to are chosen by
/// whatever the listing endpoint returns. The allowed set is therefore derived from the account's
/// own configured origin — not from the URL being fetched, and not from the listing — so a listing
/// that answers with <c>https://elsewhere/x.jpg</c> cannot turn a download into a credential hand-off.
/// </para>
///
/// <para>
/// A plain-http origin is accepted only for a loopback address, where a local test server has no
/// TLS to offer. Everything else must be https, so a token is never sent in the clear.
/// </para>
///
/// <para>
/// Pure BCL only, so it compile-links into the unit-test assembly and is exercised directly.
/// </para>
/// </summary>
public static class OAuthHostPolicy
{
    /// <summary>
    /// The <c>scheme://host:port</c> the account's API is anchored to, or <c>null</c> when the
    /// configured URL is unusable (not absolute, not http(s), or plain http on a non-loopback host).
    /// </summary>
    public static Uri? GetAllowedOrigin(string? apiBaseUrl)
    {
        if (!Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var uri))
            return null;

        if (!IsAcceptableScheme(uri))
            return null;

        return new Uri(uri.GetLeftPart(UriPartial.Authority), UriKind.Absolute);
    }

    /// <summary>
    /// True only when <paramref name="candidateUrl"/> is an absolute URL on exactly the allowed
    /// origin's scheme, host and port. A missing origin allows nothing: failing closed means the
    /// download is refused instead of the token being sent somewhere unverified.
    /// </summary>
    public static bool IsAllowed(Uri? allowedOrigin, string? candidateUrl)
    {
        if (allowedOrigin is null)
            return false;

        if (!Uri.TryCreate(candidateUrl, UriKind.Absolute, out var candidate) || !IsAcceptableScheme(candidate))
            return false;

        return string.Equals(candidate.Scheme, allowedOrigin.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.Host, allowedOrigin.Host, StringComparison.OrdinalIgnoreCase)
            && candidate.Port == allowedOrigin.Port;
    }

    private static bool IsAcceptableScheme(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps
           || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
}
