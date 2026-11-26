using System;
using System.Text.RegularExpressions;

namespace Screen_Painter.Services.Logging;

/// <summary>
/// Strips URL credentials (<c>user:pass@</c>) and query strings (signed links like <c>?X-Amz-Signature=</c>)
/// because logs are plain files shown in the viewer. FileLogger runs <see cref="Text"/> on every line,
/// so call sites that forget <see cref="Url"/> are still covered.
/// </summary>
public static class LogRedactor
{
    public const string Redacted = "<redacted>";

    // Scheme plus user-info up to '@': "https://user:pass@host/x" captures "https://" and drops "user:pass".
    private static readonly Regex UserInfoPattern = new(
        @"(?<scheme>[a-z][a-z0-9+.\-]*://)[^/\s@]*@",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // URL head up to '?' or '#', then the query/fragment up to whitespace, quote or angle bracket:
    // "https://h/p?sig=abc" keeps "https://h/p" and drops "?sig=abc".
    private static readonly Regex QueryPattern = new(
        @"(?<head>[a-z][a-z0-9+.\-]*://[^\s""'<>?#]+)[?#][^\s""'<>]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string Text(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return value ?? string.Empty;

        var withoutUserInfo = UserInfoPattern.Replace(value, "${scheme}" + Redacted + "@");
        return QueryPattern.Replace(withoutUserInfo, "${head}?" + Redacted);
    }

    /// <summary>
    /// Reduces a URL to scheme, host, port and path, marking any dropped query/fragment.
    /// Values that don't parse as an absolute URL with a host fall back to <see cref="Text"/>.
    /// </summary>
    public static string Url(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            return Text(raw);

        bool hadQuery = !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment);

        // Not Uri.Authority: building from host/port keeps user-info out.
        string authority = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        string path = uri.AbsolutePath;

        string safe = $"{uri.Scheme}://{authority}{path}";
        return hadQuery ? safe + "?" + Redacted : safe;
    }
}
