using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ZenlessWallpaper.Graphics;

/// <summary>
/// Decodes image files to immutable BGRA32 pixel buffers. No WPF dispatcher or
/// D3D device is required, so this runs on the dedicated STA image loader
/// thread as well as on the UI thread.
/// </summary>
internal static class ImageDecoder
{
    internal static DecodedImage Decode(string fullPath)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
        bitmap.UriSource = new Uri(fullPath, UriKind.Absolute);
        bitmap.EndInit();
        bitmap.Freeze();

        var converted = new FormatConvertedBitmap(
            bitmap,
            PixelFormats.Bgra32,
            null,
            0.0);
        converted.Freeze();

        var width = converted.PixelWidth;
        var height = converted.PixelHeight;
        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException($"Texture has zero dimensions: {fullPath}");
        }

        var stride = width * 4;
        var pixels = new byte[stride * height];
        converted.CopyPixels(pixels, stride, 0);
        return new DecodedImage(width, height, stride, pixels);
    }

    /// <summary>
    /// Returns an absolute, case-normalized path so preload keys and build
    /// lookups always agree. Invalid paths fall back to the trimmed input.
    /// </summary>
    internal static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var trimmed = path.Trim();
        string full;
        try
        {
            full = Path.GetFullPath(trimmed);
        }
        catch
        {
            full = trimmed;
        }

        return full.ToUpperInvariant();
    }
}
