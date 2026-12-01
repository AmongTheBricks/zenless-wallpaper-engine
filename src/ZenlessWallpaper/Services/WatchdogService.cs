using System.Windows.Threading;

namespace ZenlessWallpaper.Services;

/// <summary>
/// Two-second UI-thread watchdog. The supplied callback returns true when it
/// performed a recovery, which is used for logging and debounce decisions.
/// Async checks are single-flight: a slow tick never overlaps the next one.
/// </summary>
internal sealed class WatchdogService : IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly Func<Task<bool>> _check;
    private int _inFlight;
    private bool _disposed;

    public WatchdogService(Func<Task<bool>> check)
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

    private async void OnTick(object? sender, EventArgs args)
    {
        await RunTickAsync();
    }

    internal async Task RunTickAsync()
    {
        // A monitor query / async recovery can take longer than 2 s. Skip the
        // tick instead of stacking overlapping checks.
        if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
        {
            return;
        }

        try
        {
            await _check();
        }
        catch (Exception exception)
        {
            LogService.Exception("Watchdog check failed", exception);
        }
        finally
        {
            Interlocked.Exchange(ref _inFlight, 0);
        }
    }
}
