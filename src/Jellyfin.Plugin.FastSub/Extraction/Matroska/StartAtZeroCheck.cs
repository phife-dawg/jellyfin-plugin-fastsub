// The start check: confirms that ffmpeg would use 0 as the start time of the file.
//
// ffmpeg subtracts the file's start time from every timestamp it writes. With no codec delay and an audio or video
// stream that starts at 0, that offset is exactly 0, and the cue times can be written as they are.
// The check walks the blocks from the first cluster on; anything unexpected, or reaching the end of the buffer, is
// "no".
//
// A block with timestamp 0 somewhere in the buffer is not enough. ffmpeg decides the start time from the packets it
// meets while it probes the file, and stops probing once it has seen about five seconds of a stream: a block at 0
// stored behind many later blocks may lie beyond that point. ffmpeg 8.1.3 then takes a later start time, and every cue
// is shifted. The answer is therefore yes only if the FIRST audio or video block in file order has timestamp 0. On the
// same walk, it is no if a block of any other track at 1 s or later is stored in front of that block (muxers do not
// normally write this; it costs nothing to see).

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Jellyfin.Plugin.FastSub.Extraction.Ebml;

namespace Jellyfin.Plugin.FastSub.Extraction.Matroska;

/// <summary>Why the start check answered as it did.</summary>
internal enum StartVerdict
{
    /// <summary>The first audio or video block in file order has timestamp 0.</summary>
    StartsAtZero,

    /// <summary>The walk met something it could not read, or the buffer ended before an audio or video block.</summary>
    NotConfirmed,

    /// <summary>The first audio or video block in file order has another timestamp.</summary>
    FirstBlockNotAtZero,

    /// <summary>A block of another track at 1 s or later is stored in front of the first audio or video block.</summary>
    LateBlockFirst,
}

internal static class StartAtZeroCheck
{
    public const int ReadBytes = 1 << 20;

    /// <summary>A block at or after this time, stored in front of the first audio or video block, makes the answer "no".</summary>
    public const long LateBlockMs = 1000;

    public static bool Run(ReadOnlySpan<byte> buffer, Dictionary<long, TrackInfo> byNumber)
    {
        return Run(buffer, byNumber, out _, out _);
    }

    /// <param name="buffer">Up to 1 MiB read at the first Cluster.</param>
    /// <param name="byNumber">Track by TrackNumber. MatroskaIndex has already declined files in which two tracks share a number.</param>
    /// <param name="why">The reason for the answer.</param>
    /// <param name="firstTimestamp">Timestamp of the first audio or video block, where <paramref name="why"/> is FirstBlockNotAtZero.</param>
    public static bool Run(ReadOnlySpan<byte> buffer, Dictionary<long, TrackInfo> byNumber, out StartVerdict why, out long firstTimestamp)
    {
        why = StartVerdict.NotConfirmed;
        firstTimestamp = 0;
        bool sawLateBlock = false;
        int pos = 0;
        long clusterTimestamp = -1;
        while (pos < buffer.Length)
        {
            if (!EbmlReader.TryReadId(buffer, pos, out uint id, out int n1))
            {
                return false;
            }

            if (!EbmlReader.TryReadSize(buffer, pos + n1, out long size, out int n2))
            {
                return false;
            }

            int dataStart = pos + n1 + n2;
            if (id == MatroskaIds.Cluster)
            {
                pos = dataStart;
                clusterTimestamp = -1;
                continue;
            }

            if (size < 0)
            {
                return false;
            }

            if (id == MatroskaIds.Timestamp)
            {
                if (size > buffer.Length - dataStart)
                {
                    return false;
                }

                clusterTimestamp = EbmlReader.UintOf(buffer.Slice(dataStart, (int)size));
            }
            else if (id == MatroskaIds.SimpleBlock || id == MatroskaIds.BlockGroup)
            {
                int blockStart = dataStart;
                if (id == MatroskaIds.BlockGroup)
                {
                    blockStart = -1;
                    long q = dataStart;
                    long end = dataStart + size;
                    while (q < end && q < buffer.Length)
                    {
                        if (!EbmlReader.TryReadId(buffer, (int)q, out uint childId, out int c1))
                        {
                            return false;
                        }

                        if (!EbmlReader.TryReadSize(buffer, (int)q + c1, out long childSize, out int c2) || childSize < 0)
                        {
                            return false;
                        }

                        if (childId == MatroskaIds.Block)
                        {
                            blockStart = (int)q + c1 + c2;
                            break;
                        }

                        q += c1 + c2 + childSize;
                    }

                    if (blockStart < 0)
                    {
                        return false;
                    }
                }

                if (!EbmlReader.TryReadSize(buffer, blockStart, out long trackNumber, out int tl)
                    || blockStart + tl + 2 > buffer.Length
                    || clusterTimestamp < 0)
                {
                    return false;
                }

                long relative = BinaryPrimitives.ReadInt16BigEndian(buffer.Slice(blockStart + tl, 2));
                long timestamp = clusterTimestamp + relative;
                if (byNumber.TryGetValue(trackNumber, out TrackInfo? track)
                    && (track.Type == MatroskaIds.TrackTypeVideo || track.Type == MatroskaIds.TrackTypeAudio))
                {
                    // The first audio or video block in file order decides, whatever follows it.
                    if (timestamp != 0)
                    {
                        why = StartVerdict.FirstBlockNotAtZero;
                        firstTimestamp = timestamp;
                        return false;
                    }

                    if (sawLateBlock)
                    {
                        why = StartVerdict.LateBlockFirst;
                        return false;
                    }

                    why = StartVerdict.StartsAtZero;
                    return true;
                }

                // A block of a subtitle track, of a track of another type, or of a number Tracks does not define (which
                // FindBlockOfUndefinedTrack then reports).
                if (timestamp >= LateBlockMs)
                {
                    sawLateBlock = true;
                }
            }

            if (size > buffer.Length - dataStart)
            {
                return false;
            }

            pos = dataStart + (int)size;
        }

        return false;
    }

    /// <summary>
    /// Walks the same bytes once more, element by element, and reports the first block whose track number is not in
    /// <paramref name="byNumber"/>: ffmpeg fails such a block and then loses the rest of its cluster. The walk stops
    /// silently at anything it cannot read (the buffer usually ends inside an element), so it can only add a reason to
    /// decline, never remove one.
    /// </summary>
    public static bool FindBlockOfUndefinedTrack(ReadOnlySpan<byte> buffer, Dictionary<long, TrackInfo> byNumber, out long trackNumber)
    {
        trackNumber = 0;
        int pos = 0;
        while (pos < buffer.Length)
        {
            if (!EbmlReader.TryReadId(buffer, pos, out uint id, out int n1) || !EbmlReader.TryReadSize(buffer, pos + n1, out long size, out int n2))
            {
                return false;
            }

            int dataStart = pos + n1 + n2;
            if (id == MatroskaIds.Cluster)
            {
                pos = dataStart;
                continue;
            }

            if (size < 0)
            {
                return false;
            }

            int blockStart = -1;
            if (id == MatroskaIds.SimpleBlock)
            {
                blockStart = dataStart;
            }
            else if (id == MatroskaIds.BlockGroup)
            {
                long q = dataStart;
                long end = Math.Min(dataStart + size, buffer.Length);
                while (q < end)
                {
                    if (!EbmlReader.TryReadId(buffer, (int)q, out uint childId, out int c1)
                        || !EbmlReader.TryReadSize(buffer, (int)q + c1, out long childSize, out int c2) || childSize < 0)
                    {
                        return false;
                    }

                    if (childId == MatroskaIds.Block)
                    {
                        blockStart = (int)q + c1 + c2;
                        break;
                    }

                    q += c1 + c2 + childSize;
                }
            }

            if (blockStart >= 0)
            {
                if (!EbmlReader.TryReadSize(buffer, blockStart, out long number, out _))
                {
                    return false;
                }

                if (!byNumber.ContainsKey(number))
                {
                    trackNumber = number;
                    return true;
                }
            }

            if (size > buffer.Length - dataStart)
            {
                return false;
            }

            pos = dataStart + (int)size;
        }

        return false;
    }
}
