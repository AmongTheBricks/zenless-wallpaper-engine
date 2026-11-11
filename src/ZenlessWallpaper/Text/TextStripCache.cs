namespace ZenlessWallpaper.Text;

/// <summary>
/// Cache key for rasterized text strips. The text key already covers every
/// visible text property; scale and monitor pixel size cover the raster
/// geometry. C6 toggles do not change any of these, so their strips are reused.
/// </summary>
internal readonly record struct TextStripCacheKey(
    string TextKey,
    double TextScale,
    int MonitorWidthPx,
    int MonitorHeightPx);

/// <summary>
/// Thread-safe LRU cache of rasterized text strips with a byte budget based on
/// the summed <see cref="TextStrip.PixelsBgra32"/> lengths. Strips are
/// immutable, so callers may upload them to a device on any thread.
/// </summary>
internal sealed class TextStripCache
{
    internal const long DefaultBudgetBytes = 64L * 1024 * 1024;

    private readonly long _budgetBytes;
    private readonly object _gate = new();
    private readonly Dictionary<TextStripCacheKey, LinkedListNode<Entry>> _entries = new();
    private readonly LinkedList<Entry> _lru = new();
    private long _currentBytes;

    internal TextStripCache(long budgetBytes = DefaultBudgetBytes)
    {
        _budgetBytes = budgetBytes > 0 ? budgetBytes : DefaultBudgetBytes;
    }

    internal bool TryGet(
        TextStripCacheKey key,
        out IReadOnlyList<TextStrip> strips)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var node))
            {
                strips = Array.Empty<TextStrip>();
                return false;
            }

            _lru.Remove(node);
            _lru.AddFirst(node);
            strips = node.Value.Strips;
            return true;
        }
    }

    internal void Add(TextStripCacheKey key, IReadOnlyList<TextStrip> strips)
    {
        if (strips is null || strips.Count == 0)
        {
            return;
        }

        long bytes = 0;
        var copy = new TextStrip[strips.Count];
        for (var index = 0; index < strips.Count; index++)
        {
            copy[index] = strips[index];
            bytes += strips[index]?.PixelsBgra32.Length ?? 0;
        }

        if (bytes <= 0 || bytes > _budgetBytes)
        {
            // Empty or oversized entries are not worth caching.
            return;
        }

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                _currentBytes -= existing.Value.Bytes;
                _lru.Remove(existing);
                _entries.Remove(key);
            }

            var node = _lru.AddFirst(new Entry(key, copy, bytes));
            _entries[key] = node;
            _currentBytes += bytes;

            while (_currentBytes > _budgetBytes && _lru.Last is { } last)
            {
                _lru.RemoveLast();
                _entries.Remove(last.Value.Key);
                _currentBytes -= last.Value.Bytes;
            }
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _lru.Clear();
            _currentBytes = 0;
        }
    }

    private readonly record struct Entry(
        TextStripCacheKey Key,
        TextStrip[] Strips,
        long Bytes);
}
