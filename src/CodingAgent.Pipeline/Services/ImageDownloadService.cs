using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using CodingAgent.Pipeline.Models;
using Microsoft.Extensions.Logging;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Downloads images referenced in issues/PRs with SSRF protection, budget enforcement,
/// content validation, and manual redirect handling.
/// </summary>
public sealed class ImageDownloadService : IDisposable
{
    private static readonly HashSet<string> AllowedContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", JpegMimeType, WebpMimeType, "image/gif"
    };

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif"
    };

    private static readonly Dictionary<string, string> ContentTypeToExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/png"] = ".png",
        [JpegMimeType] = ".jpg",
        [WebpMimeType] = ".webp",
        ["image/gif"] = ".gif"
    };

    private static readonly Dictionary<string, byte[]> MagicBytesMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/png"] = [0x89, 0x50, 0x4E, 0x47],
        [JpegMimeType] = [0xFF, 0xD8, 0xFF],
        ["image/gif"] = [0x47, 0x49, 0x46, 0x38],
        [WebpMimeType] = [0x52, 0x49, 0x46, 0x46] // "RIFF" prefix
    };

    private const int MaxRedirects = 3;
    private const int MaxConcurrency = 3;
    private const int ThroughputWindowSeconds = 5;
    private const int MinBytesPerSecond = 1024;
    private const int MaxDimension = 8192;
    private const int MinDimension = 32;
    private const string JpegMimeType = "image/jpeg";
    private const string WebpMimeType = "image/webp";

    private readonly HttpClient _httpClient;
    private readonly ILogger? _logger;

    public ImageDownloadService(
        HttpMessageHandler? handler = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? dnsResolver = null,
        ILogger? logger = null)
    {
        _logger = logger;

        if (handler is not null)
        {
            _httpClient = new HttpClient(handler, disposeHandler: false);
        }
        else
        {
            var ssrfHandler = SsrfGuard.CreateHandler(dnsResolver);
            _httpClient = new HttpClient(ssrfHandler, disposeHandler: true);
        }
    }

    public async Task<IReadOnlyList<DownloadedImage>> DownloadAllAsync(
        IReadOnlyList<ImageReference> images,
        string targetDirectory,
        string authToken,
        string? gitlabApiUrl,
        string? gitlabProjectId,
        PipelineConfiguration config,
        CancellationToken ct)
    {
        if (!config.EnableIssueImageExtraction)
            return [];

        if (images.Count == 0)
            return [];

        // Limit input to MaxIssueImages
        var imagesToProcess = images.Count > config.MaxIssueImages
            ? images.Take(config.MaxIssueImages).ToList()
            : images;

        var results = new List<DownloadedImage>();
        var budget = new ByteBudget();

        using var semaphore = new SemaphoreSlim(MaxConcurrency);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(config.TotalImageDownloadTimeoutSeconds));

        var tasks = imagesToProcess.Select(async imageRef =>
        {
            await semaphore.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            try
            {
                // Check total budget before starting
                if (budget.TotalBytes >= config.MaxTotalImageSizeBytes)
                    return null;

                var result = await DownloadSingleAsync(
                    new ImageDownloadContext(imageRef, targetDirectory, authToken, gitlabApiUrl, gitlabProjectId,
                        config, budget),
                    timeoutCts.Token).ConfigureAwait(false);
                return result;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to download image {Url}", imageRef.Url);
                return null;
            }
            finally
            {
                semaphore.Release();
            }
        });

        var downloadResults = await Task.WhenAll(tasks).ConfigureAwait(false);

        results.AddRange(downloadResults.Where(result => result is not null)!);

        return results;
    }

    private async Task<DownloadedImage?> DownloadSingleAsync(
        ImageDownloadContext ctx,
        CancellationToken ct)
    {
        var imageRef = ctx.ImageRef;
        var config = ctx.Config;
        var budget = ctx.Budget;
        var url = ResolveUrl(imageRef.Url, ctx.GitlabApiUrl, ctx.GitlabProjectId);
        if (url is null)
            return null;

        // Scheme validation: https only
        if (!string.Equals(url.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug("Skipping non-HTTPS URL: {Url}", imageRef.Url);
            return null;
        }

        // Manual redirect following with auth stripping on cross-origin
        var (response, finalUrl) = await FollowRedirectsAsync(imageRef, url, ctx.AuthToken, ct);
        if (response is null)
            return null;

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                return null;

            if (finalUrl is null)
                return null;

            var contentType = response.Content.Headers.ContentType?.MediaType;
            var finalExtension = ValidateAndResolveExtension(contentType, finalUrl, imageRef);
            if (finalExtension is null)
                return null;

            var filename = $"{Guid.NewGuid():N}{finalExtension}";
            var filePath = Path.Combine(ctx.TargetDirectory, filename);

            // Per-image size pre-check via Content-Length header (before downloading)
            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength.HasValue && contentLength.Value > config.MaxImageSizeBytes)
            {
                if (_logger?.IsEnabled(LogLevel.Debug) == true)
                    _logger.LogDebug("Per-image size exceeded via Content-Length for {Url}: {Bytes} bytes", imageRef.Url, contentLength.Value);
                return null;
            }

            var bytesDownloaded = await StreamWithBudgetAsync(response, imageRef, filePath, config, ct);
            if (bytesDownloaded == 0)
            {
                TryDeleteFile(filePath);
                return null;
            }

            return PostDownloadValidate(filePath, filename, imageRef, contentType!, bytesDownloaded, budget, config);
        }
    }

    /// <summary>
    /// Follows HTTP redirects up to MaxRedirects, stripping auth on cross-origin redirects.
    /// Returns the final non-redirect response and final URI, or (null, null) on failure.
    /// </summary>
    private async Task<(HttpResponseMessage? response, Uri? finalUrl)> FollowRedirectsAsync(
        ImageReference imageRef, Uri startUrl, string authToken, CancellationToken ct)
    {
        var currentUrl = startUrl;
        var isGitLabRelative = imageRef.Url.StartsWith('/');
        var stripAuth = false;

        for (var redirectCount = 0; redirectCount <= MaxRedirects; redirectCount++)
        {
            if (redirectCount == MaxRedirects)
            {
                if (_logger?.IsEnabled(LogLevel.Debug) == true)
                    _logger.LogDebug("Max redirects exceeded for {Url}", imageRef.Url);
                return (null, null);
            }

            var response = await SendRedirectRequestAsync(currentUrl, authToken, stripAuth, isGitLabRelative, ct);
            if (response is null) return (null, null);

            if (!IsRedirect(response.StatusCode))
                return (response, currentUrl);

            var (nextUrl, abort) = ProcessRedirectLocation(response, currentUrl, ref stripAuth);
            response.Dispose();

            if (abort || nextUrl is null) return (null, null);
            currentUrl = nextUrl;
        }

        return (null, null);
    }

    private async Task<HttpResponseMessage?> SendRedirectRequestAsync(
        Uri url, string authToken, bool stripAuth, bool isGitLabRelative, CancellationToken ct)
    {
        // Note: HttpRequestMessage is disposed via `using var` when this method exits, which happens after
        // SendAsync completes. In the original code the request was scoped to the loop body but disposed
        // before the response was inspected. The refactored version relies on HttpClient.SendAsync not needing
        // the request object alive after completion (safe with the default HttpClientHandler), but this is an
        // implicit behavioral coupling worth noting if the HttpClient configuration changes.
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!stripAuth)
            ApplyAuthHeaders(request, url, authToken, isGitLabRelative);

        try
        {
            return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug(ex, "HTTP request failed for {Url}", url);
            return null;
        }
    }

    private (Uri? nextUrl, bool abort) ProcessRedirectLocation(
        HttpResponseMessage response, Uri currentUrl, ref bool stripAuth)
    {
        var location = response.Headers.Location;
        if (location is null) return (null, true);

        var redirectUri = location.IsAbsoluteUri ? location : new Uri(currentUrl, location);

        if (!string.Equals(redirectUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug("Redirect to non-HTTPS blocked: {Url}", redirectUri);
            return (null, true);
        }

        if (!IsSameOrigin(currentUrl, redirectUri))
            stripAuth = true;

        return (redirectUri, false);
    }

    /// <summary>
    /// Validates Content-Type and extension consistency, returns the final extension to use,
    /// or null if validation fails.
    /// </summary>
    private string? ValidateAndResolveExtension(string? contentType, Uri finalUrl, ImageReference imageRef)
    {
        if (contentType is null || !AllowedContentTypes.Contains(contentType))
        {
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug("Invalid content type {ContentType} for {Url}", contentType, imageRef.Url);
            return null;
        }

        var urlExtension = GetUrlExtension(finalUrl);
        var expectedExtension = ContentTypeToExtension.GetValueOrDefault(contentType);

        if (urlExtension is not null && expectedExtension is not null && !ExtensionMatchesContentType(urlExtension, contentType))
        {
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug("Extension/Content-Type mismatch: ext={Ext}, ct={CT}", urlExtension, contentType);
            return null;
        }

        var finalExtension = urlExtension ?? expectedExtension ?? ".png";
        if (!AllowedExtensions.Contains(finalExtension))
        {
            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                _logger.LogDebug("Disallowed extension {Ext}", finalExtension);
            return null;
        }

        return finalExtension;
    }

    /// <summary>
    /// Streams response content to a file with per-image size cap and throughput detection.
    /// Returns the bytes of a complete download, or 0 when the body is empty or the download was aborted
    /// (too large or too slow). The caller deletes the file when the result is 0, so a partial image is never kept.
    /// </summary>
    private async Task<long> StreamWithBudgetAsync(
        HttpResponseMessage response,
        ImageReference imageRef,
        string filePath,
        PipelineConfiguration config,
        CancellationToken ct)
    {
        long bytesDownloaded = 0;
        try
        {
            await using var contentStream = await GetDecompressedStream(response).ConfigureAwait(false);
            await using var fileStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, useAsync: true);

            var buffer = new byte[8192];
            var throughput = new ThroughputWindow();

            while (true)
            {
                var read = await contentStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0)
                    break;

                bytesDownloaded += read;

                if (bytesDownloaded > config.MaxImageSizeBytes)
                {
                    if (_logger?.IsEnabled(LogLevel.Debug) == true)
                        _logger.LogDebug("Per-image size exceeded during streaming for {Url}: {Bytes} bytes", imageRef.Url, bytesDownloaded);
                    return 0;
                }

                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

                if (throughput.AddRead(read) is { } bytesPerSecond)
                {
                    if (_logger?.IsEnabled(LogLevel.Debug) == true)
                        _logger.LogDebug("Throughput below floor for {Url}: {Bps} B/s", imageRef.Url, bytesPerSecond);
                    return 0;
                }
            }
        }
        catch (Exception) when (File.Exists(filePath))
        {
            TryDeleteFile(filePath);
            throw;
        }

        return bytesDownloaded;
    }

    /// <summary>Measures one download in windows of <see cref="ThroughputWindowSeconds"/>.</summary>
    private sealed class ThroughputWindow
    {
        private long _start = Environment.TickCount64;
        private long _bytes;

        /// <summary>
        /// Adds the bytes of one read. Returns the bytes per second when a window ended below
        /// <see cref="MinBytesPerSecond"/>; otherwise null.
        /// </summary>
        public double? AddRead(int bytes)
        {
            _bytes += bytes;
            var elapsed = Environment.TickCount64 - _start;
            if (elapsed < ThroughputWindowSeconds * 1000)
                return null;

            var bytesPerSecond = _bytes * 1000.0 / elapsed;
            _start = Environment.TickCount64;
            _bytes = 0;
            return bytesPerSecond < MinBytesPerSecond ? bytesPerSecond : null;
        }
    }

    /// <summary>
    /// Validates magic bytes, dimensions, and budget after download.
    /// Returns the completed DownloadedImage on success, null if any check fails (cleans up file).
    /// </summary>
    private DownloadedImage? PostDownloadValidate(
        string filePath,
        string filename,
        ImageReference imageRef,
        string contentType,
        long bytesDownloaded,
        ByteBudget budget,
        PipelineConfiguration config)
    {
        var downloadSucceeded = false;
        try
        {
            if (!ValidateMagicBytes(filePath, contentType))
            {
                if (_logger?.IsEnabled(LogLevel.Debug) == true)
                    _logger.LogDebug("Magic bytes mismatch for {Url}", imageRef.Url);
                return null;
            }

            if (!budget.TryReserve(bytesDownloaded, config.MaxTotalImageSizeBytes))
            {
                if (_logger?.IsEnabled(LogLevel.Debug) == true)
                    _logger.LogDebug("Total budget would be exceeded for {Url}", imageRef.Url);
                return null;
            }

            if (!ValidateDimensions(filePath))
            {
                if (_logger?.IsEnabled(LogLevel.Debug) == true)
                    _logger.LogDebug("Dimension validation failed for {Url}", imageRef.Url);
                return null;
            }

            downloadSucceeded = true;
            return new DownloadedImage
            {
                LocalPath = filePath,
                LocalFilename = filename,
                Reference = imageRef,
                FileSizeBytes = bytesDownloaded,
                MimeType = contentType
            };
        }
        finally
        {
            if (!downloadSucceeded)
                TryDeleteFile(filePath);
        }
    }

    private static Uri? ResolveUrl(string rawUrl, string? gitlabApiUrl, string? gitlabProjectId)
    {
        // GitLab relative URL: /uploads/{secret}/{filename}
        if (rawUrl.StartsWith('/') && gitlabApiUrl is not null && gitlabProjectId is not null)
        {
            // The stored address is the server's; some connections carry the API path already.
            var baseUrl = gitlabApiUrl.TrimEnd('/');
            if (!baseUrl.EndsWith("/api/v4", StringComparison.OrdinalIgnoreCase))
                baseUrl += "/api/v4";

            // Construct: {server}/api/v4/projects/{id}/uploads/{secret}/{filename}
            var projectUrl = $"{baseUrl}/projects/{gitlabProjectId}";
            return Uri.TryCreate($"{projectUrl}/uploads/", UriKind.Absolute, out var uploads)
                && Uri.TryCreate(projectUrl + rawUrl, UriKind.Absolute, out var uri)
                && IsBelow(uploads, uri)
                    ? uri
                    : null;
        }

        return Uri.TryCreate(rawUrl, UriKind.Absolute, out var absoluteUri) ? absoluteUri : null;
    }

    /// <summary>
    /// Compares the paths as they are requested, after Uri resolved them. Uri keeps an encoded separator;
    /// an upload address has none, so a path with one does not count as below the folder.
    /// </summary>
    private static bool IsBelow(Uri folder, Uri url)
    {
        var path = url.AbsolutePath;
        return path.StartsWith(folder.AbsolutePath, StringComparison.Ordinal)
            && !path.Contains("%2F", StringComparison.OrdinalIgnoreCase)
            && !path.Contains("%5C", StringComparison.OrdinalIgnoreCase);
    }

    private static void ApplyAuthHeaders(HttpRequestMessage request, Uri url, string authToken, bool isGitLabRelative)
    {
        if (isGitLabRelative)
        {
            // GitLab: PRIVATE-TOKEN header
            request.Headers.TryAddWithoutValidation("PRIVATE-TOKEN", authToken);
            return;
        }

        if (IsGitHubHost(url))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
        }
        // Non-GitHub, non-GitLab hosts: no auth
    }

    private static bool IsGitHubHost(Uri url)
    {
        var host = url.Host;
        return string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSameOrigin(Uri a, Uri b)
    {
        return string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
               a.Port == b.Port &&
               string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRedirect(HttpStatusCode statusCode)
    {
        return statusCode is HttpStatusCode.Moved or HttpStatusCode.Found or
            HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or
            (HttpStatusCode)308;
    }

    private static string? GetUrlExtension(Uri url)
    {
        var path = url.AbsolutePath;
        var lastSegment = path.Split('/').LastOrDefault() ?? string.Empty;

        var dotIndex = lastSegment.LastIndexOf('.');
        if (dotIndex < 0)
            return null;

        var ext = lastSegment[dotIndex..];
        // Remove anything after the extension that's not alphanumeric
        var cleanExt = new string(ext.TakeWhile(c => c == '.' || char.IsLetterOrDigit(c)).ToArray());

        return AllowedExtensions.Contains(cleanExt) ? cleanExt : null;
    }

    private static bool ExtensionMatchesContentType(string extension, string contentType)
    {
        var expectedExt = ContentTypeToExtension.GetValueOrDefault(contentType);
        if (expectedExt is null)
            return false;

        // .jpg and .jpeg both map to image/jpeg
        if (contentType.Equals(JpegMimeType, StringComparison.OrdinalIgnoreCase))
        {
            return extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
        }

        return extension.Equals(expectedExt, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<Stream> GetDecompressedStream(HttpResponseMessage response)
    {
        var contentEncoding = response.Content.Headers.ContentEncoding;
        var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);

        if (contentEncoding.Contains("gzip"))
            return new GZipStream(stream, CompressionMode.Decompress);
        if (contentEncoding.Contains("deflate"))
            return new DeflateStream(stream, CompressionMode.Decompress);

        return stream;
    }

    /// <summary>
    /// Validates that file magic bytes match the claimed Content-Type.
    /// </summary>
    public static bool ValidateMagicBytes(string filePath, string contentType)
    {
        if (!MagicBytesMap.TryGetValue(contentType, out var expected))
            return false;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < expected.Length)
                return false;

            // For WebP, also check bytes 8-11 for "WEBP"
            if (contentType.Equals(WebpMimeType, StringComparison.OrdinalIgnoreCase))
            {
                if (fs.Length < 12)
                    return false;
                var header = new byte[12];
                var read = fs.Read(header, 0, 12);
                if (read < 12)
                    return false;
                // Check "RIFF" prefix
                if (!header.AsSpan(0, 4).SequenceEqual(expected))
                    return false;
                // Check "WEBP" at offset 8
                return header[8] == (byte)'W' && header[9] == (byte)'E' &&
                       header[10] == (byte)'B' && header[11] == (byte)'P';
            }

            var buffer = new byte[expected.Length];
            var bytesRead = fs.Read(buffer, 0, expected.Length);
            if (bytesRead < expected.Length)
                return false;

            return buffer.AsSpan(0, expected.Length).SequenceEqual(expected);
        }
        catch
        {
            return false;
        }
    }

    private bool ValidateDimensions(string filePath)
    {
        try
        {
            using var image = NetVips.Image.NewFromFile(filePath, access: NetVips.Enums.Access.Sequential);
            var width = image.Width;
            var height = image.Height;

            if (width > MaxDimension || height > MaxDimension)
            {
                if (_logger?.IsEnabled(LogLevel.Debug) == true)
                    _logger.LogDebug("Image too large: {W}x{H}", width, height);
                return false;
            }

            if (width < MinDimension || height < MinDimension)
            {
                if (_logger?.IsEnabled(LogLevel.Debug) == true)
                    _logger.LogDebug("Image too small: {W}x{H}", width, height);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            // Graceful degradation: if NetVips can't read the image, allow it through
            _logger?.LogDebug(ex, "NetVips dimension validation failed, allowing image through");
            return true;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch { /* best-effort cleanup */ }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
        GC.SuppressFinalize(this);
    }
}
