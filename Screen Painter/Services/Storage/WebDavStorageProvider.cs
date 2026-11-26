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

public class WebDavStorageProvider : IStorageProvider
{
    private readonly ISecureStorageService _secureStorage;

    /// <summary>
    /// Every failure below used to be swallowed into an empty list or a null stream, which left the
    /// cache refill with nothing to download and nothing in the log to explain why. The provider is
    /// constructed through DI, so it can report through the same file log as everything else.
    /// </summary>
    private readonly ILogger<WebDavStorageProvider> _logger;

    /// <summary>
    /// How long a folder's image index is reused before the tree is walked again. A refill used to
    /// re-run a full recursive PROPFIND per folder on every rotation — dozens of requests to answer
    /// a question whose answer changes when a person adds a picture to a folder. Six hours is the
    /// trade from the audit: new pictures appear within a day's worth of rotations, and the server
    /// stops being asked the same thing over and over.
    /// </summary>
    private static readonly TimeSpan ImageIndexTtl = TimeSpan.FromHours(6);

    /// <summary>Bound on the cached indexes; each one holds a folder's whole identifier list.</summary>
    private const int MaxImageIndexCacheEntries = 16;

    /// <summary>
    /// Per-folder image index, keyed by folder id and normalized root URL. Instance-scoped: the
    /// provider is a DI singleton, so every refill shares it, and a test that builds its own
    /// provider starts cold.
    /// </summary>
    private readonly ConcurrentDictionary<string, ImageIndex> _imageIndexCache = new(StringComparer.Ordinal);

    private sealed class ImageIndex
    {
        public List<string> Identifiers { get; init; } = new();
        public DateTime ExpiresUtc { get; init; }
    }

    private static readonly HttpClient HttpClient;

    /// <summary>
    /// Downloads get their own client. The shared one is capped by
    /// <see cref="AppConstants.HttpRequestTimeoutSeconds"/> (30s), which — with
    /// HttpCompletionOption.ResponseHeadersRead — covers the whole body transfer, so a slow phone
    /// link truncates a perfectly good download and the caller only ever saw a silent null.
    /// </summary>
    private static readonly HttpClient DownloadHttpClient;

    /// <summary>
    /// Total-size guard for one PROPFIND body. This is no longer a memory bound: the body is parsed
    /// as it arrives, one entry at a time, so the ceiling only stops a server from streaming an
    /// endless listing; a large library no longer has to fit in a string and an XML tree.
    /// </summary>
    private const long MaxPropfindCharacters = 64L * 1024 * 1024;

    /// <summary>One <c>&lt;d:response&gt;</c> from a PROPFIND multistatus body.</summary>
    private sealed class PropfindEntry
    {
        public string Href { get; init; } = string.Empty;
        public bool IsCollection { get; init; }
        public DateTime? LastModifiedUtc { get; init; }
    }

    /// <summary>
    /// One PROPFIND with its body already parsed. The body is consumed while the per-server
    /// concurrency slot is held — a listing still counts as one in-flight request for the whole
    /// transfer — but nothing buffers the document as a string any more.
    /// </summary>
    private sealed class PropfindResult
    {
        public HttpStatusCode StatusCode { get; init; }
        public string ReasonPhrase { get; init; } = string.Empty;
        public string FinalUrl { get; init; } = string.Empty;
        public List<PropfindEntry> Entries { get; init; } = new();

        /// <summary>Set when the status was fine but the body could not be read as XML.</summary>
        public string? XmlError { get; init; }

        public bool IsSuccess => (int)StatusCode is >= 200 and < 300;
    }

    /// <summary>
    /// Parses a PROPFIND multistatus straight off the response stream and returns one entry per
    /// <c>&lt;d:response&gt;</c>. The whole document used to be buffered as a string and then built
    /// into an <c>XDocument</c> — two copies of a listing that can be tens of megabytes on a large
    /// library. Only the element being read is materialised here.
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

    /// <summary>
    /// Collects the text of the element the reader is currently on, leaving the reader on its end
    /// tag so the outer loop still sees the boundary of the enclosing element. The streaming reader
    /// has no <c>XElement</c> to hand back, and reading the content element-by-element is what keeps
    /// memory flat while a multistatus body is enumerated.
    /// </summary>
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
            var username = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedUsername) ?? string.Empty;
            var password = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedPasswordOrToken) ?? string.Empty;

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

            foreach (var entry in responseEntries)
            {
                var href = entry.Href;
                if (string.IsNullOrEmpty(href)) continue;

                // An href outside the account's origin is not a picture this account owns.
                var fullUri = WebDavHrefPolicy.Resolve(GetAccountOrigin(folderSource), propfind.FinalUrl, href)?.ToString();
                if (fullUri is null) continue;
                var cleanPath = Uri.UnescapeDataString(new Uri(fullUri).AbsolutePath);
                var ext = Path.GetExtension(cleanPath).ToLowerInvariant();

                bool isCollection = entry.IsCollection;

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

                    // Only forward Basic auth to the same origin. A cross-origin
                    // redirect must not receive our credentials.
                    if (WebDavHrefPolicy.IsSameOrigin(accountOrigin, currentUrl))
                        AddBasicAuth(request, username, password);

                    // ResponseHeadersRead is what makes the streaming below real: with the default
                    // completion option HttpClient buffers the whole response before returning, so
                    // the listing would still be held in memory as one block before parsing began.
                    response = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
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

    /// <summary>
    /// Reads one PROPFIND response to the end while the caller still holds the server's concurrency
    /// slot, then disposes it. A non-2xx status is not parsed: the body of a rejected request is not
    /// a listing, and the callers only report the status.
    /// </summary>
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
                // A body that is not XML is reported rather than thrown: the diagnostic paths have to
                // show what the server actually answered instead of failing the entire scan quietly.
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

    public async Task<List<string>> ListImageIdentifiersAsync(FolderSource folderSource, CancellationToken ct = default)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(folderSource.PathOrUrl))
        {
            _logger.LogWarning("WebDAV listing skipped for folder {Name} — no URL configured", folderSource.Name);
            return result;
        }

        var indexKey = GetImageIndexKey(folderSource);
        if (_imageIndexCache.TryGetValue(indexKey, out var cachedIndex) && cachedIndex.ExpiresUtc > DateTime.UtcNow)
        {
            // Serving the cached index is the whole point of PERF-01: the refill asks for the same
            // folder every time, and the previous scan is still what a fresh one would find.
            _logger.LogInformation("WebDAV listing served from the folder index — folder: {Name}, images: {Count}, expires: {Expires:HH:mm} UTC",
                folderSource.Name, cachedIndex.Identifiers.Count, cachedIndex.ExpiresUtc);
            return new List<string>(cachedIndex.Identifiers);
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

        // Only a complete, non-empty walk is worth remembering. Caching an empty or partial result
        // would hide pictures added after a transient failure for the whole TTL.
        if (failure == null && result.Count > 0)
            StoreImageIndex(indexKey, result);

        return result;
    }

    private static string GetImageIndexKey(FolderSource folderSource)
        => string.IsNullOrEmpty(folderSource.Id)
            ? NormalizeWebDavUrl(folderSource.PathOrUrl)
            : folderSource.Id + "|" + NormalizeWebDavUrl(folderSource.PathOrUrl);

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

        // Drop expired indexes first; if the cap is still exceeded, drop whichever remain until it
        // is back under it. A missed index only costs one more scan.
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

            var username = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedUsername) ?? string.Empty;
            var password = await _secureStorage.DecryptAndGetAsync(folderSource.EncryptedPasswordOrToken) ?? string.Empty;

            var propfind = await SendWebDavPropfindAsync(targetUrl, GetAccountOrigin(folderSource), username, password, ct);

            if (!propfind.IsSuccess || propfind.XmlError != null)
                return listing;

            ct.ThrowIfCancellationRequested();

            var imageSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var folderSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in propfind.Entries)
            {
                var href = entry.Href;
                if (string.IsNullOrEmpty(href)) continue;

                // An href outside the account's origin is not a picture this account owns.
                var fullUri = WebDavHrefPolicy.Resolve(GetAccountOrigin(folderSource), propfind.FinalUrl, href)?.ToString();
                if (fullUri is null) continue;

                if (entry.IsCollection)
                {
                    if (!string.Equals(fullUri.TrimEnd('/'), propfind.FinalUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) && folderSet.Add(fullUri))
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
                        listing.Images.Add(new WebDavImageEntry
                        {
                            Url = fullUri,
                            LastModifiedUtc = entry.LastModifiedUtc
                        });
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
            var propfind = await SendWebDavPropfindAsync(currentUrl, GetAccountOrigin(folderSource), username, password, ct);

            if (!propfind.IsSuccess)
            {
                // The whole subtree is abandoned here. Logged, because this is the exact point
                // where a stale credential or an expired session used to produce an empty
                // folder listing that nothing anywhere reported.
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
                _logger.LogWarning("WebDAV list skipped directory — unreadable XML at {Url}: {Message}",
                    propfind.FinalUrl, propfind.XmlError);
                return;
            }

            var subfolderUrls = new List<string>();

            foreach (var entry in propfind.Entries)
            {
                var href = entry.Href;
                if (string.IsNullOrEmpty(href)) continue;

                // An href outside the account's origin is not a picture this account owns.
                var fullUri = WebDavHrefPolicy.Resolve(GetAccountOrigin(folderSource), propfind.FinalUrl, href)?.ToString();
                if (fullUri is null) continue;

                if (entry.IsCollection)
                {
                    if (!string.Equals(fullUri.TrimEnd('/'), propfind.FinalUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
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

            var propfind = await SendWebDavPropfindAsync(targetUrl, GetAccountOrigin(folderSource), username, password, CancellationToken.None);

            if (!propfind.IsSuccess || propfind.XmlError != null)
                return result;

            foreach (var entry in propfind.Entries)
            {
                if (!entry.IsCollection || string.IsNullOrEmpty(entry.Href))
                    continue;

                var fullUri = WebDavHrefPolicy.Resolve(GetAccountOrigin(folderSource), propfind.FinalUrl, entry.Href)?.ToString();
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
