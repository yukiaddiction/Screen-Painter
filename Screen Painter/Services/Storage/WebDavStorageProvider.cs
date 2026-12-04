using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Screen_Painter.Models;
using Screen_Painter.Services.Security;

namespace Screen_Painter.Services.Storage;

public class WebDavDiagnosticResult
{
    public bool Success { get; set; }
    public int StatusCode { get; set; }
    public string Message { get; set; } = string.Empty;
    public int ItemsFound { get; set; }
    public List<string> Details { get; set; } = new();
}

public class WebDavImageEntry
{
    public string Url { get; set; } = string.Empty;
    public DateTime? LastModifiedUtc { get; set; }
}

public class WebDavDirectoryListing
{
    public bool Success { get; set; }
    public List<WebDavImageEntry> Images { get; set; } = new();
    public List<string> Subfolders { get; set; } = new();
}

/// <summary>
/// WebDAV over PROPFIND with Basic auth, only ever sent to the account's own origin. Folder image indexes are
/// cached for hours (instance-scoped; the provider is a DI singleton) so refills don't re-walk the tree.
/// </summary>
public class WebDavStorageProvider : IStorageProvider
{
    private readonly ISecureStorageService _secureStorage;

    private readonly ILogger<WebDavStorageProvider> _logger;

    private readonly ICloudFolderIndexCache? _folderIndexCache;

    private static readonly TimeSpan ImageIndexTtl = TimeSpan.FromHours(6);

    private const int MaxImageIndexCacheEntries = 16;

    private readonly ConcurrentDictionary<string, ImageIndex> _imageIndexCache = new(StringComparer.Ordinal);

    private sealed class ImageIndex
    {
        public List<string> Identifiers { get; init; } = new();
        public DateTime ExpiresUtc { get; init; }
    }

    private static readonly HttpClient HttpClient;

    private static readonly HttpClient DownloadHttpClient;

    private const long MaxPropfindCharacters = 64L * 1024 * 1024;

    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36 ScreenPainter/1.0";

    private sealed class PropfindEntry
    {
        public string Href { get; init; } = string.Empty;
        public bool IsCollection { get; init; }
        public DateTime? LastModifiedUtc { get; init; }
    }

    /// <summary>Parsed while the per-server slot is held, so a listing counts as one in-flight request for its whole transfer.</summary>
    private sealed class PropfindResult
    {
        public HttpStatusCode StatusCode { get; init; }
        public string ReasonPhrase { get; init; } = string.Empty;
        public string FinalUrl { get; init; } = string.Empty;
        public List<PropfindEntry> Entries { get; init; } = new();

        public string? XmlError { get; init; }

        public bool IsSuccess => (int)StatusCode is >= 200 and < 300;
    }

    /// <summary>
    /// Streams the multistatus body one <c>&lt;d:response&gt;</c> at a time so large libraries never sit in memory
    /// as a string or XDocument; the character cap only stops a server streaming an endless listing.
    /// </summary>
    private static async Task<List<PropfindEntry>> ParsePropfindEntriesAsync(Stream body, CancellationToken ct)
    {
        var entries = new List<PropfindEntry>();

        var settings = new System.Xml.XmlReaderSettings
        {
            Async = true,
            DtdProcessing = System.Xml.DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
            MaxCharactersInDocument = MaxPropfindCharacters
        };

        using var reader = System.Xml.XmlReader.Create(body, settings);

        string href = string.Empty;
        bool isCollection = false;
        DateTime? lastModifiedUtc = null;
        bool inResponse = false;

        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            if (reader.NodeType == System.Xml.XmlNodeType.Element)
            {
                if (reader.LocalName.Equals("response", StringComparison.OrdinalIgnoreCase))
                {
                    href = string.Empty;
                    isCollection = false;
                    lastModifiedUtc = null;
                    inResponse = !reader.IsEmptyElement;
                    continue;
                }

                if (!inResponse)
                    continue;

                if (reader.LocalName.Equals("href", StringComparison.OrdinalIgnoreCase))
                {
                    href = await ReadElementTextAsync(reader, ct).ConfigureAwait(false);
                }
                else if (reader.LocalName.Equals("collection", StringComparison.OrdinalIgnoreCase))
                {
                    isCollection = true;
                }
                else if (reader.LocalName.Equals("getlastmodified", StringComparison.OrdinalIgnoreCase))
                {
                    var raw = await ReadElementTextAsync(reader, ct).ConfigureAwait(false);
                    if (DateTimeOffset.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
                    {
                        lastModifiedUtc = parsed.UtcDateTime;
                    }
                }
            }
            else if (inResponse &&
                     reader.NodeType == System.Xml.XmlNodeType.EndElement &&
                     reader.LocalName.Equals("response", StringComparison.OrdinalIgnoreCase))
            {
                entries.Add(new PropfindEntry
                {
                    Href = href,
                    IsCollection = isCollection,
                    LastModifiedUtc = lastModifiedUtc
                });

                href = string.Empty;
                isCollection = false;
                lastModifiedUtc = null;
                inResponse = false;
            }
        }

        return entries;
    }

    /// <summary>Centralizes the "image file vs collection" decision so listing methods don't each repeat it.</summary>
    private sealed class ResolvedPropfindEntry
    {
        public string Href { get; init; } = string.Empty;
        public string Url { get; init; } = string.Empty;
        public bool IsCollection { get; init; }
        public DateTime? LastModifiedUtc { get; init; }
        public string Extension { get; init; } = string.Empty;
        public bool IsImage { get; init; }
    }

    /// <summary>Off-origin hrefs are dropped rather than fetched without credentials (see <see cref="WebDavHrefPolicy"/>).</summary>
    private static IEnumerable<ResolvedPropfindEntry> ResolveEntries(
        IEnumerable<PropfindEntry> entries,
        Uri? accountOrigin,
        string finalUrl)
    {
        foreach (var entry in entries)
        {
            if (string.IsNullOrEmpty(entry.Href))
                continue;

            var fullUri = WebDavHrefPolicy.Resolve(accountOrigin, finalUrl, entry.Href)?.ToString();
            if (fullUri is null)
                continue;

            var cleanPath = Uri.UnescapeDataString(new Uri(fullUri).AbsolutePath);
            var extension = Path.GetExtension(cleanPath).ToLowerInvariant();

            yield return new ResolvedPropfindEntry
            {
                Href = entry.Href,
                Url = fullUri,
                IsCollection = entry.IsCollection,
                LastModifiedUtc = entry.LastModifiedUtc,
                Extension = extension,
                IsImage = !entry.IsCollection && ImageExtensions.Valid.Contains(extension)
            };
        }
    }

    /// <summary>Stops at the next tag without consuming past it, so the outer loop still sees the enclosing element's boundary.</summary>
    private static async Task<string> ReadElementTextAsync(System.Xml.XmlReader reader, CancellationToken ct)
    {
        if (reader.IsEmptyElement)
            return string.Empty;

        var text = new StringBuilder();

        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            if (reader.NodeType == System.Xml.XmlNodeType.EndElement)
                break;

            if (reader.NodeType == System.Xml.XmlNodeType.Element)
                break;

            text.Append(reader.Value);
        }

        return text.ToString();
    }

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ServerSemaphores = new();
    private const int MaxConcurrentPerServer = 3;

    private const int MaxTransientRetries = 2;
    private const int RetryBackoffMs = 750;

    private static SemaphoreSlim GetServerSemaphore(string url)
    {
        var uri = new Uri(url);
        var baseUrl = $"{uri.Scheme}://{uri.Host}:{uri.Port}";

        return ServerSemaphores.GetOrAdd(baseUrl, _ => new SemaphoreSlim(MaxConcurrentPerServer, MaxConcurrentPerServer));
    }
    private static readonly string PropfindBody = 
        "<?xml version=\"1.0\" encoding=\"utf-8\" ?>\r\n" +
        "<d:propfind xmlns:d=\"DAV:\">\r\n" +
        "  <d:prop>\r\n" +
        "    <d:resourcetype/>\r\n" +
        "    <d:displayname/>\r\n" +
        "    <d:getlastmodified/>\r\n" +
        "  </d:prop>\r\n" +
        "</d:propfind>";

    /// <summary>
    /// Auto-redirect is off because following it drops Basic auth. Downloads get their own client since, with
    /// ResponseHeadersRead, the shared 30s timeout covers the body and would truncate slow transfers. The
    /// browser-style User-Agent is kept because some WebDAV servers reject the default .NET one.
    /// </summary>
    static WebDavStorageProvider()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        HttpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(AppConstants.HttpRequestTimeoutSeconds),
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        HttpClient.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);

        var downloadHandler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        DownloadHttpClient = new HttpClient(downloadHandler)
        {
            Timeout = TimeSpan.FromSeconds(AppConstants.HttpDownloadTimeoutSeconds),
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        DownloadHttpClient.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
    }

    public StorageType SupportedType => StorageType.WebDav;

    public WebDavStorageProvider(
        ISecureStorageService secureStorage,
        ILoggerFactory? loggerFactory = null,
        ICloudFolderIndexCache? folderIndexCache = null)
    {
        _secureStorage = secureStorage;
        _logger = loggerFactory?.CreateLogger<WebDavStorageProvider>() ?? NullLogger<WebDavStorageProvider>.Instance;
        _folderIndexCache = folderIndexCache;
    }

    private static Uri? GetAccountOrigin(FolderSource folderSource)
        => WebDavHrefPolicy.GetOrigin(NormalizeWebDavUrl(folderSource.PathOrUrl));

    private static bool IsLoopbackHost(string url)
    {
        try
        {
            var uri = new Uri(url);
            return uri.IsLoopback || uri.Host == "localhost";
        }
        catch
        {
            return false;
        }
    }

    public async Task<WebDavDiagnosticResult> TestWebDavConnectionAsync(string serverUrl, string username, string password)
    {
        var result = new WebDavDiagnosticResult();
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            result.Message = "Server URL is empty.";
            return result;
        }

        if (serverUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !IsLoopbackHost(serverUrl))
        {
            result.Success = false;
            result.Message = "Insecure HTTP URL rejected.";
            result.Details.Add("Credentials would be sent in cleartext over http://. Use an https:// URL instead.");
            return result;
        }

        string normalizedUrl = NormalizeWebDavUrl(serverUrl);
        result.Details.Add($"Normalized URL: {normalizedUrl}");

        try
        {
            var propfind = await SendWebDavPropfindAsync(
                normalizedUrl,
                WebDavHrefPolicy.GetOrigin(normalizedUrl),
                username,
                password,
                CancellationToken.None);

            result.StatusCode = (int)propfind.StatusCode;

            if (propfind.IsSuccess)
            {
                result.Success = true;
                result.Message = $"Connected successfully (HTTP {(int)propfind.StatusCode} {propfind.ReasonPhrase})";

                if (propfind.XmlError != null)
                {
                    result.Details.Add($"XML Parsing warning: {propfind.XmlError}");
                }
                else
                {
                    result.ItemsFound = propfind.Entries.Count;
                    result.Details.Add($"Discovered {result.ItemsFound} XML response items from WebDAV server.");
                }
            }
            else
            {
                result.Success = false;
                result.Message = $"HTTP Error {(int)propfind.StatusCode} ({propfind.ReasonPhrase})";
                if (propfind.StatusCode == HttpStatusCode.Unauthorized)
                {
                    result.Details.Add("401 Unauthorized: Check username and password/token.");
                }
                else if (propfind.StatusCode == HttpStatusCode.NotFound)
                {
                    result.Details.Add("404 Not Found: WebDAV URI path does not exist on server.");
                }
            }
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Message = $"Connection failed: {ex.Message}";
            result.Details.Add(ex.ToString());
        }

        return result;
    }

    public async Task<string> ScanWebDavImagesDiagnosticAsync(FolderSource folderSource)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== WebDAV Image Scanner Diagnostics ===");
        sb.AppendLine($"Folder Name: {folderSource.Name}");
        sb.AppendLine($"Folder Path/URL: {folderSource.PathOrUrl}");

        try
        {
            var (username, password) = await _secureStorage.DecryptCredentialsAsync(folderSource);

            string normalizedUrl = NormalizeWebDavUrl(folderSource.PathOrUrl);
            var propfind = await SendWebDavPropfindAsync(normalizedUrl, GetAccountOrigin(folderSource), username, password, CancellationToken.None);

            sb.AppendLine($"HTTP Status: {(int)propfind.StatusCode} {propfind.ReasonPhrase}");
            sb.AppendLine($"Final Resolved URL: {propfind.FinalUrl}");

            if (!propfind.IsSuccess)
            {
                sb.AppendLine($"[ERROR]: Server rejected PROPFIND with HTTP {(int)propfind.StatusCode}");
                return sb.ToString();
            }

            if (propfind.XmlError != null)
            {
                sb.AppendLine($"[ERROR]: XML parse failed — {propfind.XmlError}");
                return sb.ToString();
            }

            var responseEntries = propfind.Entries;

            sb.AppendLine($"Total XML <response> nodes found: {responseEntries.Count}");

            int sampleCount = 0;
            int imageMatchCount = 0;

            foreach (var entry in ResolveEntries(responseEntries, GetAccountOrigin(folderSource), propfind.FinalUrl))
            {
                if (sampleCount < 5)
                {
                    sb.AppendLine($"Sample [{sampleCount + 1}]: Href='{entry.Href}' | IsCollection={entry.IsCollection} | Ext='{entry.Extension}'");
                    sampleCount++;
                }

                if (entry.IsImage)
                {
                    imageMatchCount++;
                }
            }

            sb.AppendLine($"----------------------------------------");
            sb.AppendLine($"TOTAL VALID IMAGE FILES MATCHED: {imageMatchCount}");
            if (imageMatchCount == 0 && responseEntries.Count > 0)
            {
                sb.AppendLine("WARNING: Server returned XML response nodes, but 0 matched valid image extensions (.jpg, .png, .webp). Check sample hrefs above.");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"[EXCEPTION]: {ex.Message}");
            sb.AppendLine(ex.ToString());
        }

        return sb.ToString();
    }

    private static string NormalizeWebDavUrl(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return string.Empty;

        var url = rawUrl.Trim();

        // Upgrade non-loopback http so Basic credentials never travel in cleartext.
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !IsLoopbackHost(url))
        {
            url = "https://" + url.Substring("http://".Length);
        }
        else if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                 !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url;
        }

        if (!url.EndsWith('/'))
        {
            url += "/";
        }

        return url;
    }

    private static void AddBasicAuth(HttpRequestMessage request, string username, string password)
    {
        if (string.IsNullOrEmpty(username) && string.IsNullOrEmpty(password))
            return;

        var authBytes = Encoding.UTF8.GetBytes($"{username}:{password}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));
        Array.Clear(authBytes, 0, authBytes.Length);
    }

    /// <summary>Follows redirects manually to keep Basic auth, refusing any that leave the account's origin.</summary>
    private static async Task<PropfindResult> SendWebDavPropfindAsync(
        string targetUrl,
        Uri? accountOrigin,
        string username,
        string password,
        CancellationToken ct)
    {
        var semaphore = GetServerSemaphore(targetUrl);
        await semaphore.WaitAsync(ct);
        try
        {
            string currentUrl = targetUrl;
            int maxRedirects = AppConstants.MaxHttpRedirects;

            for (int i = 0; i < maxRedirects; i++)
            {
                ct.ThrowIfCancellationRequested();

                HttpResponseMessage response;
                try
                {
                    var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), currentUrl);
                    request.Headers.Add("Depth", "1");
                    request.Content = new StringContent(PropfindBody, Encoding.UTF8, "application/xml");

                    if (WebDavHrefPolicy.IsSameOrigin(accountOrigin, currentUrl))
                        AddBasicAuth(request, username, password);

                    // ResponseHeadersRead is required for streaming; the default buffers the whole listing first.
                    response = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Never replay bodyless on a transport failure: it masks a dead connection and the server may have acted.
                    throw new HttpRequestException($"WebDAV PROPFIND failed — {ex.GetType().Name}: {ex.Message}", ex);
                }

                if (WebDavHrefPolicy.IsRedirectStatus((int)response.StatusCode))
                {
                    var redirectLocation = response.Headers.Location;
                    response.Dispose();
                    if (redirectLocation != null)
                    {
                        currentUrl = WebDavHrefPolicy.ResolveRedirect(currentUrl, redirectLocation);
                        if (!currentUrl.EndsWith('/')) currentUrl += "/";

                        if (!WebDavHrefPolicy.IsSameOrigin(accountOrigin, currentUrl))
                            throw new HttpRequestException("WebDAV redirect left the account's origin.");

                        continue;
                    }
                }

                // Some servers reject the XML body (400/415); retry once without it. 405 means PROPFIND itself is refused.
                if (response.StatusCode == HttpStatusCode.BadRequest ||
                    response.StatusCode == HttpStatusCode.UnsupportedMediaType)
                {
                    response.Dispose();

                    var bodylessRequest = new HttpRequestMessage(new HttpMethod("PROPFIND"), currentUrl);
                    bodylessRequest.Headers.Add("Depth", "1");
                    if (WebDavHrefPolicy.IsSameOrigin(accountOrigin, currentUrl))
                        AddBasicAuth(bodylessRequest, username, password);

                    var bodylessResponse = await HttpClient.SendAsync(bodylessRequest, HttpCompletionOption.ResponseHeadersRead, ct);
                    return await ReadPropfindResultAsync(bodylessResponse, currentUrl, ct).ConfigureAwait(false);
                }

                return await ReadPropfindResultAsync(response, currentUrl, ct).ConfigureAwait(false);
            }

            throw new Exception("Too many HTTP redirects.");
        }
        finally
        {
            semaphore.Release();
        }
    }

    /// <summary>Must run while the caller holds the server slot. Non-2xx bodies aren't parsed: they aren't listings.</summary>
    private static async Task<PropfindResult> ReadPropfindResultAsync(
        HttpResponseMessage response,
        string finalUrl,
        CancellationToken ct)
    {
        using (response)
        {
            var status = response.StatusCode;
            var reason = response.ReasonPhrase ?? string.Empty;

            if ((int)status is < 200 or >= 300)
            {
                return new PropfindResult
                {
                    StatusCode = status,
                    ReasonPhrase = reason,
                    FinalUrl = finalUrl
                };
            }

            try
            {
                var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var entries = await ParsePropfindEntriesAsync(body, ct).ConfigureAwait(false);

                return new PropfindResult
                {
                    StatusCode = status,
                    ReasonPhrase = reason,
                    FinalUrl = finalUrl,
                    Entries = entries
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Reported, not thrown, so diagnostics can show what the server actually answered.
                return new PropfindResult
                {
                    StatusCode = status,
                    ReasonPhrase = reason,
                    FinalUrl = finalUrl,
                    XmlError = ex.Message
                };
            }
        }
    }

    private sealed class RecursiveScanState
    {
        public bool HadErrors { get; set; }
    }

    public async Task<List<string>> ListImageIdentifiersAsync(FolderSource folderSource, CancellationToken ct = default)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(folderSource.PathOrUrl))
        {
            _logger.LogWarning("WebDAV listing skipped for folder {Name} — no URL configured", folderSource.Name);
            return result;
        }

        var normalizedUrl = NormalizeWebDavUrl(folderSource.PathOrUrl);
        if (_folderIndexCache != null)
        {
            var persisted = await _folderIndexCache.TryGetAsync(StorageType.WebDav, folderSource, normalizedUrl).ConfigureAwait(false);
            if (persisted != null)
            {
                _logger.LogInformation("WebDAV listing served from the persisted folder index — folder: {Name}, images: {Count}",
                    folderSource.Name, persisted.Count);
                return persisted;
            }
        }
        else
        {
            var indexKey = GetImageIndexKey(folderSource);
            if (_imageIndexCache.TryGetValue(indexKey, out var cachedIndex) && cachedIndex.ExpiresUtc > DateTime.UtcNow)
            {
                _logger.LogInformation("WebDAV listing served from the folder index — folder: {Name}, images: {Count}, expires: {Expires:HH:mm} UTC",
                    folderSource.Name, cachedIndex.Identifiers.Count, cachedIndex.ExpiresUtc);
                return new List<string>(cachedIndex.Identifiers);
            }
        }

        var (username, password) = await _secureStorage.DecryptCredentialsAsync(folderSource);

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resultSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scanState = new RecursiveScanState();

        ExceptionDispatchInfo? failure = null;
        try
        {
            await ScanWebDavDirectoryRecursiveAsync(folderSource, normalizedUrl, result, visited, resultSet, scanState, currentDepth: 0, maxDepth: AppConstants.MaxWebDavRecursionDepth, username, password, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            failure = ExceptionDispatchInfo.Capture(ex);
        }

        _logger.LogInformation("WebDAV listing — folder: {Name}, url: {Url}, images: {Count}, directories visited: {Visited}",
            folderSource.Name, Screen_Painter.Services.Logging.LogRedactor.Url(folderSource.PathOrUrl), result.Count, visited.Count);

        if (failure != null)
        {
            _logger.LogWarning(failure.SourceException, "WebDAV listing failed — folder: {Name}, url: {Url}, images recovered before the failure: {Count}",
                folderSource.Name, Screen_Painter.Services.Logging.LogRedactor.Url(folderSource.PathOrUrl), result.Count);
        }

        // Caching an empty or partial walk would hide pictures for the whole TTL after a transient failure.
        if (failure == null && !scanState.HadErrors && result.Count > 0)
        {
            if (_folderIndexCache != null)
                await _folderIndexCache.StoreAsync(StorageType.WebDav, folderSource, normalizedUrl, result).ConfigureAwait(false);
            else
                StoreImageIndex(GetImageIndexKey(folderSource), result);
        }

        return result;
    }

    private static string GetImageIndexKey(FolderSource folderSource)
        => string.IsNullOrEmpty(folderSource.Id)
            ? NormalizeWebDavUrl(folderSource.PathOrUrl)
            : folderSource.Id + "|" + NormalizeWebDavUrl(folderSource.PathOrUrl);

    /// <summary>Over the cap, evicts expired entries first, then arbitrary others; a missed index only costs a rescan.</summary>
    private void StoreImageIndex(string indexKey, List<string> identifiers)
    {
        var now = DateTime.UtcNow;

        _imageIndexCache[indexKey] = new ImageIndex
        {
            Identifiers = new List<string>(identifiers),
            ExpiresUtc = now + ImageIndexTtl
        };

        if (_imageIndexCache.Count <= MaxImageIndexCacheEntries)
            return;

        foreach (var entry in _imageIndexCache)
        {
            if (entry.Value.ExpiresUtc <= now)
                _imageIndexCache.TryRemove(entry.Key, out _);
        }

        foreach (var entry in _imageIndexCache)
        {
            if (_imageIndexCache.Count <= MaxImageIndexCacheEntries)
                break;

            if (!string.Equals(entry.Key, indexKey, StringComparison.Ordinal))
                _imageIndexCache.TryRemove(entry.Key, out _);
        }
    }

    public async Task<WebDavDirectoryListing> ListDirectoryEntriesAsync(FolderSource folderSource, string directoryUrl, CancellationToken ct = default)
    {
        var listing = new WebDavDirectoryListing();
        var targetUrl = string.IsNullOrEmpty(directoryUrl) ? NormalizeWebDavUrl(folderSource.PathOrUrl) : NormalizeWebDavUrl(directoryUrl);

        if (string.IsNullOrEmpty(targetUrl))
            return listing;

        try
        {
            ct.ThrowIfCancellationRequested();

            var (username, password) = await _secureStorage.DecryptCredentialsAsync(folderSource);

            var propfind = await SendWebDavPropfindAsync(targetUrl, GetAccountOrigin(folderSource), username, password, ct);

            if (!propfind.IsSuccess || propfind.XmlError != null)
                return listing;

            ct.ThrowIfCancellationRequested();

            var imageSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var folderSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in ResolveEntries(propfind.Entries, GetAccountOrigin(folderSource), propfind.FinalUrl))
            {
                if (entry.IsCollection)
                {
                    if (!string.Equals(entry.Url.TrimEnd('/'), propfind.FinalUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) && folderSet.Add(entry.Url))
                    {
                        listing.Subfolders.Add(entry.Url);
                    }
                }
                else if (entry.IsImage && imageSet.Add(entry.Url))
                {
                    listing.Images.Add(new WebDavImageEntry
                    {
                        Url = entry.Url,
                        LastModifiedUtc = entry.LastModifiedUtc
                    });
                }
            }

            listing.Success = true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }

        return listing;
    }

    private async Task ScanWebDavDirectoryRecursiveAsync(
        FolderSource folderSource,
        string currentUrl,
        List<string> resultList,
        HashSet<string> visitedUrls,
        HashSet<string> resultSet,
        RecursiveScanState scanState,
        int currentDepth,
        int maxDepth,
        string username,
        string password,
        CancellationToken ct)
    {
        if (currentDepth > maxDepth || visitedUrls.Contains(currentUrl))
            return;

        visitedUrls.Add(currentUrl);

        ExceptionDispatchInfo? scanFailure = null;
        try
        {
            var propfind = await SendWebDavPropfindAsync(currentUrl, GetAccountOrigin(folderSource), username, password, ct);

            if (!propfind.IsSuccess)
            {
                scanState.HadErrors = true;
                // Logged because a stale credential here would otherwise look like an empty folder.
                if (currentDepth == 0)
                {
                    _logger.LogWarning("WebDAV list failed — HTTP {Status} {Reason} at {Url}",
                        (int)propfind.StatusCode, propfind.ReasonPhrase, propfind.FinalUrl);
                }
                else
                {
                    _logger.LogWarning("WebDAV list skipped subfolder — HTTP {Status} {Reason} at {Url}",
                        (int)propfind.StatusCode, propfind.ReasonPhrase, propfind.FinalUrl);
                }

                return;
            }

            if (propfind.XmlError != null)
            {
                scanState.HadErrors = true;
                _logger.LogWarning("WebDAV list skipped directory — unreadable XML at {Url}: {Message}",
                    propfind.FinalUrl, propfind.XmlError);
                return;
            }

            var subfolderUrls = new List<string>();

            foreach (var entry in ResolveEntries(propfind.Entries, GetAccountOrigin(folderSource), propfind.FinalUrl))
            {
                if (entry.IsCollection)
                {
                    if (!string.Equals(entry.Url.TrimEnd('/'), propfind.FinalUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                    {
                        subfolderUrls.Add(entry.Url);
                    }
                }
                else if (entry.IsImage && resultSet.Add(entry.Url))
                {
                    resultList.Add(entry.Url);
                }
            }

            foreach (var subUrl in subfolderUrls)
            {
                await ScanWebDavDirectoryRecursiveAsync(folderSource, subUrl, resultList, visitedUrls, resultSet, scanState, currentDepth + 1, maxDepth, username, password, ct);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            scanState.HadErrors = true;
            scanFailure = ExceptionDispatchInfo.Capture(ex);
        }

        if (scanFailure != null)
        {
            _logger.LogWarning(scanFailure.SourceException, "WebDAV scan failed for directory {Url} — {Type}: {Message}",
                currentUrl, scanFailure.SourceException.GetType().Name, scanFailure.SourceException.Message);
        }
    }

    public async Task<List<string>> ListSubfoldersAsync(FolderSource folderSource, string currentPath)
    {
        var result = new List<string>();
        var targetUrl = string.IsNullOrEmpty(currentPath) ? NormalizeWebDavUrl(folderSource.PathOrUrl) : NormalizeWebDavUrl(currentPath);

        if (string.IsNullOrEmpty(targetUrl))
            return result;

        try
        {
            var (username, password) = await _secureStorage.DecryptCredentialsAsync(folderSource);

            var propfind = await SendWebDavPropfindAsync(targetUrl, GetAccountOrigin(folderSource), username, password, CancellationToken.None);

            if (!propfind.IsSuccess || propfind.XmlError != null)
                return result;

            foreach (var entry in ResolveEntries(propfind.Entries, GetAccountOrigin(folderSource), propfind.FinalUrl))
            {
                if (!entry.IsCollection)
                    continue;

                if (!string.Equals(entry.Url.TrimEnd('/'), targetUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                {
                    if (!result.Contains(entry.Url))
                    {
                        result.Add(entry.Url);
                    }
                }
            }
        }
        catch
        {
        }

        return result;
    }

    /// <summary>
    /// The per-server slot passes to the returned stream. Transient failures (no response, 408/429/5xx) retry
    /// on a budget separate from redirects so a redirect loop can't consume both.
    /// </summary>
    public async Task<Stream?> DownloadImageStreamAsync(FolderSource folderSource, string imageIdentifier, CancellationToken ct = default)
    {
        var semaphore = GetServerSemaphore(imageIdentifier);
        await semaphore.WaitAsync(ct);

        bool semaphoreHeld = true;

        // Releases the server slot during the delay so other downloads aren't stuck behind an idle retry.
        async Task BackoffAsync()
        {
            semaphore.Release();
            semaphoreHeld = false;
            try
            {
                await Task.Delay(RetryBackoffMs, ct).ConfigureAwait(false);
            }
            finally
            {
                await semaphore.WaitAsync(ct).ConfigureAwait(false);
                semaphoreHeld = true;
            }
        }

        try
        {
            ct.ThrowIfCancellationRequested();

            var accountOrigin = GetAccountOrigin(folderSource);

            // The identifier's host is server-chosen; never send this account's credentials to a foreign one.
            if (!WebDavHrefPolicy.IsSameOrigin(accountOrigin, imageIdentifier))
            {
                _logger.LogWarning("Refused WebDAV download outside the account's origin — {Url}", imageIdentifier);
                return null;
            }

            var (username, password) = await _secureStorage.DecryptCredentialsAsync(folderSource);

            string currentUrl = imageIdentifier;
            int maxRedirects = AppConstants.MaxHttpRedirects;
            int redirects = 0;
            int retries = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                // HttpRequestMessage can't be resent, so each attempt needs a fresh one.
                using var request = new HttpRequestMessage(HttpMethod.Get, currentUrl);
                bool sameOrigin = WebDavHrefPolicy.IsSameOrigin(accountOrigin, currentUrl);
                if (sameOrigin)
                    AddBasicAuth(request, username, password);

                HttpResponseMessage response;
                try
                {
                    response = await DownloadHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (retries >= MaxTransientRetries)
                    {
                        throw new HttpRequestException(
                            $"WebDAV download failed after {retries + 1} attempt(s) — {ex.GetType().Name}: {ex.Message}", ex);
                    }

                    retries++;
                    _logger.LogWarning(ex, "WebDAV download request failed (retry {Retry} of {Max}) — {Url} — {Type}: {Message}",
                        retries, MaxTransientRetries, currentUrl, ex.GetType().Name, ex.Message);
                    await BackoffAsync();
                    continue;
                }

                if (WebDavHrefPolicy.IsRedirectStatus((int)response.StatusCode))
                {
                    var loc = response.Headers.Location;
                    response.Dispose();
                    if (loc == null)
                    {
                        _logger.LogWarning("WebDAV download redirect had no Location header — {Url}", currentUrl);
                        return null;
                    }

                    if (redirects >= maxRedirects)
                    {
                        _logger.LogWarning("WebDAV download exceeded {Max} redirect(s) — {Url}", maxRedirects, imageIdentifier);
                        return null;
                    }

                    redirects++;
                    currentUrl = WebDavHrefPolicy.ResolveRedirect(currentUrl, loc);

                    if (!WebDavHrefPolicy.IsSameOrigin(accountOrigin, currentUrl))
                    {
                        _logger.LogWarning("Refused WebDAV redirect outside the account's origin — {Url}", currentUrl);
                        return null;
                    }

                    continue;
                }

                if (response.IsSuccessStatusCode)
                {
                    // The stream owns the response and the server slot, so disposing it frees the pooled
                    // connection and the slot once the caller has read the body.
                    Stream contentStream;
                    try
                    {
                        contentStream = await response.Content.ReadAsStreamAsync(ct);
                    }
                    catch
                    {
                        response.Dispose();
                        throw;
                    }

                    var downloadStream = new DownloadResponseStream(contentStream, response, semaphore);
                    semaphoreHeld = false;
                    return downloadStream;
                }

                var status = response.StatusCode;
                var reason = response.ReasonPhrase;
                string bodySnippet = string.Empty;
                try
                {
                    var body = await response.Content.ReadAsStringAsync(ct);
                    bodySnippet = SummarizeBody(body);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    response.Dispose();
                    throw;
                }
                catch
                {
                }

                response.Dispose();
                _logger.LogWarning("WebDAV download failed — HTTP {Status} {Reason}{Body} (url: {Url})",
                    (int)status, reason, bodySnippet, currentUrl);

                if (!IsRetryableStatus(status))
                    return null;

                if (retries >= MaxTransientRetries)
                {
                    _logger.LogWarning("WebDAV download gave up after {Attempts} attempt(s) — {Url}",
                        retries + 1, imageIdentifier);
                    return null;
                }

                retries++;
                await BackoffAsync();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WebDAV download failed for {Url} — {Type}: {Message}",
                imageIdentifier, ex.GetType().Name, ex.Message);
        }
        finally
        {
            if (semaphoreHeld)
                semaphore.Release();
        }

        return null;
    }

    private static bool IsRetryableStatus(HttpStatusCode status)
    {
        int code = (int)status;
        return status == HttpStatusCode.RequestTimeout ||
               code == 429 ||
               code >= 500;
    }

    /// <summary>A failed GET usually returns an error page whose opening words distinguish e.g. a rate limit from a bad path.</summary>
    private static string SummarizeBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return string.Empty;

        var flattened = string.Join(" ", body.Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (flattened.Length > 200)
            flattened = flattened.Substring(0, 200) + "…";

        return $" — {flattened}";
    }

    /// <summary>
    /// Keeps the response alive until the caller finishes the body, and holds the per-server slot for the
    /// whole transfer since only this type knows when the caller is done.
    /// </summary>
    private sealed class DownloadResponseStream : Stream
    {
        private readonly Stream _inner;
        private readonly HttpResponseMessage _response;
        private readonly SemaphoreSlim _semaphore;
        private bool _disposed;

        public DownloadResponseStream(Stream inner, HttpResponseMessage response, SemaphoreSlim semaphore)
        {
            _inner = inner;
            _response = response;
            _semaphore = semaphore;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
            => _inner.CopyToAsync(destination, bufferSize, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (!_disposed && disposing)
            {
                _disposed = true;
                try
                {
                    _inner.Dispose();
                    _response.Dispose();
                }
                finally
                {
                    // Always release: a lost slot would permanently shrink this server's concurrency.
                    _semaphore.Release();
                }
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                _disposed = true;
                try
                {
                    await _inner.DisposeAsync().ConfigureAwait(false);
                    _response.Dispose();
                }
                finally
                {
                    _semaphore.Release();
                }
            }
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
