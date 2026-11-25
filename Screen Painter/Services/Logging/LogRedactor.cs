using System;
using System.Text.RegularExpressions;

namespace Screen_Painter.Services.Logging;

/// <summary>
/// Removes credentials and signed-query material from URLs before they reach a log.
///
/// <para>
/// WebDAV and cloud URLs can carry credentials in their user-info part
/// (<c>https://user:pass@host/path</c>) and signed links carry their authorisation in the query
/// string (<c>?X-Amz-Signature=…</c>). The log viewer shows these files to the user and the log is
/// a plain file on disk, so both have to be stripped at the point of writing.
/// </para>
///
/// <para>
/// <see cref="Text"/> is applied to every formatted log line, which makes the redaction total: a
/// call site that forgets to use <see cref="Url"/> is still covered. <see cref="Url"/> is for the
/// structured sites that want a clean value rather than a message.
/// </para>
///
/// <para>Pure BCL, so it compile-links into the unit-test assembly.</para>
/// </summary>
public static class LogRedactor
{
    public const string Redacted = "<redacted>";

    /// <summary>Credentials in the user-info section: <c>scheme://user:pass@host</c>.</summary>
    private static readonly Regex UserInfoPattern = new(
        @"(?<scheme>[a-z][a-z0-9+.\-]*://)[^/\s@]*@",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>A query string or fragment following a URL, up to whitespace or a closing quote.</summary>
    private static readonly Regex QueryPattern = new(
        @"(?<head>[a-z][a-z0-9+.\-]*://[^\s""'<>?#]+)[?#][^\s""'<>]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Redacts any credential-looking part of a free-text log line. Safe for prose that contains no
    /// URL at all (it is returned unchanged).
    /// </summary>
    public static string Text(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return value ?? string.Empty;

        var withoutUserInfo = UserInfoPattern.Replace(value, "${scheme}" + Redacted + "@");
        return QueryPattern.Replace(withoutUserInfo, "${head}?" + Redacted);
    }

    /// <summary>
    /// A single URL reduced to what is safe to log: scheme, host, port and path. User-info is
    /// dropped entirely and any query or fragment is replaced by a marker. Values that do not parse
    /// as an absolute http(s)/ftp URL are passed through <see cref="Text"/> instead.
    /// </summary>
    public static string Url(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            return Text(raw);

        bool hadQuery = !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment);

        // Uri.Authority includes user-info; Building from scheme/host/port keeps it out.
        string authority = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        string path = uri.AbsolutePath;

        string safe = $"{uri.Scheme}://{authority}{path}";
        return hadQuery ? safe + "?" + Redacted : safe;
    }
}
