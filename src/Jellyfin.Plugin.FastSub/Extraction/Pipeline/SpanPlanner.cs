// Wanted blocks and the spans that cover them. The planner is a cursor that yields the next span on demand: no table
// of spans exists.

using System.Collections.Generic;

namespace Jellyfin.Plugin.FastSub.Extraction.Pipeline;

/// <summary>One block to extract. 32 bytes, because a run can hold up to a million of them.</summary>
internal struct Want
{
    /// <summary>
    /// The block position if the cluster's size field were one byte long. The real position is up to 7 bytes further on.
    /// </summary>
    public long Off;

    /// <summary>Cue time in milliseconds.</summary>
    public long Time;

    /// <summary>Cluster position relative to the segment's data, as the cue entry gives it.</summary>
    public long Cluster;

    /// <summary>Index into the run's jobs.</summary>
    public int Job;

    /// <summary>Order of the cue entry in the Cues element. Makes the sort deterministic; Array.Sort is not stable.</summary>
    public int Sequence;
}

/// <summary>
/// Order of processing: by file offset. Wants at the same offset are ordered by job, then by cue entry, so that the
/// result does not depend on the sort algorithm.
/// </summary>
internal sealed class WantOrder : IComparer<Want>
{
    public static WantOrder Instance { get; } = new WantOrder();

    public int Compare(Want x, Want y)
    {
        if (x.Off != y.Off)
        {
            return x.Off < y.Off ? -1 : 1;
        }

        if (x.Job != y.Job)
        {
            return x.Job < y.Job ? -1 : 1;
        }

        return x.Sequence.CompareTo(y.Sequence);
    }
}

/// <summary>One read: file range [Start, End) covering wants [FirstWant, EndWant).</summary>
internal readonly record struct PlannedSpan(long Start, long End, int FirstWant, int EndWant);

/// <summary>
/// Groups wants into spans. A want joins the current span if off &lt;= span.end + gap and
/// off + window - span.start &lt;= maxSpan; otherwise it starts a new span [off, off + window).
/// </summary>
internal struct SpanPlanner
{
    private readonly Want[] _wants;
    private readonly long _window;
    private readonly long _gap;
    private readonly long _maxSpan;
    private int _next;

    public SpanPlanner(Want[] wants, ExtractionOptions options)
    {
        _wants = wants;
        _window = options.WindowBytes;
        _gap = options.GapBytes;
        _maxSpan = options.MaxSpanBytes;
        _next = 0;
    }

    public bool TryNext(out PlannedSpan span)
    {
        Want[] wants = _wants;
        if (_next >= wants.Length)
        {
            span = default;
            return false;
        }

        int first = _next;
        long start = wants[first].Off;
        long end = start + _window;
        int i = first + 1;
        while (i < wants.Length)
        {
            long off = wants[i].Off;
            if (off <= end + _gap && off + _window - start <= _maxSpan)
            {
                if (off + _window > end)
                {
                    end = off + _window;
                }

                i++;
            }
            else
            {
                break;
            }
        }

        _next = i;
        span = new PlannedSpan(start, end, first, i);
        return true;
    }
}
