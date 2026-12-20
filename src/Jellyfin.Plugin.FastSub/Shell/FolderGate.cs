using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// One leader per cache folder: the request that may run an extraction there. Requests that arrive meanwhile are
/// followers; they only wait for the leader. Keyed on the folder path, ordinal. An entry lives from the leader's
/// <see cref="TryEnter"/> until its run has quiesced, or until the leader leaves when it started no run.
/// Nothing here ever blocks, and nothing here throws.
/// </summary>
internal sealed class FolderGate
{
    private readonly object _sync = new object();
    private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

    /// <summary>Number of live entries (tests).</summary>
    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// No entry for the folder: creates one and returns it; the caller is the leader and <paramref name="leaderDone"/>
    /// is null. Otherwise returns null, and <paramref name="leaderDone"/> is the task that completes when the leading
    /// request will write nothing more. It may already be complete: an earlier run has not quiesced yet.
    /// </summary>
    public Entry? TryEnter(string folder, out Task? leaderDone)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(folder, out Entry? existing))
            {
                leaderDone = existing.Done;
                return null;
            }

            var entry = new Entry(folder);
            _entries.Add(folder, entry);
            leaderDone = null;
            return entry;
        }
    }

    /// <summary>The leading request will write nothing more: followers stop waiting. Idempotent.</summary>
    public void LeaderDone(Entry? entry)
    {
        try
        {
            entry?.Complete();
        }
        catch (Exception)
        {
            // TrySetResult does not throw; this guard is for the day it does.
        }
    }

    /// <summary>Removes the entry if the table still holds this very object. Completes its task first. Idempotent.</summary>
    public void Exit(Entry? entry)
    {
        if (entry is null)
        {
            return;
        }

        try
        {
            entry.Complete();
            lock (_sync)
            {
                if (_entries.TryGetValue(entry.Folder, out Entry? current) && ReferenceEquals(current, entry))
                {
                    _entries.Remove(entry.Folder);
                }
            }
        }
        catch (Exception)
        {
            // never throws
        }
    }

    internal sealed class Entry
    {
        // Continuations of followers must not run inline on the thread that completes the task: the leading request would
        // then do their work before its own.
        private readonly TaskCompletionSource _done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public Entry(string folder)
        {
            Folder = folder;
        }

        public string Folder { get; }

        public Task Done => _done.Task;

        public void Complete() => _done.TrySetResult();
    }
}
