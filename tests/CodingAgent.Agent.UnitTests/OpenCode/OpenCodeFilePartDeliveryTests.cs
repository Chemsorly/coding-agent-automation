using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;
using KiroCliLib.Core;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// Issue images reach OpenCode v2 as prompt attachments: <c>{"files": [{"uri": "data:image/png;base64,…",
/// "name": "…"}]}</c> next to the prompt's text.
/// </summary>
[Trait("Feature", "issue-image-extraction")]
public class OpenCodeFilePartDeliveryTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Image(string name)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, CreateMinimalPng());
        return path;
    }

    private static async Task<JsonElement> PromptBodyAsync(IReadOnlyList<string>? images, string prompt = "Fix the bug")
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(prompt: prompt, imagePaths: images), CancellationToken.None);
        result.ExitCode.Should().Be(ExitCodes.Success);
        return OpenCodeTestHelpers.BodyOf(ctx.Server.Requests, "POST", "/prompt");
    }

    [Fact]
    public async Task WithAnImage_SendsItAsADataUrlFile_NextToTheText()
    {
        var body = await PromptBodyAsync([Image("test-image.png")]);

        body.GetProperty("text").GetString().Should().Be("Fix the bug");
        var file = body.GetProperty("files").EnumerateArray().Should().ContainSingle().Which;
        file.GetProperty("name").GetString().Should().Be("test-image.png");
        file.GetProperty("uri").GetString().Should().StartWith("data:image/png;base64,");
    }

    [Fact]
    public async Task WithNullImagePaths_SendsNoFiles()
    {
        var body = await PromptBodyAsync(null, "Hello");

        body.TryGetProperty("files", out _).Should().BeFalse();
        body.GetProperty("text").GetString().Should().Be("Hello");
    }

    [Fact]
    public async Task WithEmptyImagePaths_SendsNoFiles()
    {
        (await PromptBodyAsync([])).TryGetProperty("files", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("photo.jpg", "image/jpeg")]
    [InlineData("photo.jpeg", "image/jpeg")]
    [InlineData("pic.webp", "image/webp")]
    [InlineData("anim.gif", "image/gif")]
    public void MimeType_FollowsTheExtension(string name, string mime)
    {
        OpenCodeAgentProvider.GetMimeFromExtension(Path.GetExtension(name)).Should().Be(mime);
    }

    [Fact]
    public async Task WithAJpegImage_SendsTheJpegMimeType()
    {
        var body = await PromptBodyAsync([Image("photo.jpg")]);

        body.GetProperty("files")[0].GetProperty("uri").GetString().Should().StartWith("data:image/jpeg;base64,");
    }

    [Fact]
    public async Task WithAMissingImageFile_SkipsIt()
    {
        var body = await PromptBodyAsync([Path.Combine(_dir, "missing.png"), Image("present.png")]);

        body.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("name").GetString()).Should().Equal("present.png");
    }

    [Fact]
    public async Task WithOnlyMissingImages_SendsNoFiles()
    {
        (await PromptBodyAsync([Path.Combine(_dir, "missing.png")])).TryGetProperty("files", out _).Should().BeFalse();
    }

    [Fact]
    public async Task WithSeveralImages_SendsOneFileEach_InOrder()
    {
        var body = await PromptBodyAsync([Image("a.png"), Image("b.png"), Image("c.png")]);

        body.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("name").GetString()).Should().Equal("a.png", "b.png", "c.png");
    }

    private static byte[] CreateMinimalPng()
    {
        // Minimal 1x1 white PNG
        return
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, // PNG signature
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52, // IHDR chunk
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, // 1x1
            0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53, // 8-bit RGB
            0xDE, 0x00, 0x00, 0x00, 0x0C, 0x49, 0x44, 0x41, // IDAT chunk
            0x54, 0x08, 0xD7, 0x63, 0xF8, 0xCF, 0xC0, 0x00, // compressed data
            0x00, 0x00, 0x02, 0x00, 0x01, 0xE2, 0x21, 0xBC, // ...
            0x33, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, // IEND chunk
            0x44, 0xAE, 0x42, 0x60, 0x82                      // IEND CRC
        ];
    }
}
