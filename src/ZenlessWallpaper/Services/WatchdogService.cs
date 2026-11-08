using System.Windows.Threading;

namespace ZenlessWallpaper.Services;

/// <summary>
/// Two-second UI-thread watchdog. The supplied callback returns true when it
/// performed a recovery, which is used for logging and debounce decisions.
/// </summary>
internal sealed class WatchdogService : IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly Func<bool> _check;
    private bool _disposed;

    public WatchdogService(Func<bool> check)
    {
        _check = check ?? throw new ArgumentNullException(nameof(check));
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _timer.Tick += OnTick;
    }

    public void Start()
    {
        if (!_disposed)
        {
            _timer.Start();
        }
    }

    public void Stop()
    {
        _timer.Stop();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
    }

    private void OnTick(object? sender, EventArgs args)
    {
        try
        {
            _check();
        }
        catch (Exception exception)
        {
            LogService.Exception("Watchdog check failed", exception);
        }
    }
}
