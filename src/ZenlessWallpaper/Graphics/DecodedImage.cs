namespace ZenlessWallpaper.Graphics;

/// <summary>
/// A decoded BGRA32 image. <see cref="Pixels"/> is treated as immutable once
/// constructed, so the same instance can be shared across threads and uploaded
/// to a device later on the UI thread.
/// </summary>
internal readonly record struct DecodedImage(
    int Width,
    int Height,
    int Stride,
    byte[] Pixels);
