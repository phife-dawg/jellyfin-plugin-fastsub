using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// A dictionary and an insertion-order queue under one lock. When full it drops the oldest quarter.
/// Reads do not reorder anything. Entries carry their own expiry where they have one; the cache does not look at it.
/// </summary>
internal sealed class BoundedCache<TKey, TValue>
    where TKey : notnull
{
    private readonly object _sync = new object();
    private readonly Dictionary<TKey, TValue> _map;
    private readonly Queue<TKey> _order;
    private readonly int _capacity;

    public BoundedCache(int capacity)
    {
        _capacity = capacity < 4 ? 4 : capacity;
        _map = new Dictionary<TKey, TValue>();
        _order = new Queue<TKey>();
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _map.Count;
            }
        }
    }

    public bool TryGet(TKey key, out TValue value)
    {
        lock (_sync)
        {
            return _map.TryGetValue(key, out value!);
        }
    }

    public bool ContainsKey(TKey key)
    {
        lock (_sync)
        {
            return _map.ContainsKey(key);
        }
    }

    /// <summary>Adds or replaces. A replaced entry keeps its place in the eviction order.</summary>
    public void Set(TKey key, TValue value)
    {
        lock (_sync)
        {
            if (_map.ContainsKey(key))
            {
                _map[key] = value;
                return;
            }

            if (_map.Count >= _capacity)
            {
                Evict();
            }

            _map[key] = value;
            _order.Enqueue(key);
            if (_order.Count > (2 * _capacity) + 16)
            {
                Compact();
            }
        }
    }

    /// <summary>Adds the entry if the key is new. Returns true if it was added.</summary>
    public bool TryAdd(TKey key, TValue value)
    {
        lock (_sync)
        {
            if (_map.ContainsKey(key))
            {
                return false;
            }

            if (_map.Count >= _capacity)
            {
                Evict();
            }

            _map[key] = value;
            _order.Enqueue(key);
            if (_order.Count > (2 * _capacity) + 16)
            {
                Compact();
            }

            return true;
        }
    }

    public void Remove(TKey key)
    {
        lock (_sync)
        {
            // The key stays in the queue; Evict skips keys that are gone and Compact drops them.
            _map.Remove(key);
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _map.Clear();
            _order.Clear();
        }
    }

    // Drops the oldest quarter of the live entries.
    private void Evict()
    {
        int toDrop = Math.Max(1, _capacity / 4);
        while (toDrop > 0 && _order.Count > 0)
        {
            TKey oldest = _order.Dequeue();
            if (_map.Remove(oldest))
            {
                toDrop--;
            }
        }

        if (_order.Count == 0 && _map.Count > 0)
        {
            // Cannot happen (every live key is queued), but a cache must never grow without bound.
            _map.Clear();
        }
    }

    // Rebuilds the queue without the keys that were removed, keeping the first position of each live key.
    private void Compact()
    {
        var seen = new HashSet<TKey>();
        var kept = new List<TKey>(_map.Count);
        foreach (TKey key in _order)
        {
            if (_map.ContainsKey(key) && seen.Add(key))
            {
                kept.Add(key);
            }
        }

        _order.Clear();
        foreach (TKey key in kept)
        {
            _order.Enqueue(key);
        }
    }
}

/// <summary>What PREPARE (<see cref="Preparer"/>) concluded about one media source. Only ever a reason to do nothing.</summary>
internal abstract class Verdict
{
    protected Verdict(long expiresAt)
    {
        ExpiresAt = expiresAt;
    }

    /// <summary>Monotonic milliseconds (ShellLimits.Clock).</summary>
    public long ExpiresAt { get; }
}

/// <summary>Remote source, disc image, or no extractable stream: nothing the fast path could ever do.</summary>
internal sealed class NothingToDoVerdict : Verdict
{
    public NothingToDoVerdict(long expiresAt)
        : base(expiresAt)
    {
    }
}

/// <summary>Every extractable stream was fresh by the built-in's own rule for this version of the file.</summary>
internal sealed class AllFreshVerdict : Verdict
{
    public AllFreshVerdict(FileVersion version, string sourcePath, (int Index, string CachePath)[] required, string? streams, long expiresAt)
        : base(expiresAt)
    {
        Streams = streams;
        Version = version;
        SourcePath = sourcePath;
        Required = required;
    }

    public FileVersion Version { get; }

    /// <summary>The source path as it was given when the verdict was made. Used when a request carries no path.</summary>
    public string SourcePath { get; }

    /// <summary>The cache files that were verified fresh, in MediaStreams order. Never empty.</summary>
    public (int Index, string CachePath)[] Required { get; }

    /// <summary>The path and the streams the verdict is about (<see cref="CacheRules.DescribeStreams"/>); null if it does not depend on them.</summary>
    public string? Streams { get; }
}

/// <summary>
/// Verdicts per media source and skip entries per stream. Keys are only ever ids of a MediaSourceInfo that PREPARE
/// itself examined, never an id taken from a request: otherwise a client could switch PREPARE off for a source.
/// </summary>
internal sealed class VerdictCache
{
    private readonly ShellLimits _limits;
    private readonly BoundedCache<Guid, Verdict> _verdicts;
    private readonly BoundedCache<(Guid SourceId, int StreamIndex), long> _skips;

    public VerdictCache(ShellLimits limits)
    {
        _limits = limits;
        _verdicts = new BoundedCache<Guid, Verdict>(limits.VerdictCapacity);
        _skips = new BoundedCache<(Guid, int), long>(limits.SkipCapacity);
    }

    public int VerdictCount => _verdicts.Count;

    public int SkipCount => _skips.Count;

    /// <summary>The verdict for the source if one exists and has not expired.</summary>
    public bool TryGetValid(Guid sourceId, out Verdict verdict)
    {
        if (_verdicts.TryGet(sourceId, out verdict) && _limits.Now() < verdict.ExpiresAt)
        {
            return true;
        }

        verdict = null!;
        return false;
    }

    public void SetNothingToDo(Guid sourceId)
        => _verdicts.Set(sourceId, new NothingToDoVerdict(_limits.Now() + ShellLimits.ToMilliseconds(_limits.VerdictTtl)));

    public void SetAllFresh(Guid sourceId, FileVersion version, string sourcePath, (int Index, string CachePath)[] required, string? streams)
        => _verdicts.Set(sourceId, new AllFreshVerdict(version, sourcePath, required, streams, _limits.Now() + ShellLimits.ToMilliseconds(_limits.VerdictTtl)));

    public void Remove(Guid sourceId) => _verdicts.Remove(sourceId);

    /// <summary>True while the stream is remembered as an ordinary external subtitle file, which needs no extraction.</summary>
    public bool IsSkipped(Guid sourceId, int streamIndex)
        => _skips.TryGet((sourceId, streamIndex), out long expiresAt) && _limits.Now() < expiresAt;

    public void SetSkip(Guid sourceId, int streamIndex)
        => _skips.Set((sourceId, streamIndex), _limits.Now() + ShellLimits.ToMilliseconds(_limits.VerdictTtl));

    /// <summary>Called on a configuration change. Skip entries do not depend on the configuration and stay.</summary>
    public void ClearVerdicts() => _verdicts.Clear();
}
