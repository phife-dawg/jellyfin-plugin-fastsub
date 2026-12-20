using System;
using System.Collections.Generic;
using System.Threading;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// Calls into Jellyfin's own subtitle encoder, per cache folder. The encoder holds its per-output locks for the whole
/// ffmpeg run, so PREPARE (<see cref="Preparer"/>) starts no run for a folder while a call may be extracting there. With
/// the second rules it also puts no files into a folder while any call is in it. Never throws.
/// </summary>
internal sealed class InFlightCalls
{
    /// <summary>Longest time a call waits for a commit, in milliseconds.</summary>
    private const int CommitWait = 10_000;

    /// <summary>
    /// Longest time a commit waits for calls that found their files in the cache, in milliseconds. They take a few. One that
    /// takes longer is extracting after all.
    /// </summary>
    private const int CallWait = 1_000;

    private readonly object _sync = new object();
    private readonly BoundedCache<string, (FileVersion Version, string Streams)> _written = new BoundedCache<string, (FileVersion, string)>(512);
    private readonly Dictionary<string, (int All, int Extracting)> _counts = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
    private readonly HashSet<string> _committing = new HashSet<string>(StringComparer.Ordinal);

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

    /// <summary>
    /// Counts a call. While a run is putting its files into the folder, this waits for it: that takes milliseconds, and
    /// ffmpeg must not start in the middle of it. The wait is limited, so that a disk that hangs cannot hold the request.
    /// </summary>
    /// <param name="folder">The cache folder of the media source.</param>
    /// <param name="mayExtract">True if PREPARE left streams stale, so that the built-in is expected to start ffmpeg.</param>
    public void Enter(string folder, bool mayExtract)
    {
        try
        {
            lock (_sync)
            {
                WaitUntil(CommitWait, () => !_committing.Contains(folder));
                if (mayExtract)
                {
                    _written.Remove(folder);        // the built-in may write there now, and rightly so
                }

                (int all, int extracting) = _counts.GetValueOrDefault(folder);
                _counts[folder] = (all + 1, extracting + (mayExtract ? 1 : 0));
            }
        }
        catch (Exception)
        {
            // never throws
        }
    }

    /// <summary>The end of a call, with the arguments of its <see cref="Enter"/>.</summary>
    public void Exit(string folder, bool mayExtract)
    {
        try
        {
            lock (_sync)
            {
                if (_counts.TryGetValue(folder, out (int All, int Extracting) count))
                {
                    if (count.All <= 1)
                    {
                        _counts.Remove(folder);
                    }
                    else
                    {
                        _counts[folder] = (count.All - 1, count.Extracting - (mayExtract ? 1 : 0));
                    }

                    Monitor.PulseAll(_sync);
                }
            }
        }
        catch (Exception)
        {
            // never throws
        }
    }

    /// <summary>True while a call that may be extracting is in flight for the folder.</summary>
    public bool Any(string folder)
    {
        try
        {
            lock (_sync)
            {
                return _counts.TryGetValue(folder, out (int All, int Extracting) count) && count.Extracting > 0;
            }
        }
        catch (Exception)
        {
            // Unknown: behave as if a call were in flight, which only ever means "do nothing".
            return true;
        }
    }

    /// <summary>
    /// True if no call is in flight for the folder; none can begin then until <see cref="EndCommit"/>. False if one is and
    /// does not end soon, or if another run holds the folder.
    /// </summary>
    public bool TryBeginCommit(string folder)
    {
        try
        {
            lock (_sync)
            {
                WaitUntil(CallWait, () => !_counts.TryGetValue(folder, out (int All, int Extracting) count) || count.Extracting > 0);
                if (_counts.ContainsKey(folder) || !_committing.Add(folder))
                {
                    return false;
                }

                _written.Remove(folder);            // what is there is about to be replaced
                return true;
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Only after a <see cref="TryBeginCommit"/> that returned true.</summary>
    public void EndCommit(string folder)
    {
        try
        {
            lock (_sync)
            {
                _committing.Remove(folder);
                Monitor.PulseAll(_sync);
            }
        }
        catch (Exception)
        {
            // never throws
        }
    }

    /// <summary>
    /// Remembers, during a commit, what the files in the folder are being made for. Forgotten when another commit begins, or
    /// a call that may extract.
    /// </summary>
    public void Wrote(string folder, FileVersion version, string streams)
    {
        lock (_sync)
        {
            _written.Set(folder, (version, streams));
        }
    }

    /// <summary>
    /// True if FastSub was the last to write to the folder, as far as it knows, and made the files for exactly this version of
    /// the video and these streams.
    /// </summary>
    public bool WroteLast(string folder, FileVersion version, string streams)
    {
        lock (_sync)
        {
            return _written.TryGet(folder, out (FileVersion Version, string Streams) last) && last.Version.Equals(version) && string.Equals(last.Streams, streams, StringComparison.Ordinal);
        }
    }

    /// <summary>Forgets what was last written to the folder. True for the one caller that made it so.</summary>
    public bool ForgetWritten(string folder)
    {
        lock (_sync)
        {
            bool known = _written.ContainsKey(folder);
            _written.Remove(folder);
            return known;
        }
    }

    /// <summary>After a configuration change: the built-in may have extracted while FastSub was off.</summary>
    public void ForgetWritten()
    {
        lock (_sync)
        {
            _written.Clear();
        }
    }

    // Inside the lock, which is released while waiting.
    private void WaitUntil(int milliseconds, Func<bool> condition)
    {
        long giveUp = Environment.TickCount64 + milliseconds;
        while (!condition())
        {
            long left = giveUp - Environment.TickCount64;
            if (left <= 0 || !Monitor.Wait(_sync, (int)left))
            {
                return;
            }
        }
    }
}
