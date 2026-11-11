using System.Windows.Threading;
using ZenlessWallpaper.Services;

namespace ZenlessWallpaper.Graphics;

/// <summary>
/// Owns one dedicated STA thread used only for image decoding. WPF imaging
/// needs an STA apartment, but it must not run on the UI dispatcher: decoding
/// large PNGs there is what froze the C6 toggle.
/// </summary>
internal sealed class StaImageLoader : IDisposable
{
    private static readonly Lazy<StaImageLoader> LazyShared = new(
        static () => new StaImageLoader(),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static StaImageLoader Shared => LazyShared.Value;

    private readonly Dispatcher _dispatcher;
    private readonly Thread _thread;
    private readonly object _gate = new();
    private bool _disposed;

    private StaImageLoader()
    {
        var ready = new TaskCompletionSource<Dispatcher>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        _thread = new Thread(() =>
        {
            ready.TrySetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "RevealImageLoader",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _dispatcher = ready.Task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Decodes every path that is not already cached on the worker thread.
    /// Per-path failures are logged and omitted from the result; the caller
    /// resumes on its own synchronization context.
    /// </summary>
    internal Task<IReadOnlyDictionary<string, DecodedImage>> DecodeManyAsync(
        IReadOnlyList<string> normalizedPaths,
        ImageDecodeCache cache,
        CancellationToken ct)
    {
        if (normalizedPaths is null || normalizedPaths.Count == 0)
        {
            return Task.FromResult<IReadOnlyDictionary<string, DecodedImage>>(
                new Dictionary<string, DecodedImage>(StringComparer.OrdinalIgnoreCase));
        }

        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyDictionary<string, DecodedImage>>(ct);
        }

        var completion = new TaskCompletionSource<IReadOnlyDictionary<string, DecodedImage>>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        DispatcherOperation operation;
        try
        {
            operation = _dispatcher.BeginInvoke(
                DispatcherPriority.Normal,
                new Action(() => DecodeOnWorker(normalizedPaths, cache, ct, completion)));
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
            return completion.Task;
        }

        operation.Aborted += (_, _) => completion.TrySetCanceled();
        return completion.Task;
    }

    private static void DecodeOnWorker(
        IReadOnlyList<string> normalizedPaths,
        ImageDecodeCache cache,
        CancellationToken ct,
        TaskCompletionSource<IReadOnlyDictionary<string, DecodedImage>> completion)
    {
        var decoded = new Dictionary<string, DecodedImage>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var path in normalizedPaths)
        {
            if (ct.IsCancellationRequested)
            {
                completion.TrySetCanceled(ct);
                return;
            }

            try
            {
                var info = new FileInfo(path);
                var lastWriteUtcTicks = info.LastWriteTimeUtc.Ticks;
                var length = info.Length;

                if (cache.TryGet(path, lastWriteUtcTicks, length, out var cached))
                {
                    decoded[path] = cached;
                    continue;
                }

                var image = ImageDecoder.Decode(path);
                cache.Add(path, lastWriteUtcTicks, length, image);
                decoded[path] = image;
            }
            catch (Exception exception)
            {
                LogService.Warn(
                    $"Reveal image preload failed for '{path}': " +
                    $"{exception.GetType().Name}: {exception.Message}");
            }
        }

        if (ct.IsCancellationRequested)
        {
            completion.TrySetCanceled(ct);
            return;
        }

        completion.TrySetResult(decoded);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        try
        {
            _dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
            _thread.Join(TimeSpan.FromSeconds(2));
        }
        catch (Exception exception)
        {
            LogService.Warn(
                $"Reveal image loader shutdown failed: " +
                $"{exception.GetType().Name}: {exception.Message}");
        }
    }
}
