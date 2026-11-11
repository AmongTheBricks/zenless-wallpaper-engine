namespace ZenlessWallpaper.Graphics;

/// <summary>
/// Thread-safe cache of compiled HLSL bytecode. Compiling is deterministic for
/// a fixed source/entry-point/profile, so bytecode can be shared across every
/// overlay; each overlay still creates its own shader objects on its own
/// device.
/// </summary>
internal sealed class ShaderBytecodeCache
{
    private const int DefaultCapacity = 8;

    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly Dictionary<Key, byte[]> _entries = new();
    private readonly LinkedList<Key> _order = new();

    internal ShaderBytecodeCache(int capacity = DefaultCapacity)
    {
        _capacity = capacity > 0 ? capacity : DefaultCapacity;
    }

    internal bool TryGet(
        string source,
        string entryPoint,
        string profile,
        out byte[] bytecode)
    {
        var key = new Key(source, entryPoint, profile);
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var bytes))
            {
                bytecode = Array.Empty<byte>();
                return false;
            }

            Touch(key);
            bytecode = bytes;
            return true;
        }
    }

    internal void Add(
        string source,
        string entryPoint,
        string profile,
        byte[] bytecode)
    {
        if (bytecode is null || bytecode.Length == 0)
        {
            return;
        }

        var key = new Key(source, entryPoint, profile);
        lock (_gate)
        {
            if (_entries.ContainsKey(key))
            {
                Touch(key);
                return;
            }

            _entries[key] = bytecode;
            _order.AddFirst(key);

            while (_entries.Count > _capacity && _order.Last is { } last)
            {
                _order.RemoveLast();
                _entries.Remove(last.Value);
            }
        }
    }

    private void Touch(Key key)
    {
        var node = _order.Find(key);
        if (node is null)
        {
            _order.AddFirst(key);
            return;
        }

        if (node != _order.First)
        {
            _order.Remove(node);
            _order.AddFirst(node);
        }
    }

    private readonly record struct Key(
        string Source,
        string EntryPoint,
        string Profile);
}
