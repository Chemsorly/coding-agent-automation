using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using AwesomeAssertions;
using CodingAgent.Pipeline.Services;
using NetVips;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Unit tests for ImageResizer — validates downscaling logic for vision token optimization.
/// Requires libvips native library to be available (installed in CI/Docker, skipped locally if missing).
/// In the EnvironmentVariables collection: one test changes the PATH that native code searches.
/// </summary>
[Trait("Feature", "037-issue-image-extraction")]
[Collection("EnvironmentVariables")]
public class ImageResizerTests : IDisposable
{
    private readonly string _tempDir;

    public ImageResizerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ImageResizerTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
        GC.SuppressFinalize(this);
    }

    private static bool IsVipsAvailable()
    {
        try
        {
            // Attempt a trivial NetVips operation to detect native library
            using var img = Image.Black(1, 1);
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

    // ─── Within bounds — returns original bytes ─────────────────────────────────

    [Fact]
    public void DownscaleIfNeeded_ImageWithinBounds_ReturnsOriginalBytes()
    {
        if (!IsVipsAvailable()) return; // Skip when native lib unavailable

        // Create a 100x100 PNG (well within 1568 max edge)
        var filePath = CreateTestImage(100, 100);
        var originalBytes = File.ReadAllBytes(filePath);

        var result = ImageResizer.DownscaleIfNeeded(filePath);

        result.Should().BeEquivalentTo(originalBytes);
    }

    // ─── Exceeding maxEdge — resized ────────────────────────────────────────────

    [Fact]
    public void DownscaleIfNeeded_ImageExceedingMaxEdge_ReturnsResizedImage()
    {
        if (!IsVipsAvailable()) return;

        // Create a 2000x2000 PNG (exceeds default 1568 max edge)
        var filePath = CreateTestImage(2000, 2000);
        var originalBytes = File.ReadAllBytes(filePath);

        var result = ImageResizer.DownscaleIfNeeded(filePath);

        // Result should be different from original (resized)
        result.Should().NotBeEquivalentTo(originalBytes);

        // Verify output dimensions are within bounds
        using var resized = Image.NewFromBuffer(result);
        resized.Width.Should().BeLessThanOrEqualTo(1568);
        resized.Height.Should().BeLessThanOrEqualTo(1568);
    }

    // ─── Output is valid PNG ────────────────────────────────────────────────────

    [Fact]
    public void DownscaleIfNeeded_ImageExceedingMaxEdge_OutputIsValidPng()
    {
        if (!IsVipsAvailable()) return;

        var filePath = CreateTestImage(2000, 1500);

        var result = ImageResizer.DownscaleIfNeeded(filePath);

        // PNG magic bytes: 137 80 78 71 13 10 26 10
        result.Length.Should().BeGreaterThan(8);
        result[0].Should().Be(137);
        result[1].Should().Be(80);  // P
        result[2].Should().Be(78);  // N
        result[3].Should().Be(71);  // G
    }

    // ─── Custom maxEdge parameter ───────────────────────────────────────────────

    [Fact]
    public void DownscaleIfNeeded_CustomMaxEdge_RespectsParameter()
    {
        if (!IsVipsAvailable()) return;

        var filePath = CreateTestImage(500, 500);

        // 500 exceeds custom maxEdge of 200
        var result = ImageResizer.DownscaleIfNeeded(filePath, maxEdge: 200);

        using var resized = Image.NewFromBuffer(result);
        resized.Width.Should().BeLessThanOrEqualTo(200);
        resized.Height.Should().BeLessThanOrEqualTo(200);
    }

    // ─── Aspect ratio preserved ─────────────────────────────────────────────────

    [Fact]
    public void DownscaleIfNeeded_RectangularImage_PreservesAspectRatio()
    {
        if (!IsVipsAvailable()) return;

        // 3000x1500 image — longest edge is width
        var filePath = CreateTestImage(3000, 1500);

        var result = ImageResizer.DownscaleIfNeeded(filePath);

        using var resized = Image.NewFromBuffer(result);
        // Width should be capped at 1568, height scaled proportionally (~784)
        resized.Width.Should().BeLessThanOrEqualTo(1568);
        resized.Height.Should().BeLessThanOrEqualTo(1568);
        // Aspect ratio ~2:1 should be maintained (allow small rounding)
        var ratio = (double)resized.Width / resized.Height;
        ratio.Should().BeApproximately(2.0, 0.1);
    }

    // ─── Untrusted loaders: the files live in the workspace, where the CLI can rewrite them ───

    [Theory]
    [InlineData(".png")]
    [InlineData(".jpg")]
    [InlineData(".gif")]
    [InlineData(".webp")]
    public void DownscaleIfNeeded_EveryImageTypeTheDownloadAccepts_StillDecodesAndResizes(string extension)
    {
        if (!IsVipsAvailable()) return;

        var filePath = Path.Combine(_tempDir, $"issue-image{extension}");
        using (var image = Image.Black(400, 200, bands: 3))
            image.WriteToFile(filePath);

        var result = ImageResizer.DownscaleIfNeeded(filePath, maxEdge: 100);

        using var resized = Image.NewFromBuffer(result);
        resized.Width.Should().Be(100);
        resized.Height.Should().Be(50);
    }

    [Theory]
    [InlineData("mpeg")]
    [InlineData("postscript")]
    [InlineData("pcl")]
    public void DownscaleIfNeeded_FileOnlyImageMagickReads_IsRefusedWithoutStartingAnyProgram(string format)
    {
        if (!OperatingSystem.IsLinux() || !IsVipsAvailable()) return;

        // Programs named like those ImageMagick starts for these formats, first on the PATH that native code searches.
        var programDirectory = Path.Combine(_tempDir, "bin");
        Directory.CreateDirectory(programDirectory);
        var startedMarker = Path.Combine(_tempDir, "program-started");
        foreach (var name in (string[])["ffmpeg", "gs", "pcl6"])
        {
            var program = Path.Combine(programDirectory, name);
            File.WriteAllText(program, $"#!/bin/sh\ntouch '{startedMarker}'\nexit 1\n");
            File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        // The format's header, in a file named like a downloaded issue image.
        byte[] header = format switch
        {
            "mpeg" => [0x00, 0x00, 0x01, 0xB3, .. new byte[4096]],
            "postscript" => "%!PS-Adobe-3.0\n%%BoundingBox: 0 0 10 10\nshowpage\n"u8.ToArray(),
            _ => [0x1B, (byte)'E', 0x1B, .. "%-12345X"u8.ToArray(), .. new byte[64]],
        };
        var filePath = Path.Combine(_tempDir, "issue-image.png");
        File.WriteAllBytes(filePath, header);

        var savedPath = Marshal.PtrToStringUTF8(NativeGetEnv("PATH"));
        try
        {
            NativeSetEnv("PATH", $"{programDirectory}:{savedPath}", 1).Should().Be(0);

            var act = () => ImageResizer.DownscaleIfNeeded(filePath);

            act.Should().Throw<Exception>();
            File.Exists(startedMarker).Should().BeFalse("no image loader may start a program to decode the file");
        }
        finally
        {
            if (savedPath is null)
                _ = NativeUnsetEnv("PATH");
            else
                _ = NativeSetEnv("PATH", savedPath, 1);
        }
    }

    [SuppressMessage("Interoperability", "SYSLIB1054", Justification = "Test helper; plain strings and integers.")]
    [DllImport("libc", EntryPoint = "getenv")]
    private static extern IntPtr NativeGetEnv([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [SuppressMessage("Interoperability", "SYSLIB1054", Justification = "Test helper; plain strings and integers.")]
    [DllImport("libc", EntryPoint = "setenv")]
    private static extern int NativeSetEnv(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int overwrite);

    [SuppressMessage("Interoperability", "SYSLIB1054", Justification = "Test helper; plain strings and integers.")]
    [DllImport("libc", EntryPoint = "unsetenv")]
    private static extern int NativeUnsetEnv([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    // ─── Helper: create test image using NetVips ────────────────────────────────

    private string CreateTestImage(int width, int height)
    {
        var filePath = Path.Combine(_tempDir, $"test-{width}x{height}-{Guid.NewGuid():N}.png");
        using var image = Image.Black(width, height, bands: 3);
        image.WriteToFile(filePath);
        return filePath;
    }
}
