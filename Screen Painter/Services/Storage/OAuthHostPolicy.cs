using System;

namespace Screen_Painter.Services.Storage;

/// <summary>
/// Decides which URLs may receive the OAuth token. Anchored to the account's configured origin, never
/// the listing, so a listing pointing elsewhere can't leak the token; plain http only for loopback.
/// </summary>
public static class OAuthHostPolicy
{
    /// <summary>Returns the account's <c>scheme://host:port</c>, or null when the configured URL is unusable or insecure.</summary>
    public static Uri? GetAllowedOrigin(string? apiBaseUrl)
    {
        if (!Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var uri))
            return null;

        if (!IsAcceptableScheme(uri))
            return null;

        return new Uri(uri.GetLeftPart(UriPartial.Authority), UriKind.Absolute);
    }

    /// <summary>Requires an exact scheme/host/port match; a null origin fails closed so the token is never sent unverified.</summary>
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
