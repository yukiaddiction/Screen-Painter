using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Maui.Authentication;
using Screen_Painter.Models;
using Screen_Painter.Services.Security;

namespace Screen_Painter.Services.Storage;

public class OAuthStorageProvider : IStorageProvider
{
    private readonly ISecureStorageService _secureStorage;
    private readonly ILogger<OAuthStorageProvider> _logger;

    /// <summary>
    /// Ceiling on one buffered download. The bytes are finally buffered in memory, so an endpoint
    /// that answers with a gigabyte must not be able to exhaust the device.
    /// </summary>
    private const long MaxDownloadBytes = 32L * 1024 * 1024;

    private static readonly HttpClient HttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(AppConstants.HttpRequestTimeoutSeconds)
    };

    public StorageType SupportedType => StorageType.OAuthCloud;

    public OAuthStorageProvider(ISecureStorageService secureStorage, ILoggerFactory? loggerFactory = null)
    {
        _secureStorage = secureStorage;
        _logger = loggerFactory?.CreateLogger<OAuthStorageProvider>() ?? NullLogger<OAuthStorageProvider>.Instance;
    }

    public async Task<string?> AuthenticateUserAsync(string authUrl, string callbackScheme)
    {
        try
        {
            // A state value binds the callback to this authorization attempt, so a callback the
            // app did not ask for cannot be replayed at it. Only a *different* state is rejected,
            // so authorization servers that do not echo the parameter keep working.
            var state = CreateState();
            var authorizeUrl = AppendState(new Uri(authUrl), state);

            var authResult = await WebAuthenticator.Default.AuthenticateAsync(authorizeUrl, new Uri($"{callbackScheme}://"));

            var returnedState = authResult?.Properties?.GetValueOrDefault("state");
            if (!string.IsNullOrEmpty(returnedState) && !string.Equals(returnedState, state, StringComparison.Ordinal))
            {
                _logger.LogWarning("OAuth callback rejected — state did not match the authorization request.");
                return null;
            }

            var token = authResult?.AccessToken ?? authResult?.Properties?.GetValueOrDefault("access_token");
            if (string.IsNullOrEmpty(token))
                _logger.LogWarning("OAuth authorization returned no access token.");

            return token;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OAuth authorization failed.");
            return null;
        }
    }

    private static string CreateState()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static Uri AppendState(Uri authorizeUrl, string state)
    {
        var separator = string.IsNullOrEmpty(authorizeUrl.Query) ? "?" : "&";
        return new Uri(authorizeUrl.ToString() + separator + "state=" + Uri.EscapeDataString(state));
    }

    public async Task<List<string>> ListImageIdentifiersAsync(FolderSource folderSource, CancellationToken ct = default)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(folderSource.PathOrUrl))
            return result;

        try
        {
            ct.ThrowIfCancellationRequested();

            var token = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedPasswordOrToken);
            if (string.IsNullOrEmpty(token))
                return result;

            var allowedOrigin = OAuthHostPolicy.GetAllowedOrigin(folderSource.PathOrUrl);

            using var request = new HttpRequestMessage(HttpMethod.Get, folderSource.PathOrUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await HttpClient.SendAsync(request, ct);
            ct.ThrowIfCancellationRequested();
            if (response.IsSuccessStatusCode)
            {
                var content = await response.Content.ReadAsStringAsync(ct);
                // The listing chooses the download URLs, so only the ones on the account's own
                // origin could ever be fetched with this token; drop the rest before offering them.
                var identifiers = ParseIdentifiersFromJson(content)
                    .Where(id => OAuthHostPolicy.IsAllowed(allowedOrigin, id))
                    .ToList();
                if (identifiers.Count > 0)
                    return identifiers;
            }
            else if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
            {
                // Without this, an expired token looked exactly like an empty account.
                _logger.LogWarning("OAuth listing rejected — HTTP {Status}. The account needs to be re-authenticated.",
                    (int)response.StatusCode);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OAuth image listing failed for {Url}.", folderSource.PathOrUrl);
        }

        return result;
    }

    public Task<List<string>> ListSubfoldersAsync(FolderSource folderSource, string currentPath)
    {
        var result = new List<string>();
        return Task.FromResult(result);
    }

    public async Task<Stream?> DownloadImageStreamAsync(FolderSource folderSource, string imageIdentifier, CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();

            var allowedOrigin = OAuthHostPolicy.GetAllowedOrigin(folderSource.PathOrUrl);

            // The identifier came from a listing, so its host is server-chosen. Sending the token
            // to anything but the account's own origin would hand the credential to that host.
            if (!OAuthHostPolicy.IsAllowed(allowedOrigin, imageIdentifier))
            {
                _logger.LogWarning("Refused OAuth download outside the account's origin — {Url}", imageIdentifier);
                return null;
            }

            var token = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedPasswordOrToken);

            using var request = new HttpRequestMessage(HttpMethod.Get, imageIdentifier);
            if (!string.IsNullOrEmpty(token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            // The caller consumes the returned stream AFTER this method returns, so the
            // bytes must be buffered while the response is still alive. Returning
            // response.Content's stream handed back a stream that this method's own
            // `using` disposed on exit, so every OAuth image download failed on first read.
            using var response = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

            if (response.IsSuccessStatusCode)
            {
                var bytes = await ReadBoundedAsync(response.Content, MaxDownloadBytes, ct);
                if (bytes is null)
                {
                    _logger.LogWarning("OAuth download exceeded the {Limit} byte ceiling — {Url}", MaxDownloadBytes, imageIdentifier);
                    return null;
                }

                return new MemoryStream(bytes, writable: false);
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
            {
                // Silently returning null here is what made an expired token look like an empty
                // gallery; say what happened and what fixes it.
                _logger.LogWarning("OAuth download rejected — HTTP {Status}. The account needs to be re-authenticated.",
                    (int)response.StatusCode);
            }
            else
            {
                _logger.LogWarning("OAuth download failed — HTTP {Status} — {Url}", (int)response.StatusCode, imageIdentifier);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OAuth image download failed for {Url}.", imageIdentifier);
        }

        return null;
    }

    /// <summary>
    /// Buffers at most <paramref name="maxBytes"/> of the body and returns <c>null</c> when the
    /// server sends more. The declared Content-Length is not trusted, so the ceiling is enforced
    /// while reading rather than checked once up front.
    /// </summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        await using var source = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                return null;

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static List<string> ParseIdentifiersFromJson(string jsonContent)
    {
        var identifiers = new List<string>();

        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                identifiers.AddRange(root.EnumerateArray()
                    .Select(ExtractUrlFromElement)
                    .Where(u => !string.IsNullOrEmpty(u))!);
                return identifiers;
            }

            if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                identifiers.AddRange(files.EnumerateArray()
                    .Select(ExtractUrlFromElement)
                    .Where(u => !string.IsNullOrEmpty(u))!);
                return identifiers;
            }

            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                identifiers.AddRange(items.EnumerateArray()
                    .Select(ExtractUrlFromElement)
                    .Where(u => !string.IsNullOrEmpty(u))!);
                return identifiers;
            }
        }
        catch (JsonException)
        {
        }

        return identifiers;
    }

    private static string? ExtractUrlFromElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            var value = element.GetString();
            if (!string.IsNullOrWhiteSpace(value) && IsImageUrl(value))
                return value;
            return null;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String)
            {
                var value = url.GetString();
                if (!string.IsNullOrWhiteSpace(value) && IsImageUrl(value))
                    return value;
            }
            if (element.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String)
            {
                var value = path.GetString();
                if (!string.IsNullOrWhiteSpace(value) && IsImageUrl(value))
                    return value;
            }
        }

        return null;
    }

    private static bool IsImageUrl(string value)
    {
        var ext = System.IO.Path.GetExtension(value);
        return ImageExtensions.Valid.Contains(ext);
    }
}
