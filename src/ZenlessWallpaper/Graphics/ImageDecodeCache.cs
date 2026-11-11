using System.Globalization;

namespace ZenlessWallpaper.Graphics;

/// <summary>
/// Thread-safe LRU cache of decoded BGRA32 images. Entries are keyed by
/// normalized path, last-write ticks and file length so an edited file is not
/// served stale. Pixel arrays are treated as immutable.
/// </summary>
internal sealed class ImageDecodeCache
{
    internal const long DefaultBudgetBytes = 256L * 1024 * 1024;

    private readonly long _budgetBytes;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries =
        new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();
    private long _currentBytes;

    internal ImageDecodeCache(long budgetBytes = DefaultBudgetBytes)
    {
        _budgetBytes = budgetBytes > 0 ? budgetBytes : DefaultBudgetBytes;
    }

    internal long CurrentBytes
    {
        get
        {
            lock (_gate)
            {
                return _currentBytes;
            }
        }
    }

    internal bool TryGet(
        string path,
        long lastWriteUtcTicks,
        long length,
        out DecodedImage image)
    {
        var key = MakeKey(path, lastWriteUtcTicks, length);
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var node))
            {
                image = default;
                return false;
            }

            _lru.Remove(node);
            _lru.AddFirst(node);
            image = node.Value.Image;
            return true;
        }
    }

    internal void Add(
        string path,
        long lastWriteUtcTicks,
        long length,
        DecodedImage image)
    {
        var bytes = (long)image.Pixels.Length;
        if (bytes <= 0 || bytes > _budgetBytes)
        {
            // A single entry larger than the whole budget is never cached.
            return;
        }

        var normalizedPath = ImageDecoder.NormalizePath(path);
        var key = MakeKey(normalizedPath, lastWriteUtcTicks, length);

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                _currentBytes -= existing.Value.Bytes;
                _lru.Remove(existing);
                _entries.Remove(key);
            }

            var node = _lru.AddFirst(
                new Entry(key, normalizedPath, image, bytes));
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

    internal void Invalidate(string path)
    {
        var normalizedPath = ImageDecoder.NormalizePath(path);
        lock (_gate)
        {
            List<string>? remove = null;
            foreach (var pair in _entries)
            {
                if (string.Equals(
                        pair.Value.Value.Path,
                        normalizedPath,
                        StringComparison.OrdinalIgnoreCase))
                {
                    (remove ??= new List<string>()).Add(pair.Key);
                }
            }

            if (remove is null)
            {
                return;
            }

            foreach (var key in remove)
            {
                var node = _entries[key];
                _lru.Remove(node);
                _entries.Remove(key);
                _currentBytes -= node.Value.Bytes;
            }
        }
    }

    private static string MakeKey(string path, long lastWriteUtcTicks, long length)
    {
        var normalizedPath = ImageDecoder.NormalizePath(path);
        return string.Concat(
            normalizedPath,
            "|",
            lastWriteUtcTicks.ToString(CultureInfo.InvariantCulture),
            "|",
            length.ToString(CultureInfo.InvariantCulture));
    }

    private readonly record struct Entry(
        string Key,
        string Path,
        DecodedImage Image,
        long Bytes);
}
