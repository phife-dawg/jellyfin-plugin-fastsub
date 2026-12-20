using System;
using System.Collections.Generic;
using System.Threading;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>How long a decline is remembered.</summary>
internal enum DeclineLifetime
{
    /// <summary>The reason describes the file: kept until evicted, the file version changes, or the configuration changes.</summary>
    Permanent = 0,

    /// <summary>An environmental failure: retried after TransientDeclineTtl.</summary>
    Transient = 1,

    /// <summary>A reason of the moment (Busy, SourceChanged): never cached.</summary>
    DoNotCache = 2,
}

/// <summary>
/// Declines, unstable sources, reasons already logged, and the InternalError breaker.
/// Every entry is only ever a reason to do nothing.
/// </summary>
internal sealed class DeclineCache
{
    private readonly ShellLimits _limits;
    private readonly BoundedCache<(FileVersion Version, string Signature), (string Reason, long ExpiresAt)> _declines;
    private readonly BoundedCache<Guid, long> _unstable;
    private readonly BoundedCache<(FileVersion Version, string Reason), bool> _logged;
    private readonly object _breakerSync = new object();
    private readonly Queue<long> _internalErrors = new Queue<long>();
    private int _tripped;

    public DeclineCache(ShellLimits limits)
    {
        _limits = limits;
        _declines = new BoundedCache<(FileVersion, string), (string, long)>(limits.DeclineCapacity);
        _unstable = new BoundedCache<Guid, long>(limits.UnstableCapacity);
        _logged = new BoundedCache<(FileVersion, string), bool>(limits.LoggedReasonCapacity);
    }

    /// <summary>True once InternalErrorLimit InternalError declines fell within InternalErrorWindow. Never reset.</summary>
    public bool BreakerTripped => Volatile.Read(ref _tripped) != 0;

    public int DeclineCount => _declines.Count;

    public int UnstableCount => _unstable.Count;

    public int LoggedCount => _logged.Count;

    /// <summary>True if this stale set of this file version was declined and the entry has not expired.</summary>
    public bool Contains(FileVersion version, string signature)
        => _declines.TryGet((version, signature), out (string Reason, long ExpiresAt) entry) && _limits.Now() < entry.ExpiresAt;

    public bool TryGetReason(FileVersion version, string signature, out string reason)
    {
        if (_declines.TryGet((version, signature), out (string Reason, long ExpiresAt) entry) && _limits.Now() < entry.ExpiresAt)
        {
            reason = entry.Reason;
            return true;
        }

        reason = string.Empty;
        return false;
    }

    public void Set(FileVersion version, string signature, string reason, DeclineLifetime lifetime)
    {
        if (lifetime == DeclineLifetime.DoNotCache)
        {
            return;
        }

        long expiresAt = lifetime == DeclineLifetime.Transient
            ? _limits.Now() + ShellLimits.ToMilliseconds(_limits.TransientDeclineTtl)
            : long.MaxValue;
        _declines.Set((version, signature), (reason, expiresAt));
    }

    /// <summary>Removes one decline (tests, and nothing else).</summary>
    public void Remove(FileVersion version, string signature) => _declines.Remove((version, signature));

    /// <summary>Called on a configuration change: AllowUnverified can turn a decline into a success.</summary>
    public void ClearDeclines() => _declines.Clear();

    public bool IsUnstable(Guid sourceId)
        => _unstable.TryGet(sourceId, out long expiresAt) && _limits.Now() < expiresAt;

    public void SetUnstable(Guid sourceId)
        => _unstable.Set(sourceId, _limits.Now() + ShellLimits.ToMilliseconds(_limits.UnstableSourceTtl));

    /// <summary>True the first time this reason is seen for this file version: the caller then logs one line.</summary>
    public bool MarkLogged(FileVersion version, string reason) => _logged.TryAdd((version, reason), true);

    /// <summary>
    /// Counts one InternalError decline. Returns true exactly once: on the call that trips the breaker.
    /// </summary>
    public bool CountInternalError()
    {
        long now = _limits.Now();
        long window = ShellLimits.ToMilliseconds(_limits.InternalErrorWindow);
        lock (_breakerSync)
        {
            if (_tripped != 0)
            {
                return false;
            }

            _internalErrors.Enqueue(now);
            while (_internalErrors.Count > 0 && now - _internalErrors.Peek() >= window)
            {
                _internalErrors.Dequeue();
            }

            if (_internalErrors.Count < _limits.InternalErrorLimit)
            {
                return false;
            }

            Volatile.Write(ref _tripped, 1);
            _internalErrors.Clear();
            return true;
        }
    }
}
