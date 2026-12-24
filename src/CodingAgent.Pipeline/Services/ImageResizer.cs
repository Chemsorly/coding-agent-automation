using NetVips;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Downscales images exceeding a maximum edge size to avoid wasting vision tokens
/// on resolution the model cannot use. Uses NetVips for efficient JPEG shrink-on-load.
/// </summary>
public static class ImageResizer
{
    private static readonly Lazy<bool> UntrustedLoadersBlocked = new(TryBlockUntrustedLoaders);

    /// <summary>
    /// Blocks libvips' untrusted operations for the whole process, once. Among them is the ImageMagick loader, which
    /// hands some formats (PostScript, PCL) to external programs that it looks up on the native <c>PATH</c>. PNG,
    /// JPEG, GIF and WebP, the types the image download accepts, keep their own libvips loaders.
    /// </summary>
    /// <returns><see langword="false"/> when libvips is missing or older than 8.13, which cannot block them.</returns>
    public static bool BlockUntrustedLoaders() => UntrustedLoadersBlocked.Value;

    /// <summary>
    /// Returns the image bytes, downscaled to fit within <paramref name="maxEdge"/> pixels
    /// on the longest edge. Returns original file bytes if already within bounds.
    /// Output is always PNG for consistency.
    /// </summary>
    /// <param name="filePath">Path to the image file on disk.</param>
    /// <param name="maxEdge">Maximum allowed pixels on the longest edge (default: 1568, Claude's max tile size).</param>
    /// <returns>PNG bytes of the (possibly resized) image.</returns>
    /// <exception cref="InvalidOperationException">libvips cannot block its untrusted loaders.</exception>
    public static byte[] DownscaleIfNeeded(string filePath, int maxEdge = 1568)
    {
        // The file sits in the workspace, where the CLI can replace it with any format.
        if (!BlockUntrustedLoaders())
            throw new InvalidOperationException("libvips cannot block its untrusted loaders, so the image is not decoded");

        using var image = Image.NewFromFile(filePath, access: Enums.Access.Sequential);
        if (image.Width <= maxEdge && image.Height <= maxEdge)
            return File.ReadAllBytes(filePath);

        // Image.Thumbnail exploits JPEG shrink-on-load (4x faster for large JPEGs)
        using var thumb = Image.Thumbnail(filePath, maxEdge, height: maxEdge);
        return thumb.WriteToBuffer(".png");
    }

    private static bool TryBlockUntrustedLoaders()
    {
        try
        {
            NetVips.NetVips.BlockUntrusted = true;
            return true;
        }
        catch (Exception)
        {
            // No libvips (DllNotFoundException, TypeInitializationException) or one before 8.13 (EntryPointNotFoundException).
            return false;
        }
    }
}
