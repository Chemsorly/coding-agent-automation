using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.Extensions.Logging;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Unit tests for ImageDownloadService — validates download logic, SSRF,
/// budgets, content validation, redirect handling, and GitLab support.
/// </summary>
[Trait("Feature", "037-issue-image-extraction")]
public class ImageDownloadServiceTests : IDisposable
{
    private readonly string _tempDir;

    public ImageDownloadServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"img-dl-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
        GC.SuppressFinalize(this);
    }

    private static PipelineConfiguration DefaultConfig() => new()
    {
        EnableIssueImageExtraction = true,
        MaxIssueImages = 10,
        MaxImageSizeBytes = 5_242_880,
        MaxTotalImageSizeBytes = 20_971_520,
        TotalImageDownloadTimeoutSeconds = 60,
    };

    private static ImageReference MakeRef(string url) => new()
    {
        Url = url,
        AltText = "test",
        SourceType = ImageSourceType.Body,
        SourceIndex = 0
    };

    private static byte[] PngMagicBytes => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static byte[] JpegMagicBytes => [0xFF, 0xD8, 0xFF, 0xE0];
    private static byte[] GifMagicBytes => [0x47, 0x49, 0x46, 0x38, 0x39, 0x61];

    // ─── Config disabled → empty result ─────────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_ConfigDisabled_ReturnsEmpty()
    {
        var config = DefaultConfig() with { EnableIssueImageExtraction = false };
        var handler = new MockHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK));
        using var service = new ImageDownloadService(handler);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://github.com/img.png")],
            _tempDir, "token", null, null, config, CancellationToken.None);

        result.Should().BeEmpty();
    }

    // ─── Scheme validation ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("http://example.com/image.png")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://example.com/image.png")]
    public async Task DownloadAllAsync_NonHttpsScheme_SkipsImage(string url)
    {
        var handler = new MockHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK));
        using var service = new ImageDownloadService(handler);

        var result = await service.DownloadAllAsync(
            [MakeRef(url)],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
    }

    // ─── Successful download ────────────────────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_ValidPng_ReturnsDownloadedImage()
    {
        var pngContent = CreateMinimalPng();
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(pngContent);
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        using var service = new ImageDownloadService(handler);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://github.com/user-attachments/assets/abc123/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().HaveCount(1);
        result[0].MimeType.Should().Be("image/png");
        result[0].FileSizeBytes.Should().Be(pngContent.Length);
        File.Exists(result[0].LocalPath).Should().BeTrue();
    }

    // ─── Content-Type validation ────────────────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_InvalidContentType_SkipsImage()
    {
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent([0x00, 0x01, 0x02]);
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
            return response;
        });
        using var service = new ImageDownloadService(handler);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
    }

    // ─── Magic bytes mismatch ───────────────────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_MagicBytesMismatch_SkipsImage()
    {
        // Claims PNG content-type but has JPEG magic bytes
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(JpegMagicBytes);
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        using var service = new ImageDownloadService(handler);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
    }

    // ─── Extension vs Content-Type mismatch ─────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_ExtensionContentTypeMismatch_SkipsImage()
    {
        var pngContent = CreateMinimalPng();
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(pngContent);
            // URL says .gif but Content-Type says image/png
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        using var service = new ImageDownloadService(handler);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.gif")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
    }

    // ─── Per-image size budget exceeded ─────────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_PerImageSizeExceeded_SkipsButContinuesOthers()
    {
        var smallPng = CreateMinimalPng();
        var bigContent = new byte[1024]; // "big" content
        Array.Copy(PngMagicBytes, bigContent, PngMagicBytes.Length);

        var callCount = 0;
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (Interlocked.Increment(ref callCount) == 1)
            {
                // First image: exceeds budget
                response.Content = new ByteArrayContent(bigContent);
            }
            else
            {
                // Second image: within budget
                response.Content = new ByteArrayContent(smallPng);
            }
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        var config = DefaultConfig() with { MaxImageSizeBytes = 800 };
        using var service = new ImageDownloadService(handler);

        var images = new[]
        {
            MakeRef("https://example.com/big.png"),
            MakeRef("https://example.com/small.png")
        };
        var result = await service.DownloadAllAsync(
            images, _tempDir, "token", null, null, config, CancellationToken.None);

        // Big one skipped, small one downloaded
        result.Should().HaveCount(1);
    }

    // ─── Total byte budget exceeded ─────────────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_TotalBudgetExceeded_StopsRemaining()
    {
        var pngContent = CreateMinimalPng(); // ~67 bytes
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(pngContent);
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        // Total budget < size of 2 images
        var config = DefaultConfig() with { MaxTotalImageSizeBytes = 50 };
        using var service = new ImageDownloadService(handler);

        var images = new[]
        {
            MakeRef("https://example.com/a.png"),
            MakeRef("https://example.com/b.png")
        };
        var result = await service.DownloadAllAsync(
            images, _tempDir, "token", null, null, config, CancellationToken.None);

        // At most 1 should succeed (first hits budget on second)
        result.Count.Should().BeLessThanOrEqualTo(1);
    }

    // ─── Redirect handling ──────────────────────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_CrossOriginRedirect_StripsAuth()
    {
        string? authHeaderOnRedirect = null;
        var hopCount = 0;
        var pngContent = CreateMinimalPng();

        var handler = new MockHttpMessageHandler(request =>
        {
            hopCount++;
            if (hopCount == 1)
            {
                // First request to github.com -> redirect to cdn.example.com
                var response = new HttpResponseMessage(HttpStatusCode.Found);
                response.Headers.Location = new Uri("https://cdn.example.com/image.png");
                return response;
            }
            // Second request: capture auth header
            authHeaderOnRedirect = request.Headers.Authorization?.ToString();
            var finalResponse = new HttpResponseMessage(HttpStatusCode.OK);
            finalResponse.Content = new ByteArrayContent(pngContent);
            finalResponse.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return finalResponse;
        });
        using var service = new ImageDownloadService(handler);

        await service.DownloadAllAsync(
            [MakeRef("https://github.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        // Auth should be stripped on cross-origin redirect
        authHeaderOnRedirect.Should().BeNull();
    }

    [Fact]
    public async Task DownloadAllAsync_MaxRedirectsExceeded_SkipsImage()
    {
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://example.com/next");
            return response;
        });
        using var service = new ImageDownloadService(handler);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
    }

    // TODO: [WARNING] No test covers the null-finalUrl guard added in DownloadSingleAsync (issue #1865).
    // The guard fires when FollowRedirectsAsync returns (non-null response, null finalUrl). This
    // combination is currently unreachable via the public API because FollowRedirectsAsync always
    // returns a non-null currentUrl alongside a non-null response. To cover this path a test would
    // need FollowRedirectsAsync to be injectable (e.g. made virtual/internal) or its return type
    // changed to guarantee non-null finalUrl when response is non-null. Without a test, reverting
    // the null guard would not cause any test failure.

    // ─── SSRF blocked ───────────────────────────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_SsrfBlocked_SkipsImage()
    {
        // DNS resolves to private IP
        Func<string, CancellationToken, Task<IPAddress[]>> dnsResolver =
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("10.0.0.1") });
        using var service = new ImageDownloadService(dnsResolver: dnsResolver);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://evil.internal/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
    }

    // ─── Extensionless URL with Content-Type ────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_ExtensionlessUrl_UsesContentTypeExtension()
    {
        var pngContent = CreateMinimalPng();
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(pngContent);
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        using var service = new ImageDownloadService(handler);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://github.com/user-attachments/assets/abc-def-123")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().HaveCount(1);
        result[0].LocalFilename.Should().EndWith(".png");
    }

    // ─── GitLab relative URL ────────────────────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_GitLabRelativeUrl_ConstructsApiPath()
    {
        Uri? requestedUri = null;
        string? privateTokenHeader = null;
        var pngContent = CreateMinimalPng();

        var handler = new MockHttpMessageHandler(request =>
        {
            requestedUri = request.RequestUri;
            privateTokenHeader = request.Headers.TryGetValues("PRIVATE-TOKEN", out var vals)
                ? vals.FirstOrDefault() : null;
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(pngContent);
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        using var service = new ImageDownloadService(handler);

        await service.DownloadAllAsync(
            [MakeRef("/uploads/abc123secret/screenshot.png")],
            _tempDir, "my-token", "https://gitlab.example.com/api/v4",
            "42", DefaultConfig(), CancellationToken.None);

        requestedUri.Should().NotBeNull();
        requestedUri!.ToString().Should().Contain("/projects/42/uploads/abc123secret/screenshot.png");
        privateTokenHeader.Should().Be("my-token");
    }

    [Theory]
    [InlineData("https://gitlab.com", "https://gitlab.com")]
    [InlineData("https://gitlab.com/", "https://gitlab.com")]
    [InlineData("https://gitlab.com/api/v4", "https://gitlab.com")]
    [InlineData("https://example.com/gitlab", "https://example.com/gitlab")]
    public async Task DownloadAllAsync_GitLabRelativeUrl_AsksTheApi(string apiUrl, string server)
    {
        var (requests, downloaded) = await DownloadFromGitLabAsync(apiUrl, "/uploads/abc123secret/screenshot.png");

        requests.Should().Equal($"{server}/api/v4/projects/42/uploads/abc123secret/screenshot.png");
        downloaded.Should().ContainSingle();
    }

    [Theory]
    [InlineData("/uploads/abc123secret/my%20shot.png")]
    [InlineData("/uploads/abc123secret/shot..final.png")]
    public async Task DownloadAllAsync_GitLabUploadWithUnusualFileName_IsDownloaded(string path)
    {
        var (requests, downloaded) = await DownloadFromGitLabAsync("https://gitlab.com", path);

        requests.Should().Equal($"https://gitlab.com/api/v4/projects/42{path}");
        downloaded.Should().ContainSingle();
    }

    [Theory]
    [InlineData("/issues")]
    [InlineData("/uploads")]
    [InlineData("/uploadsother/abc/shot.png")]
    [InlineData("//example.org/uploads/abc/shot.png")]
    [InlineData("/uploads/../issues")]
    [InlineData("/uploads/abc/../../issues")]
    [InlineData("/uploads/../../43/uploads/abc/shot.png")]
    [InlineData("/uploads/%2e%2e/issues")]
    [InlineData("/uploads/.%2E/issues")]
    [InlineData(@"/uploads/..\issues")]
    [InlineData("/uploads/..%2fissues")]
    [InlineData("/uploads/%2e%2e%2Fissues")]
    [InlineData("/uploads/..%5cissues")]
    public async Task DownloadAllAsync_GitLabRelativeUrlOutsideTheUploads_IsNotRequested(string path)
    {
        foreach (var apiUrl in new[] { "https://gitlab.com", "https://example.com/gitlab/api/v4" })
        {
            var (requests, downloaded) = await DownloadFromGitLabAsync(
                apiUrl, path, "/uploads/abc123secret/screenshot.png");

            requests.Should().ContainSingle("only the real upload is requested")
                .Which.Should().EndWith("/projects/42/uploads/abc123secret/screenshot.png");
            downloaded.Should().ContainSingle();
        }
    }

    /// <summary>Downloads the paths as images of GitLab project 42; returns the requested addresses and the images.</summary>
    private async Task<(IReadOnlyCollection<string> Requests, IReadOnlyList<DownloadedImage> Downloaded)>
        DownloadFromGitLabAsync(string apiUrl, params string[] paths)
    {
        var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var pngContent = CreateMinimalPng();
        var handler = new MockHttpMessageHandler(request =>
        {
            requests.Enqueue(request.RequestUri!.AbsoluteUri);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pngContent) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        using var service = new ImageDownloadService(handler);

        var downloaded = await service.DownloadAllAsync(
            [.. paths.Select(MakeRef)], _tempDir, "my-token", apiUrl, "42", DefaultConfig(), CancellationToken.None);

        return (requests, downloaded);
    }

    // ─── MaxIssueImages config limit ────────────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_ExceedsMaxIssueImages_TakesOnlyConfigured()
    {
        var pngContent = CreateMinimalPng();
        var downloadCount = 0;
        var handler = new MockHttpMessageHandler(_ =>
        {
            Interlocked.Increment(ref downloadCount);
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(pngContent);
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        var config = DefaultConfig() with { MaxIssueImages = 2 };
        using var service = new ImageDownloadService(handler);

        var images = Enumerable.Range(0, 5)
            .Select(i => MakeRef($"https://example.com/img{i}.png"))
            .ToList();

        await service.DownloadAllAsync(
            images, _tempDir, "token", null, null, config, CancellationToken.None);

        downloadCount.Should().BeLessThanOrEqualTo(2);
    }

    // ─── Auth header for GitHub hosts ───────────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_GitHubHost_SendsBearerAuth()
    {
        string? authHeader = null;
        var pngContent = CreateMinimalPng();

        var handler = new MockHttpMessageHandler(request =>
        {
            authHeader = request.Headers.Authorization?.ToString();
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(pngContent);
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        using var service = new ImageDownloadService(handler);

        await service.DownloadAllAsync(
            [MakeRef("https://user-images.githubusercontent.com/123/img.png")],
            _tempDir, "my-token", null, null, DefaultConfig(), CancellationToken.None);

        authHeader.Should().Be("Bearer my-token");
    }

    [Fact]
    public async Task DownloadAllAsync_NonGitHubHost_NoAuthHeader()
    {
        string? authHeader = null;
        var pngContent = CreateMinimalPng();

        var handler = new MockHttpMessageHandler(request =>
        {
            authHeader = request.Headers.Authorization?.ToString();
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(pngContent);
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        using var service = new ImageDownloadService(handler);

        await service.DownloadAllAsync(
            [MakeRef("https://random-cdn.example.com/img.png")],
            _tempDir, "my-token", null, null, DefaultConfig(), CancellationToken.None);

        authHeader.Should().BeNull();
    }

    // ─── ValidateMagicBytes static method ───────────────────────────────────────

    [Fact]
    public void ValidateMagicBytes_ValidPng_ReturnsTrue()
    {
        var path = Path.Combine(_tempDir, "test.png");
        File.WriteAllBytes(path, PngMagicBytes);

        ImageDownloadService.ValidateMagicBytes(path, "image/png").Should().BeTrue();
    }

    [Fact]
    public void ValidateMagicBytes_ValidJpeg_ReturnsTrue()
    {
        var path = Path.Combine(_tempDir, "test.jpg");
        File.WriteAllBytes(path, JpegMagicBytes);

        ImageDownloadService.ValidateMagicBytes(path, "image/jpeg").Should().BeTrue();
    }

    [Fact]
    public void ValidateMagicBytes_ValidGif_ReturnsTrue()
    {
        var path = Path.Combine(_tempDir, "test.gif");
        File.WriteAllBytes(path, GifMagicBytes);

        ImageDownloadService.ValidateMagicBytes(path, "image/gif").Should().BeTrue();
    }

    [Fact]
    public void ValidateMagicBytes_Mismatch_ReturnsFalse()
    {
        var path = Path.Combine(_tempDir, "test.png");
        File.WriteAllBytes(path, JpegMagicBytes); // JPEG bytes but claims PNG

        ImageDownloadService.ValidateMagicBytes(path, "image/png").Should().BeFalse();
    }

    [Fact]
    public void ValidateMagicBytes_FileTooSmall_ReturnsFalse()
    {
        var path = Path.Combine(_tempDir, "tiny");
        File.WriteAllBytes(path, [0x00, 0x01]);

        ImageDownloadService.ValidateMagicBytes(path, "image/png").Should().BeFalse();
    }

    // ─── ValidateMagicBytes WebP path ────────────────────────────────────────────

    [Fact]
    public void ValidateMagicBytes_ValidWebP_ReturnsTrue()
    {
        // WebP: RIFF (4 bytes) + 4 bytes file size + "WEBP" (4 bytes) = 12 bytes minimum
        var webpHeader = new byte[12];
        webpHeader[0] = 0x52; // R
        webpHeader[1] = 0x49; // I
        webpHeader[2] = 0x46; // F
        webpHeader[3] = 0x46; // F
        // bytes 4-7 = file size (not checked)
        webpHeader[8] = (byte)'W';
        webpHeader[9] = (byte)'E';
        webpHeader[10] = (byte)'B';
        webpHeader[11] = (byte)'P';

        var path = Path.Combine(_tempDir, "test.webp");
        File.WriteAllBytes(path, webpHeader);

        ImageDownloadService.ValidateMagicBytes(path, "image/webp").Should().BeTrue();
    }

    [Fact]
    public void ValidateMagicBytes_WebP_WrongRiffPrefix_ReturnsFalse()
    {
        // 12 bytes but wrong RIFF prefix
        var badHeader = new byte[12];
        badHeader[8] = (byte)'W';
        badHeader[9] = (byte)'E';
        badHeader[10] = (byte)'B';
        badHeader[11] = (byte)'P';
        // bytes 0-3 are all zeros — not RIFF

        var path = Path.Combine(_tempDir, "bad.webp");
        File.WriteAllBytes(path, badHeader);

        ImageDownloadService.ValidateMagicBytes(path, "image/webp").Should().BeFalse();
    }

    [Fact]
    public void ValidateMagicBytes_WebP_WrongWebpMarker_ReturnsFalse()
    {
        // Correct RIFF prefix but wrong marker at offset 8
        var badHeader = new byte[12];
        badHeader[0] = 0x52; // R
        badHeader[1] = 0x49; // I
        badHeader[2] = 0x46; // F
        badHeader[3] = 0x46; // F
        // bytes 8-11 are all zeros — not WEBP

        var path = Path.Combine(_tempDir, "bad2.webp");
        File.WriteAllBytes(path, badHeader);

        ImageDownloadService.ValidateMagicBytes(path, "image/webp").Should().BeFalse();
    }

    [Fact]
    public void ValidateMagicBytes_WebP_FileShorterThan12Bytes_ReturnsFalse()
    {
        // RIFF prefix present but only 8 bytes (not 12)
        var shortFile = new byte[] { 0x52, 0x49, 0x46, 0x46, 0x00, 0x00, 0x00, 0x00 };
        var path = Path.Combine(_tempDir, "short.webp");
        File.WriteAllBytes(path, shortFile);

        ImageDownloadService.ValidateMagicBytes(path, "image/webp").Should().BeFalse();
    }

    [Fact]
    public void ValidateMagicBytes_UnknownContentType_ReturnsFalse()
    {
        var path = Path.Combine(_tempDir, "test.bmp");
        File.WriteAllBytes(path, [0x42, 0x4D]); // BMP magic bytes

        ImageDownloadService.ValidateMagicBytes(path, "image/bmp").Should().BeFalse();
    }

    [Fact]
    public void ValidateMagicBytes_FileNotFound_ReturnsFalse()
    {
        var path = Path.Combine(_tempDir, "nonexistent.png");

        ImageDownloadService.ValidateMagicBytes(path, "image/png").Should().BeFalse();
    }

    // ─── SendRedirectRequestAsync failure via HttpRequestException ───────────────

    [Fact]
    public async Task DownloadAllAsync_HttpRequestException_SkipsImage()
    {
        // Simulate a network-level failure (HttpRequestException) on every request.
        // This exercises the catch(HttpRequestException) in SendRedirectRequestAsync.
        var handler = new MockHttpMessageHandler(_ =>
            throw new HttpRequestException("Connection refused"));
        using var service = new ImageDownloadService(handler);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
    }

    // ─── ProcessRedirectLocation: null Location header ───────────────────────────

    [Fact]
    public async Task DownloadAllAsync_RedirectWithNullLocation_SkipsImage()
    {
        // Server returns 302 but omits Location header.
        // This exercises the `if (location is null) return (null, true)` path in ProcessRedirectLocation.
        var handler = new MockHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.Found)); // no Location header

        using var service = new ImageDownloadService(handler);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
    }

    // ─── Redirect to non-HTTPS ──────────────────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_RedirectToHttp_SkipsImage()
    {
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("http://insecure.example.com/image.png");
            return response;
        });
        using var service = new ImageDownloadService(handler);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
    }

    // ─── HTTP error status ──────────────────────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_Http404_SkipsImage()
    {
        var handler = new MockHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.NotFound));
        using var service = new ImageDownloadService(handler);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/missing.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
    }

    // ─── Empty image list ───────────────────────────────────────────────────────

    [Fact]
    public async Task DownloadAllAsync_EmptyList_ReturnsEmpty()
    {
        var handler = new MockHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK));
        using var service = new ImageDownloadService(handler);

        var result = await service.DownloadAllAsync(
            [], _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
    }

    // ─── Guarded debug logging (CA1873) ─────────────────────────────────────────
    // Every LogDebug call is wrapped in `if (_logger?.IsEnabled(LogLevel.Debug) == true)`.
    // NullLogger and Moq's default IsEnabled both return false, so the guarded bodies never run
    // in the tests above; these tests pass an enabled logger and assert the log is still emitted.

    private static Mock<ILogger<ImageDownloadService>> EnabledLogger()
    {
        var logger = new Mock<ILogger<ImageDownloadService>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        return logger;
    }

    private static void VerifyDebugLogged(Mock<ILogger<ImageDownloadService>> logger, Times times) =>
        logger.Verify(
            l => l.Log(
                LogLevel.Debug,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times,
            "the guarded Debug log must still be emitted when Debug is enabled");

    [Fact]
    public async Task DownloadAllAsync_NonHttpsUrl_WithEnabledDebugLogger_LogsSkippedUrl()
    {
        var handler = new MockHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var logger = EnabledLogger();
        using var service = new ImageDownloadService(handler, logger: logger.Object);

        var result = await service.DownloadAllAsync(
            [MakeRef("http://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
        VerifyDebugLogged(logger, Times.Once());
    }

    [Fact]
    public async Task DownloadAllAsync_ContentLengthExceedsMax_WithEnabledDebugLogger_LogsSize()
    {
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(CreateMinimalPng());
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        var logger = EnabledLogger();
        var config = DefaultConfig() with { MaxImageSizeBytes = 10 };
        using var service = new ImageDownloadService(handler, logger: logger.Object);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, config, CancellationToken.None);

        result.Should().BeEmpty();
        VerifyDebugLogged(logger, Times.Once());
    }

    [Fact]
    public async Task DownloadAllAsync_MaxRedirectsExceeded_WithEnabledDebugLogger_LogsRedirects()
    {
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://example.com/next.png");
            return response;
        });
        var logger = EnabledLogger();
        using var service = new ImageDownloadService(handler, logger: logger.Object);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
        VerifyDebugLogged(logger, Times.Once());
    }

    [Fact]
    public async Task DownloadAllAsync_HttpRequestFails_WithEnabledDebugLogger_LogsFailure()
    {
        var handler = new MockHttpMessageHandler(_ => throw new HttpRequestException("network down"));
        var logger = EnabledLogger();
        using var service = new ImageDownloadService(handler, logger: logger.Object);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
        VerifyDebugLogged(logger, Times.Once());
    }

    [Fact]
    public async Task DownloadAllAsync_RedirectToNonHttps_WithEnabledDebugLogger_LogsBlockedRedirect()
    {
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("http://example.com/insecure.png");
            return response;
        });
        var logger = EnabledLogger();
        using var service = new ImageDownloadService(handler, logger: logger.Object);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
        VerifyDebugLogged(logger, Times.Once());
    }

    [Fact]
    public async Task DownloadAllAsync_InvalidContentType_WithEnabledDebugLogger_LogsContentType()
    {
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent([0x00, 0x01, 0x02]);
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
            return response;
        });
        var logger = EnabledLogger();
        using var service = new ImageDownloadService(handler, logger: logger.Object);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
        VerifyDebugLogged(logger, Times.Once());
    }

    [Fact]
    public async Task DownloadAllAsync_ExtensionContentTypeMismatch_WithEnabledDebugLogger_LogsMismatch()
    {
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(CreateMinimalPng());
            // URL says .gif but Content-Type says image/png
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        var logger = EnabledLogger();
        using var service = new ImageDownloadService(handler, logger: logger.Object);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.gif")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
        VerifyDebugLogged(logger, Times.Once());
    }

    [Fact]
    public async Task DownloadAllAsync_StreamingSizeExceeded_WithEnabledDebugLogger_LogsSize()
    {
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(new byte[200]);
            // No Content-Length, so the pre-check cannot fire and the streaming loop must abort.
            response.Content.Headers.ContentLength = null;
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        var logger = EnabledLogger();
        var config = DefaultConfig() with { MaxImageSizeBytes = 100 };
        using var service = new ImageDownloadService(handler, logger: logger.Object);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, config, CancellationToken.None);

        result.Should().BeEmpty();
        VerifyDebugLogged(logger, Times.Once());
    }

    [Fact]
    public async Task DownloadAllAsync_MagicBytesMismatch_WithEnabledDebugLogger_LogsMismatch()
    {
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(JpegMagicBytes);
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        var logger = EnabledLogger();
        using var service = new ImageDownloadService(handler, logger: logger.Object);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
        VerifyDebugLogged(logger, Times.Once());
    }

    [Fact]
    public async Task DownloadAllAsync_TotalBudgetExceeded_WithEnabledDebugLogger_LogsBudget()
    {
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(CreateMinimalPng());
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        var logger = EnabledLogger();
        var config = DefaultConfig() with { MaxTotalImageSizeBytes = 50 };
        using var service = new ImageDownloadService(handler, logger: logger.Object);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, config, CancellationToken.None);

        result.Should().BeEmpty();
        VerifyDebugLogged(logger, Times.Once());
    }

    [Fact]
    public async Task DownloadAllAsync_ImageTooLarge_WithEnabledDebugLogger_LogsDimensionFailure()
    {
        if (!IsVipsAvailable()) return; // Dimension validation needs the native libvips library

        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(CreatePng(9000, 33));
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        var logger = EnabledLogger();
        using var service = new ImageDownloadService(handler, logger: logger.Object);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
        // "Image too large" then "Dimension validation failed"
        VerifyDebugLogged(logger, Times.Exactly(2));
    }

    [Fact]
    public async Task DownloadAllAsync_ImageTooSmall_WithEnabledDebugLogger_LogsDimensionFailure()
    {
        if (!IsVipsAvailable()) return; // Dimension validation needs the native libvips library

        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(CreatePng(16, 16));
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        var logger = EnabledLogger();
        using var service = new ImageDownloadService(handler, logger: logger.Object);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
        // "Image too small" then "Dimension validation failed"
        VerifyDebugLogged(logger, Times.Exactly(2));
    }

    [Fact]
    public async Task DownloadAllAsync_ThroughputBelowFloor_WithEnabledDebugLogger_LogsThroughputAndAborts()
    {
        // StreamWithBudgetAsync samples throughput only after ThroughputWindowSeconds (5 s) have
        // elapsed in the window. A stream that yields one byte, pauses past the window, then yields
        // one more byte trips the minimum-throughput floor without downloading a large body.
        var slowStream = new SlowStream([0x89, 0x50], delayMs: 5_100);
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new StreamContent(slowStream);
            response.Content.Headers.ContentLength = null;
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        var logger = EnabledLogger();
        using var service = new ImageDownloadService(handler, logger: logger.Object);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty();
        // Only "Throughput below floor": the aborted file is deleted, not validated
        VerifyDebugLogged(logger, Times.Once());
    }

    [Fact]
    public async Task DownloadAllAsync_ThroughputBelowFloorAfterValidStart_DiscardsThePartialImage()
    {
        // The first read already holds the PNG signature and size, so the cut file would pass every later check.
        var png = CreatePng(64, 64);
        var stream = new StallingStream(png, firstRead: png.Length - 20, delayMs: 5_100);
        var handler = new MockHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return response;
        });
        using var service = new ImageDownloadService(handler);

        var result = await service.DownloadAllAsync(
            [MakeRef("https://example.com/image.png")],
            _tempDir, "token", null, null, DefaultConfig(), CancellationToken.None);

        result.Should().BeEmpty("a download that was cut off is not a complete image");
        Directory.GetFiles(_tempDir).Should().BeEmpty();
    }

    /// <summary>Returns the first bytes at once, then pauses before every further byte.</summary>
    private sealed class StallingStream(byte[] data, int firstRead, int delayMs) : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0)
                return Read(buffer.Span[..firstRead]);
            await Task.Delay(delayMs, cancellationToken);
            return Read(buffer.Span[..1]);
        }
    }

    /// <summary>Yields one byte per read and pauses once so the throughput window elapses.</summary>
    private sealed class SlowStream(byte[] data, int delayMs) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= data.Length) return 0;
            if (_position > 0 && delayMs > 0) await Task.Delay(delayMs, cancellationToken);
            buffer.Span[0] = data[_position++];
            return 1;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    // ─── Helpers ────────────────────────────────────────────────────────────────

    private static bool IsVipsAvailable()
    {
        try
        {
            using var image = NetVips.Image.Black(1, 1);
            return true;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (TypeInitializationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Creates a minimal valid 1x1 PNG (cannot pass dimension validation of ≥32px).
    /// Use CreateValidPng for dimension-passing tests.
    /// </summary>
    private static byte[] CreateMinimalPng() => CreatePng(64, 64);

    /// <summary>Creates a synthetic PNG with the given pixel dimensions.</summary>
    private static byte[] CreatePng(int width, int height)
    {
        // Valid PNG (magic bytes + IHDR + zlib IDAT) that NetVips can read
        using var ms = new MemoryStream();
        // PNG Signature
        ms.Write(PngMagicBytes);
        // IHDR chunk: length=13, type=IHDR, width, height, bit depth=8, color=2(RGB)
        WriteChunk(ms, "IHDR", [
            (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
            (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
            0x08,                    // bit depth = 8
            0x02,                    // color type = RGB
            0x00,                    // compression = deflate
            0x00,                    // filter = adaptive
            0x00                     // interlace = none
        ]);
        // IDAT chunk with minimal valid compressed data (empty image)
        // zlib header (78 01) + deflate block for `height` rows of (filter_byte + width*3 bytes RGB)
        WriteChunk(ms, "IDAT", CreateMinimalIdatData(width, height));
        // IEND chunk
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static byte[] CreateMinimalIdatData(int width, int height)
    {
        // Create minimal valid zlib-compressed PNG image data
        var rowBytes = 1 + (width * 3); // filter byte + RGB
        var raw = new byte[rowBytes * height];
        // All zeros = black image with "None" filter (0x00) per row
        using var compressed = new MemoryStream();
        using (var deflate = new System.IO.Compression.DeflateStream(
            compressed, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            deflate.Write(raw);
        }
        // Wrap in zlib: header (78 01) + deflate data + adler32
        var deflateBytes = compressed.ToArray();
        using var result = new MemoryStream();
        result.WriteByte(0x78); // CMF
        result.WriteByte(0x01); // FLG
        result.Write(deflateBytes);
        // Adler32 of uncompressed data
        var adler = ComputeAdler32(raw);
        result.WriteByte((byte)(adler >> 24));
        result.WriteByte((byte)(adler >> 16));
        result.WriteByte((byte)(adler >> 8));
        result.WriteByte((byte)adler);
        return result.ToArray();
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        // Length (4 bytes big-endian)
        var len = BitConverter.GetBytes(data.Length);
        if (BitConverter.IsLittleEndian) Array.Reverse(len);
        s.Write(len);
        // Type (4 ASCII bytes)
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        // Data
        s.Write(data);
        // CRC32 of type + data
        var crcInput = new byte[4 + data.Length];
        Array.Copy(typeBytes, crcInput, 4);
        Array.Copy(data, 0, crcInput, 4, data.Length);
        var crc = ComputeCrc32(crcInput);
        var crcBytes = BitConverter.GetBytes(crc);
        if (BitConverter.IsLittleEndian) Array.Reverse(crcBytes);
        s.Write(crcBytes);
    }

    private static uint ComputeCrc32(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc >> 1) ^ (0xEDB88320 & ~((crc & 1) - 1));
        }
        return crc ^ 0xFFFFFFFF;
    }

    private static uint ComputeAdler32(byte[] data)
    {
        uint a = 1, b = 0;
        foreach (var byte_ in data)
        {
            a = (a + byte_) % 65521;
            b = (b + a) % 65521;
        }
        return (b << 16) | a;
    }
}

/// <summary>
/// Simple mock HTTP handler for testing ImageDownloadService.
/// </summary>
internal sealed class MockHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

    public MockHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        _handler = handler;
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        return Task.FromResult(_handler(request));
    }
}
