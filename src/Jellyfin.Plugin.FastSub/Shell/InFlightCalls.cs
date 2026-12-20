using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// Calls into Jellyfin's own subtitle encoder that may be extracting, per cache folder. The encoder holds its
/// per-output locks for the whole ffmpeg run, so PREPARE (<see cref="Preparer"/>) starts no run for a folder whose
/// count is above zero. Never throws.
/// </summary>
internal sealed class InFlightCalls
{
    private readonly object _sync = new object();
    private readonly Dictionary<string, int> _counts = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>Number of folders with at least one call in flight (tests).</summary>
    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _counts.Count;
            }
        }
    }

    public void Enter(string folder)
    {
        try
        {
            lock (_sync)
            {
                _counts.TryGetValue(folder, out int count);
                _counts[folder] = count + 1;
            }
        }
        catch (Exception)
        {
            // never throws
        }
    }

    public void Exit(string folder)
    {
        try
        {
            lock (_sync)
            {
                if (_counts.TryGetValue(folder, out int count))
                {
                    if (count <= 1)
                    {
                        _counts.Remove(folder);
                    }
                    else
                    {
                        _counts[folder] = count - 1;
                    }
                }
            }
        }
        catch (Exception)
        {
            // never throws
        }
    }

    public bool Any(string folder)
    {
        try
        {
            lock (_sync)
            {
                return _counts.ContainsKey(folder);
            }
        }
        catch (Exception)
        {
            // Unknown: behave as if a call were in flight, which only ever means "do nothing".
            return true;
        }
    }
}
