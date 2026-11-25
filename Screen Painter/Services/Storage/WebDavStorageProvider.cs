using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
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

public class WebDavStorageProvider : IStorageProvider
{
    private readonly ISecureStorageService _secureStorage;

    /// <summary>
    /// Every failure below used to be swallowed into an empty list or a null stream, which left the
    /// cache refill with nothing to download and nothing in the log to explain why. The provider is
    /// constructed through DI, so it can report through the same file log as everything else.
    /// </summary>
    private readonly ILogger<WebDavStorageProvider> _logger;

    private static readonly HttpClient HttpClient;

    /// <summary>
    /// Downloads get their own client. The shared one is capped by
    /// <see cref="AppConstants.HttpRequestTimeoutSeconds"/> (30s), which — with
    /// HttpCompletionOption.ResponseHeadersRead — covers the whole body transfer, so a slow phone
    /// link truncates a perfectly good download and the caller only ever saw a silent null.
    /// </summary>
    private static readonly HttpClient DownloadHttpClient;

    private static XDocument ParseWebDavXml(string xml)
    {
        using var reader = System.Xml.XmlReader.Create(new StringReader(xml), new System.Xml.XmlReaderSettings
        {
            DtdProcessing = System.Xml.DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 16 * 1024 * 1024
        });
        return XDocument.Load(reader);
    }

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ServerSemaphores = new();
    private const int MaxConcurrentPerServer = 3;
    private const int MaxTrackedServers = 16;

    /// <summary>
    /// How many times a download request that produced no response is repeated. Kept small and
    /// deliberately separate from <see cref="AppConstants.MaxHttpRedirects"/>: a redirect and a
    /// dropped connection are different failures and must not spend one shared budget.
    /// </summary>
    private const int MaxTransientRetries = 2;
    private const int RetryBackoffMs = 750;

    private static SemaphoreSlim GetServerSemaphore(string url)
    {
        var uri = new Uri(url);
        var baseUrl = $"{uri.Scheme}://{uri.Host}:{uri.Port}";

        if (ServerSemaphores.Count > MaxTrackedServers)
        {
            foreach (var entry in ServerSemaphores)
            {
                if (entry.Key == baseUrl)
                    continue;
                // Only prune fully idle semaphores (no in-flight requests holding slots).
                // Do NOT dispose removed entries: another thread may have already retrieved
                // this instance from GetOrAdd and be about to call WaitAsync on it, which
                // would throw ObjectDisposedException. An undisposed, unreferenced semaphore
                // is reclaimed by the GC.
                if (entry.Value.CurrentCount == MaxConcurrentPerServer)
                {
                    ServerSemaphores.TryRemove(entry.Key, out _);
                }
            }
        }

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
        HttpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36 ScreenPainter/1.0");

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
        DownloadHttpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36 ScreenPainter/1.0");
    }

    public StorageType SupportedType => StorageType.WebDav;

    public WebDavStorageProvider(ISecureStorageService secureStorage, ILoggerFactory? loggerFactory = null)
    {
        _secureStorage = secureStorage;
        _logger = loggerFactory?.CreateLogger<WebDavStorageProvider>() ?? NullLogger<WebDavStorageProvider>.Instance;
    }

    /// <summary>
    /// The origin this account is anchored to. Every request URL is measured against it, never
    /// against itself — see <see cref="WebDavHrefPolicy"/>.
    /// </summary>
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
            var (response, contentString, finalUrl) = await SendWebDavPropfindAsync(normalizedUrl, WebDavHrefPolicy.GetOrigin(normalizedUrl), username, password, CancellationToken.None);
            using (response)
            {
                result.StatusCode = (int)response.StatusCode;

                if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.MultiStatus)
                {
                    result.Success = true;
                    result.Message = $"Connected successfully (HTTP {(int)response.StatusCode} {response.ReasonPhrase})";

                    if (!string.IsNullOrEmpty(contentString))
                    {
                        try
                        {
                            var doc = ParseWebDavXml(contentString);
                            var responseNodes = doc.Descendants().Where(x => x.Name.LocalName.Equals("response", StringComparison.OrdinalIgnoreCase));
                            result.ItemsFound = responseNodes.Count();
                            result.Details.Add($"Discovered {result.ItemsFound} XML response items from WebDAV server.");
                        }
                        catch (Exception xmlEx)
                        {
                            result.Details.Add($"XML Parsing warning: {xmlEx.Message}");
                        }
                    }
                }
                else
                {
                    result.Success = false;
                    result.Message = $"HTTP Error {(int)response.StatusCode} ({response.ReasonPhrase})";
                    if (response.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        result.Details.Add("401 Unauthorized: Check username and password/token.");
                    }
                    else if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        result.Details.Add("404 Not Found: WebDAV URI path does not exist on server.");
                    }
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
            var username = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedUsername) ?? string.Empty;
            var password = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedPasswordOrToken) ?? string.Empty;

            string normalizedUrl = NormalizeWebDavUrl(folderSource.PathOrUrl);
            var (response, xmlContent, finalUrl) = await SendWebDavPropfindAsync(normalizedUrl, GetAccountOrigin(folderSource), username, password, CancellationToken.None);

            sb.AppendLine($"HTTP Status: {(int)response.StatusCode} {response.ReasonPhrase}");
            sb.AppendLine($"Final Resolved URL: {finalUrl}");

            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.MultiStatus)
            {
                response.Dispose();
                sb.AppendLine($"[ERROR]: Server rejected PROPFIND with HTTP {(int)response.StatusCode}");
                return sb.ToString();
            }

            var doc = ParseWebDavXml(xmlContent);
            response.Dispose();
            var responseNodes = doc.Descendants().Where(x => x.Name.LocalName.Equals("response", StringComparison.OrdinalIgnoreCase)).ToList();

            sb.AppendLine($"Total XML <response> nodes found: {responseNodes.Count}");

            int sampleCount = 0;
            int imageMatchCount = 0;

            foreach (var resp in responseNodes)
            {
                var hrefNode = resp.Descendants().FirstOrDefault(x => x.Name.LocalName.Equals("href", StringComparison.OrdinalIgnoreCase));
                var href = hrefNode?.Value;
                if (string.IsNullOrEmpty(href)) continue;

                // An href outside the account's origin is not a picture this account owns.
                var fullUri = WebDavHrefPolicy.Resolve(GetAccountOrigin(folderSource), finalUrl, href)?.ToString();
                if (fullUri is null) continue;
                var cleanPath = Uri.UnescapeDataString(new Uri(fullUri).AbsolutePath);
                var ext = Path.GetExtension(cleanPath).ToLowerInvariant();

                bool isCollection = resp.Descendants().Any(x => x.Name.LocalName.Equals("collection", StringComparison.OrdinalIgnoreCase));

                if (sampleCount < 5)
                {
                    sb.AppendLine($"Sample [{sampleCount + 1}]: Href='{href}' | IsCollection={isCollection} | Ext='{ext}'");
                    sampleCount++;
                }

                if (!isCollection && ImageExtensions.Valid.Contains(ext))
                {
                    imageMatchCount++;
                }
            }

            sb.AppendLine($"----------------------------------------");
            sb.AppendLine($"TOTAL VALID IMAGE FILES MATCHED: {imageMatchCount}");
            if (imageMatchCount == 0 && responseNodes.Count > 0)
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

        // Enforce HTTPS for non-loopback hosts so Basic credentials are never
        // transmitted in cleartext. Loopback (localhost) is allowed for local dev.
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

    private static async Task<(HttpResponseMessage response, string content, string finalUrl)> SendWebDavPropfindAsync(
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

                    // Only forward Basic auth to the same origin. A cross-origin
                    // redirect must not receive our credentials.
                    if (WebDavHrefPolicy.IsSameOrigin(accountOrigin, currentUrl))
                        AddBasicAuth(request, username, password);

                    response = await HttpClient.SendAsync(request, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // A transport failure or timeout is reported, never replayed bodyless. Silently
                    // retrying without the body turned a dead connection into "the server disliked
                    // the XML", and the server may already have acted on the first request.
                    throw new HttpRequestException($"WebDAV PROPFIND failed — {ex.GetType().Name}: {ex.Message}", ex);
                }

                // Handle manual redirect to preserve Basic Auth header
                if (response.StatusCode == HttpStatusCode.MovedPermanently ||
                    response.StatusCode == HttpStatusCode.Found ||
                    response.StatusCode == HttpStatusCode.SeeOther ||
                    response.StatusCode == HttpStatusCode.TemporaryRedirect ||
                    (int)response.StatusCode == 308)
                {
                    var redirectLocation = response.Headers.Location;
                    response.Dispose();
                    if (redirectLocation != null)
                    {
                        var baseUri = new Uri(currentUrl);
                        currentUrl = new Uri(baseUri, redirectLocation).ToString();
                        if (!currentUrl.EndsWith('/')) currentUrl += "/";

                        // A redirect out of the account's origin is refused: following it would
                        // either hand the credentials to another host or downgrade them to http.
                        if (!WebDavHrefPolicy.IsSameOrigin(accountOrigin, currentUrl))
                            throw new HttpRequestException("WebDAV redirect left the account's origin.");

                        continue;
                    }
                }

                // Only a server rejecting the XML body gets a bodyless retry. 405 means PROPFIND
                // itself is not allowed, where the missing body is not what failed.
                if (response.StatusCode == HttpStatusCode.BadRequest ||
                    response.StatusCode == HttpStatusCode.UnsupportedMediaType)
                {
                    response.Dispose();

                    var bodylessRequest = new HttpRequestMessage(new HttpMethod("PROPFIND"), currentUrl);
                    bodylessRequest.Headers.Add("Depth", "1");
                    if (WebDavHrefPolicy.IsSameOrigin(accountOrigin, currentUrl))
                        AddBasicAuth(bodylessRequest, username, password);

                    var bodylessResponse = await HttpClient.SendAsync(bodylessRequest, ct);
                    var bodylessContent = await bodylessResponse.Content.ReadAsStringAsync(ct);
                    return (bodylessResponse, bodylessContent, currentUrl);
                }

                var contentString = await response.Content.ReadAsStringAsync(ct);
                return (response, contentString, currentUrl);
            }

            throw new Exception("Too many HTTP redirects.");
        }
        finally
        {
            semaphore.Release();
        }
    }

    public async Task<List<string>> ListImageIdentifiersAsync(FolderSource folderSource, CancellationToken ct = default)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(folderSource.PathOrUrl))
        {
            _logger.LogWarning("WebDAV listing skipped for folder {Name} — no URL configured", folderSource.Name);
            return result;
        }

        var username = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedUsername) ?? string.Empty;
        var password = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedPasswordOrToken) ?? string.Empty;

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resultSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Declared outside the try so the outcome can be reported after the scan unwinds.
        ExceptionDispatchInfo? failure = null;
        try
        {
            await ScanWebDavDirectoryRecursiveAsync(folderSource, NormalizeWebDavUrl(folderSource.PathOrUrl), result, visited, resultSet, currentDepth: 0, maxDepth: AppConstants.MaxWebDavRecursionDepth, username, password, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Previously swallowed here, which turned every listing failure into an empty list and
            // left the cache refill with nothing to download and nothing in the log to explain it.
            failure = ExceptionDispatchInfo.Capture(ex);
        }

        _logger.LogInformation("WebDAV listing — folder: {Name}, url: {Url}, images: {Count}, directories visited: {Visited}",
            folderSource.Name, Screen_Painter.Services.Logging.LogRedactor.Url(folderSource.PathOrUrl), result.Count, visited.Count);

        if (failure != null)
        {
            _logger.LogWarning(failure.SourceException, "WebDAV listing failed — folder: {Name}, url: {Url}, images recovered before the failure: {Count}",
                folderSource.Name, Screen_Painter.Services.Logging.LogRedactor.Url(folderSource.PathOrUrl), result.Count);
        }

        return result;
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

            var username = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedUsername) ?? string.Empty;
            var password = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedPasswordOrToken) ?? string.Empty;

            var (response, xmlContent, finalUrl) = await SendWebDavPropfindAsync(targetUrl, GetAccountOrigin(folderSource), username, password, ct);
            using (response)
            {
                if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.MultiStatus)
                    return listing;
            }

            ct.ThrowIfCancellationRequested();

            var doc = ParseWebDavXml(xmlContent);
            var responseNodes = doc.Descendants().Where(x => x.Name.LocalName.Equals("response", StringComparison.OrdinalIgnoreCase));

            var imageSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var folderSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var resp in responseNodes)
            {
                var hrefNode = resp.Descendants().FirstOrDefault(x => x.Name.LocalName.Equals("href", StringComparison.OrdinalIgnoreCase));
                var href = hrefNode?.Value;
                if (string.IsNullOrEmpty(href)) continue;

                // An href outside the account's origin is not a picture this account owns.
                var fullUri = WebDavHrefPolicy.Resolve(GetAccountOrigin(folderSource), finalUrl, href)?.ToString();
                if (fullUri is null) continue;

                bool isCollection = resp.Descendants().Any(x => x.Name.LocalName.Equals("collection", StringComparison.OrdinalIgnoreCase));

                if (isCollection)
                {
                    if (!string.Equals(fullUri.TrimEnd('/'), finalUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) && folderSet.Add(fullUri))
                    {
                        listing.Subfolders.Add(fullUri);
                    }
                }
                else
                {
                    var cleanPath = Uri.UnescapeDataString(new Uri(fullUri).AbsolutePath);
                    var ext = Path.GetExtension(cleanPath).ToLowerInvariant();
                    if (ImageExtensions.Valid.Contains(ext) && imageSet.Add(fullUri))
                    {
                        DateTime? lastModifiedUtc = null;
                        var lastModifiedNode = resp.Descendants().FirstOrDefault(x => x.Name.LocalName.Equals("getlastmodified", StringComparison.OrdinalIgnoreCase));
                        if (!string.IsNullOrEmpty(lastModifiedNode?.Value) &&
                            DateTimeOffset.TryParse(lastModifiedNode.Value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
                        {
                            lastModifiedUtc = parsed.UtcDateTime;
                        }

                        listing.Images.Add(new WebDavImageEntry { Url = fullUri, LastModifiedUtc = lastModifiedUtc });
                    }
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
            // Suppress
        }

        return listing;
    }

    private async Task ScanWebDavDirectoryRecursiveAsync(
        FolderSource folderSource,
        string currentUrl,
        List<string> resultList,
        HashSet<string> visitedUrls,
        HashSet<string> resultSet,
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
            var (response, xmlContent, finalUrl) = await SendWebDavPropfindAsync(currentUrl, GetAccountOrigin(folderSource), username, password, ct);
            using (response)
            {
                if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.MultiStatus)
                {
                    // The whole subtree is abandoned here. Logged, because this is the exact point
                    // where a stale credential or an expired session used to produce an empty
                    // folder listing that nothing anywhere reported.
                    if (currentDepth == 0)
                    {
                        _logger.LogWarning("WebDAV list failed — HTTP {Status} {Reason} at {Url}",
                            (int)response.StatusCode, response.ReasonPhrase, finalUrl);
                    }
                    else
                    {
                        _logger.LogWarning("WebDAV list skipped subfolder — HTTP {Status} {Reason} at {Url}",
                            (int)response.StatusCode, response.ReasonPhrase, finalUrl);
                    }

                    return;
                }
            }

            var doc = ParseWebDavXml(xmlContent);
            var responseNodes = doc.Descendants().Where(x => x.Name.LocalName.Equals("response", StringComparison.OrdinalIgnoreCase));

            var subfolderUrls = new List<string>();

            foreach (var resp in responseNodes)
            {
                var hrefNode = resp.Descendants().FirstOrDefault(x => x.Name.LocalName.Equals("href", StringComparison.OrdinalIgnoreCase));
                var href = hrefNode?.Value;
                if (string.IsNullOrEmpty(href)) continue;

                // An href outside the account's origin is not a picture this account owns.
                var fullUri = WebDavHrefPolicy.Resolve(GetAccountOrigin(folderSource), finalUrl, href)?.ToString();
                if (fullUri is null) continue;

                bool isCollection = resp.Descendants().Any(x => x.Name.LocalName.Equals("collection", StringComparison.OrdinalIgnoreCase));

                if (isCollection)
                {
                    if (!string.Equals(fullUri.TrimEnd('/'), finalUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                    {
                        subfolderUrls.Add(fullUri);
                    }
                }
                else
                {
                    var cleanPath = Uri.UnescapeDataString(new Uri(fullUri).AbsolutePath);
                    var ext = Path.GetExtension(cleanPath).ToLowerInvariant();
                    if (ImageExtensions.Valid.Contains(ext))
                    {
                        if (resultSet.Add(fullUri))
                        {
                            resultList.Add(fullUri);
                        }
                    }
                }
            }

            foreach (var subUrl in subfolderUrls)
            {
                await ScanWebDavDirectoryRecursiveAsync(folderSource, subUrl, resultList, visitedUrls, resultSet, currentDepth + 1, maxDepth, username, password, ct);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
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
            var username = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedUsername) ?? string.Empty;
            var password = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedPasswordOrToken) ?? string.Empty;

            var (response, xmlContent, finalUrl) = await SendWebDavPropfindAsync(targetUrl, GetAccountOrigin(folderSource), username, password, CancellationToken.None);
            using (response)
            {
                if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.MultiStatus)
                    return result;
            }

            var doc = ParseWebDavXml(xmlContent);
            var responseNodes = doc.Descendants().Where(x => x.Name.LocalName.Equals("response", StringComparison.OrdinalIgnoreCase));

            foreach (var resp in responseNodes)
            {
                var hrefNode = resp.Descendants().FirstOrDefault(x => x.Name.LocalName.Equals("href", StringComparison.OrdinalIgnoreCase));
                var href = hrefNode?.Value;

                bool isCollection = resp.Descendants().Any(x => x.Name.LocalName.Equals("collection", StringComparison.OrdinalIgnoreCase));

                if (isCollection && !string.IsNullOrEmpty(href))
                {
                    var fullUri = WebDavHrefPolicy.Resolve(GetAccountOrigin(folderSource), finalUrl, href)?.ToString();
                    if (fullUri is null) continue;

                    if (!string.Equals(fullUri.TrimEnd('/'), targetUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                    {
                        if (!result.Contains(fullUri))
                        {
                            result.Add(fullUri);
                        }
                    }
                }
            }
        }
        catch
        {
            // Suppress
        }

        return result;
    }

    public async Task<Stream?> DownloadImageStreamAsync(FolderSource folderSource, string imageIdentifier, CancellationToken ct = default)
    {
        var semaphore = GetServerSemaphore(imageIdentifier);
        await semaphore.WaitAsync(ct);

        // True while this method owns a slot on the per-server semaphore. Ownership moves to the
        // returned stream once the body starts, and is given up around a retry backoff so another
        // download to the same server is not stuck behind a request that is not even on the wire.
        bool semaphoreHeld = true;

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

            // The identifier came from a listing, so its host is server-chosen. Fetching a foreign
            // one would hand this account's Basic credentials to whatever host the listing named.
            if (!WebDavHrefPolicy.IsSameOrigin(accountOrigin, imageIdentifier))
            {
                _logger.LogWarning("Refused WebDAV download outside the account's origin — {Url}", imageIdentifier);
                return null;
            }

            var username = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedUsername) ?? string.Empty;
            var password = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedPasswordOrToken) ?? string.Empty;

            string currentUrl = imageIdentifier;
            int maxRedirects = AppConstants.MaxHttpRedirects;
            int redirects = 0;
            int retries = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                // A request that has been sent cannot be sent again, so every attempt gets a new one.
                using var request = new HttpRequestMessage(HttpMethod.Get, currentUrl);
                // Only forward Basic auth within the account's own origin.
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
                    // A request that never produced a response — a dropped pooled connection or a
                    // timeout — is worth repeating, but only within its own small budget. Redirects
                    // have theirs, so a redirect loop cannot eat the retries as well.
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

                if (response.StatusCode == HttpStatusCode.MovedPermanently ||
                    response.StatusCode == HttpStatusCode.Found ||
                    response.StatusCode == HttpStatusCode.SeeOther ||
                    response.StatusCode == HttpStatusCode.TemporaryRedirect ||
                    (int)response.StatusCode == 308)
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
                    currentUrl = new Uri(new Uri(currentUrl), loc).ToString();

                    if (!WebDavHrefPolicy.IsSameOrigin(accountOrigin, currentUrl))
                    {
                        _logger.LogWarning("Refused WebDAV redirect outside the account's origin — {Url}", currentUrl);
                        return null;
                    }

                    continue;
                }

                if (response.IsSuccessStatusCode)
                {
                    // The response is handed to the caller owned by the stream, so disposing the
                    // stream releases the connection. Returning the bare content stream left the
                    // HttpResponseMessage alive for the life of the process, pinning a pooled
                    // connection per download until the server aborted it.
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

                    // The body is transferred after this method returns, so the per-server slot
                    // travels with the stream and is released when the caller disposes it.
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
                    // Body is optional context; the status code alone is already diagnostic.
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
            // Never silent again: a timeout, a transport abort and a malformed URL all land here,
            // and all three used to leave the caller with a null and the log with nothing.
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

    /// <summary>
    /// First line of an error response, shortened. Servers answer a failed WebDAV GET with an HTML
    /// or XML error page, and its opening words are what separate a rate limit from a bad path.
    /// </summary>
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
    /// Keeps the owning response alive until the caller is finished with the body, then disposes it.
    /// It also owns the per-server semaphore slot the download was started with: the slot must stay
    /// held for the whole body transfer, and only this type knows when the caller is done with it.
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
                    // Released even when disposal throws: a lost slot would silently shrink this
                    // server's download concurrency for the rest of the process's life.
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
