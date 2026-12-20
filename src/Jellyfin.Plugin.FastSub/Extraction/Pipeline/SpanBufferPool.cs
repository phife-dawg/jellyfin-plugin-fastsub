// Buffers for span reads, private to one run. Not ArrayPool<byte>.Shared: that would leave megabytes parked in the
// server's shared pool after the run. Not thread-safe: callers hold the run's monitor.

using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.FastSub.Extraction.Pipeline;

internal sealed class SpanBufferPool
{
    private static readonly int[] Classes = { 128 << 10, 256 << 10, 512 << 10, 1 << 20, 2 << 20, 4 << 20 };

    private readonly Stack<byte[]>[] _free = new Stack<byte[]>[Classes.Length];
    private readonly long _budget;
    private long _allocated;   // bytes of every buffer this pool has handed out or holds

    /// <param name="budget">What the pool may keep reachable: the read-ahead budget, or one buffer of the largest class if that is more.</param>
    public SpanBufferPool(long budget)
    {
        _budget = Math.Max(budget, Classes[Classes.Length - 1]);
        for (int i = 0; i < _free.Length; i++)
        {
            _free[i] = new Stack<byte[]>();
        }
    }

    public const int LargestClass = 4 << 20;

    /// <summary>
    /// Bytes of every array this pool has ever allocated. Bounded by twice the budget plus one buffer, however long the
    /// run is: a pool that allocates per span turns the whole read volume into large-object garbage. For tests.
    /// </summary>
    public long TotalAllocatedBytes { get; private set; }

    /// <summary>The smallest size class that holds <paramref name="bytes"/>.</summary>
    public static int ClassSize(long bytes)
    {
        foreach (int c in Classes)
        {
            if (bytes <= c)
            {
                return c;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(bytes), "a span larger than the largest buffer class");
    }

    /// <summary>
    /// The length of the buffer <see cref="Rent"/> would hand out for this class right now. The read-ahead budget is
    /// charged this, not the class size: a span can be given an idle buffer of a larger class.
    /// </summary>
    public int RentSize(int classSize)
    {
        int index = Array.IndexOf(Classes, classSize);
        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(classSize));
        }

        if (_free[index].Count > 0 || _allocated + classSize <= _budget)
        {
            return classSize;
        }

        for (int i = index + 1; i < Classes.Length; i++)
        {
            if (_free[i].Count > 0)
            {
                return Classes[i];
            }
        }

        return classSize;
    }

    /// <summary>A buffer of at least <paramref name="classSize"/> bytes; its length is what <see cref="RentSize"/> said.</summary>
    public byte[] Rent(int classSize)
    {
        int index = Array.IndexOf(Classes, classSize);
        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(classSize));
        }

        if (_free[index].Count > 0)
        {
            return _free[index].Pop();
        }

        if (_allocated + classSize > _budget)
        {
            // The pool is at its budget and nothing of this class is idle. An idle buffer of a larger class holds the
            // span as well and costs no allocation. Dropping idle buffers of other classes here, to allocate a new array
            // of the exact class, would make the pool itself a source of large-object garbage on files whose spans keep
            // changing size class: a large remux can have over 11,000 spans, several gigabytes in all.
            for (int i = index + 1; i < Classes.Length; i++)
            {
                if (_free[i].Count > 0)
                {
                    return _free[i].Pop();
                }
            }

            // Only smaller buffers are idle and none can hold this span: drop as many as needed, the larger ones first,
            // so that the buffers in use plus the idle ones never exceed the budget by more than the one being added.
            // Each buffer is dropped at most once and small ones are not allocated again while the pool is at its
            // budget, so what a run can drop in total is bounded by the budget, however long the run is.
            for (int i = index - 1; i >= 0 && _allocated + classSize > _budget; i--)
            {
                while (_free[i].Count > 0 && _allocated + classSize > _budget)
                {
                    _allocated -= _free[i].Pop().Length;
                }
            }
        }

        byte[] buffer = GC.AllocateUninitializedArray<byte>(classSize);
        _allocated += classSize;
        TotalAllocatedBytes += classSize;
        return buffer;
    }

    public void Return(byte[] buffer)
    {
        int index = Array.IndexOf(Classes, buffer.Length);
        if (index >= 0)
        {
            _free[index].Push(buffer);
        }
    }

    public void Clear()
    {
        foreach (Stack<byte[]> stack in _free)
        {
            stack.Clear();
        }

        _allocated = 0;
    }
}
