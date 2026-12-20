// What the run knows about each cluster that holds a wanted block: the distinct cluster positions of all wants in one
// sorted long[], found by binary search, with a parallel byte[] for the length of the cluster's size field (0 = not yet
// known). Arrays instead of a dictionary keep the memory small and known in advance.
//
// A second parallel array holds, per cluster, its timestamp: "cue time - block relative timestamp" of the first block
// processed there, which is the cluster's timestamp if the index is honest.
//
// The free cluster check. No read is ever issued just to check a cluster's header: that would be one more seek for
// nearly every cluster. But a span that was read anyway may contain the first bytes of a cluster the index names (the
// header of the cluster that follows a wanted block can lie inside the 96 KiB window behind that block). Where it does,
// the coordinator examines those bytes before it processes the span's blocks, and the timestamp array then holds the
// value of the cluster's own Timestamp element instead. One more byte per cluster holds what was found and the length
// of the size field as the header has it, and four the size the header states.
// In all: 22 bytes per cluster.

using System;
using Jellyfin.Plugin.FastSub.Extraction.Ebml;

namespace Jellyfin.Plugin.FastSub.Extraction.Pipeline;

/// <summary>What is known about a cluster's header from bytes that were read anyway.</summary>
internal enum ClusterCheck : byte
{
    /// <summary>The header did not lie inside any span read so far: nothing is known. The usual case.</summary>
    None = 0,

    /// <summary>A Cluster element whose first child is a Timestamp of 1 to 8 bytes.</summary>
    Ok = 2,

    /// <summary>The index does not point at a Cluster element.</summary>
    NotACluster = 3,

    /// <summary>A Cluster whose first child is a block: ffmpeg gives that block a time without the cluster's Timestamp.</summary>
    BlockFirst = 4,

    /// <summary>
    /// A Cluster whose first child is neither a readable Timestamp nor a block (a Void or a CRC-32 in front of the
    /// Timestamp is legal). Its size is known, its timestamp is not.
    /// </summary>
    TimestampNotFirst = 5,
}

/// <summary>
/// The first bytes of a Cluster: ID, size field, and the Timestamp element that mkvmerge writes as the cluster's first
/// child. ffmpeg adds a block's own relative timestamp to this value; the fast path writes the cue's time. The two agree
/// only if cue time - relative timestamp is this value.
/// </summary>
internal static class ClusterHeader
{
    /// <summary>4 (ID) + 8 (size) + 1 (Timestamp ID) + 1 (its size) + 8 (its value) = 22, rounded up.</summary>
    public const int ProbeBytes = 24;

    /// <param name="head">The first bytes of what the index calls a cluster (up to <see cref="ProbeBytes"/>).</param>
    /// <param name="sizeLength">Length of the cluster's size field, 1 to 8.</param>
    /// <param name="size">The size the field states for the cluster's content; -1 for a cluster of unknown size.</param>
    /// <param name="timestamp">Value of the Timestamp element.</param>
    public static ClusterCheck Parse(ReadOnlySpan<byte> head, out int sizeLength, out long size, out long timestamp)
    {
        sizeLength = 0;
        size = -1;
        timestamp = 0;
        if (!EbmlReader.TryReadId(head, 0, out uint id, out int n1) || id != MatroskaIds.Cluster
            || !EbmlReader.TryReadSize(head, n1, out size, out int n2))
        {
            size = -1;
            return ClusterCheck.NotACluster;
        }

        sizeLength = n2;
        int child = n1 + n2;
        if (!EbmlReader.TryReadId(head, child, out uint childId, out int c1))
        {
            return ClusterCheck.TimestampNotFirst;
        }

        if (childId == MatroskaIds.SimpleBlock || childId == MatroskaIds.BlockGroup)
        {
            return ClusterCheck.BlockFirst;
        }

        if (childId != MatroskaIds.Timestamp
            || !EbmlReader.TryReadSize(head, child + c1, out long valueSize, out int c2)
            || valueSize < 1 || valueSize > 8 || valueSize > head.Length - (child + c1 + c2))
        {
            return ClusterCheck.TimestampNotFirst;
        }

        timestamp = EbmlReader.UintOf(head.Slice(child + c1 + c2, (int)valueSize));
        return ClusterCheck.Ok;
    }
}

internal sealed class ClusterTable
{
    /// <summary>Position (8), length of the size field (1), timestamp (8), state of the free check (1), stated size (4).</summary>
    public const int BytesPerCluster = 22;

    private const uint UnknownSize = uint.MaxValue;       // the header says "unknown size"
    private const uint HugeSize = uint.MaxValue - 1;      // the header states 4 GiB or more: treated as reaching past anything it is compared with

    private readonly long[] _positions;
    private readonly byte[] _sizeLength;
    private readonly long[] _timestamp;
    private readonly byte[] _check;          // low four bits: ClusterCheck; high four bits: size-field length per the cluster's own header (1..8)
    private readonly uint[] _statedSize;     // size of the cluster's content per its header; UnknownSize; HugeSize

    public ClusterTable(Want[] wants)
    {
        long[] positions = new long[wants.Length];
        for (int i = 0; i < wants.Length; i++)
        {
            positions[i] = wants[i].Cluster;
        }

        Array.Sort(positions);
        int count = 0;
        for (int i = 0; i < positions.Length; i++)
        {
            if (count == 0 || positions[i] != positions[count - 1])
            {
                positions[count++] = positions[i];
            }
        }

        _positions = positions;
        Count = count;
        _sizeLength = new byte[count];
        _timestamp = new long[count];
        _check = new byte[count];
        _statedSize = new uint[count];
    }

    /// <summary>Number of distinct clusters.</summary>
    public int Count { get; }

    /// <summary>Index of a cluster position that came from one of the wants this table was built from.</summary>
    public int Find(long clusterPosition)
    {
        int index = Array.BinarySearch(_positions, 0, Count, clusterPosition);
        if (index < 0)
        {
            throw new InvalidOperationException("a cluster position that is not in the table");
        }

        return index;
    }

    /// <summary>Length of the cluster's size field, 1 to 8; 0 while unknown.</summary>
    public int GetSizeLength(int index) => _sizeLength[index];

    public void SetSizeLength(int index, int length) => _sizeLength[index] = (byte)length;

    public long GetTimestamp(int index) => _timestamp[index];

    public void SetTimestamp(int index, long value) => _timestamp[index] = value;

    // ---- the free cluster check ----
    //
    // Threading: only the coordinator thread touches these entries (it examines the headers that lie inside a span after
    // the span has been handed to it, and reads the entries while it processes that span or a later one).

    /// <summary>Position of the cluster relative to the Segment's data.</summary>
    public long GetPosition(int index) => _positions[index];

    /// <summary>Index of the first cluster whose position is at or after <paramref name="clusterPosition"/>; Count if none.</summary>
    public int LowerBound(long clusterPosition)
    {
        int low = 0;
        int high = Count;
        while (low < high)
        {
            int middle = (int)(((uint)low + (uint)high) >> 1);
            if (_positions[middle] < clusterPosition)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    /// <param name="size">The size the header states for the cluster's content; negative: unknown size.</param>
    public void SetHeader(int index, ClusterCheck result, int sizeLength, long size, long timestamp)
    {
        _timestamp[index] = timestamp;
        _statedSize[index] = size < 0 ? UnknownSize : size >= HugeSize ? HugeSize : (uint)size;
        _check[index] = (byte)((int)result | (sizeLength << 4));
    }

    public ClusterCheck GetCheck(int index) => (ClusterCheck)(_check[index] & 0x0F);

    /// <summary>True if the cluster's header was examined and is a Cluster's: its size field and stated size are known.</summary>
    public bool HeaderKnown(int index)
    {
        ClusterCheck check = GetCheck(index);
        return check == ClusterCheck.Ok || check == ClusterCheck.BlockFirst || check == ClusterCheck.TimestampNotFirst;
    }

    /// <summary>Length of the size field as the cluster's own header has it. Valid only if <see cref="HeaderKnown"/>.</summary>
    public int GetHeaderSizeLength(int index) => _check[index] >> 4;

    /// <summary>Valid only if <see cref="HeaderKnown"/>.</summary>
    public bool HeaderSaysUnknownSize(int index) => _statedSize[index] == UnknownSize;

    /// <summary>
    /// Valid only if <see cref="HeaderKnown"/>. First file offset behind the cluster as its header states it. long.MaxValue for a cluster of unknown size;
    /// long.MaxValue - 1 for one that states 4 GiB or more (no real cluster does: it then reaches past anything it is
    /// compared with, except "unknown").
    /// </summary>
    public long GetEnd(int index, long segmentStart)
    {
        uint size = _statedSize[index];
        if (size == UnknownSize)
        {
            return long.MaxValue;
        }

        if (size == HugeSize)
        {
            return long.MaxValue - 1;
        }

        // ID (4 bytes), size field, content. Positions were validated against the file length when the wants were built.
        return segmentStart + _positions[index] + 4 + GetHeaderSizeLength(index) + size;
    }
}
