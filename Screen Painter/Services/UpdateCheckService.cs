using System;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui.Storage;
using Screen_Painter.Models;

namespace Screen_Painter.Services;

public interface IUpdateCheckService
{
    Task<UpdateCheckResult> CheckForUpdateAsync(bool bypassCooldown = false);
}

public class UpdateCheckService : IUpdateCheckService
{
    private const string RepoOwner = "yukiaddiction";
    private const string RepoName = "Screen-Painter";
    private const string LastAutoCheckPrefKey = "LastAutoUpdateCheckUtc";
    private static readonly string ApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    private readonly HttpClient _httpClient;
    private DateTime _lastManualCheckUtc = DateTime.MinValue;

    public UpdateCheckService()
    {
        _httpClient = new HttpClient();
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"{RepoOwner}/{RepoName} App Update Checker (net9.0-maui)");
        _httpClient.Timeout = TimeSpan.FromSeconds(15);
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(bool bypassCooldown = false)
    {
        var now = DateTime.UtcNow;

        var lastAutoTicks = Preferences.Default.Get(LastAutoCheckPrefKey, 0L);
        var lastAutoCheckUtc = lastAutoTicks > 0 ? new DateTime(lastAutoTicks, DateTimeKind.Utc) : DateTime.MinValue;

        if (!UpdateCheckPolicy.ShouldCheck(bypassCooldown, now, lastAutoCheckUtc, _lastManualCheckUtc))
            return new UpdateCheckResult { UpdateAvailable = false };

        if (UpdateCheckPolicy.ShouldStampAutoCheck(bypassCooldown))
            Preferences.Default.Set(LastAutoCheckPrefKey, now.Ticks);
        else
            _lastManualCheckUtc = now;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var response = await _httpClient.GetAsync(ApiUrl, cts.Token);

            if (!response.IsSuccessStatusCode)
                return new UpdateCheckResult { ErrorMessage = $"Server returned {response.StatusCode}" };

            var json = await response.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var latestTag = root.GetProperty("tag_name").GetString() ?? string.Empty;
            var releaseUrl = root.GetProperty("html_url").GetString() ?? string.Empty;
            var body = root.GetProperty("body").GetString() ?? string.Empty;

            var latestVersion = ExtractNumericVersion(latestTag);
            var currentVersion = ExtractNumericVersion(Microsoft.Maui.ApplicationModel.AppInfo.Current.VersionString);

            // /releases/latest already excludes drafts and pre-releases.

            bool updateAvailable = false;

            if (latestVersion == null || currentVersion == null)
            {
                // Unparseable local version (dev/sideloaded build) or malformed tag: never prompt.
                updateAvailable = false;
            }
            else
            {
                // Strictly greater, so a dev build ahead of the latest release isn't prompted.
                updateAvailable = latestVersion > currentVersion;
            }

            return new UpdateCheckResult
            {
                UpdateAvailable = updateAvailable,
                LatestVersion = latestVersion?.ToString() ?? latestTag,
                ReleaseUrl = releaseUrl,
                ReleaseNotes = TruncateReleaseNotes(body)
            };
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult { ErrorMessage = ex.Message };
        }
    }

    /// <summary>
    /// Pulls the numeric version out of a tag, ignoring "v" prefixes and "-beta"/"+build" suffixes.
    /// Null when unparseable, so odd dev/sideloaded versions never produce a false update prompt.
    /// </summary>
    private static Version? ExtractNumericVersion(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        // First run of 2-4 dot-separated numbers: "v1.2.3" -> "1.2.3", "1.1.6-beta.2" -> "1.1.6", "1.1.6.10" -> "1.1.6.10".
        var match = Regex.Match(raw, @"(\d+(?:\.\d+){1,3})");
        if (!match.Success)
            return null;

        return Version.TryParse(match.Groups[1].Value, out var parsed) ? parsed : null;
    }

    private static string TruncateReleaseNotes(string body)
    {
        if (string.IsNullOrEmpty(body))
            return string.Empty;

        const int maxLength = 500;
        if (body.Length <= maxLength)
            return body;

        var truncated = body[..maxLength];
        var lastNewline = truncated.LastIndexOf('\n');
        if (lastNewline >= maxLength - 100)
            truncated = truncated[..lastNewline];

        return truncated + "\n\n…";
    }
}
