namespace ZenlessWallpaper.Services;

internal sealed class CursorService
{
    public bool TryGetPosition(out int x, out int y)
    {
        if (Interop.NativeMethods.GetCursorPos(out var point))
        {
            x = point.X;
            y = point.Y;
            return true;
        }

        x = 0;
        y = 0;
        return false;
    }
}
