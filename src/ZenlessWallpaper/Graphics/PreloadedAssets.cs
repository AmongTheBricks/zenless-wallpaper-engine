namespace ZenlessWallpaper.Graphics;

/// <summary>
/// Immutable path-to-decoded-image map produced by a background preload. This
/// is data only: it owns no WPF or D3D resources and can cross threads safely.
/// </summary>
internal sealed class PreloadedAssets
{
    private readonly Dictionary<string, DecodedImage> _images;

    private PreloadedAssets(Dictionary<string, DecodedImage> images)
    {
        _images = images;
    }

    internal static PreloadedAssets Empty { get; } = new(
        new Dictionary<string, DecodedImage>(StringComparer.OrdinalIgnoreCase));

    internal IReadOnlyCollection<string> ImagePaths => _images.Keys;

    internal bool TryGetImage(string path, out DecodedImage image)
    {
        if (_images.TryGetValue(ImageDecoder.NormalizePath(path), out image))
        {
            return true;
        }

        return _images.TryGetValue(path, out image);
    }

    internal static PreloadedAssets FromImages(
        IReadOnlyDictionary<string, DecodedImage> images)
    {
        if (images is null || images.Count == 0)
        {
            return Empty;
        }

        var copy = new Dictionary<string, DecodedImage>(
            images.Count,
            StringComparer.OrdinalIgnoreCase);
        foreach (var pair in images)
        {
            copy[pair.Key] = pair.Value;
        }

        return new PreloadedAssets(copy);
    }
}
