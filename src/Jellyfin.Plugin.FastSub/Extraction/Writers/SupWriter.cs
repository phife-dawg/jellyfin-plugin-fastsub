// PGS (.sup) output: what ffmpeg's sup muxer writes for a Matroska PGS block with -c:s copy.
// The block is validated as a whole first. A block with one or two bytes left after its last segment fails the request
// instead of being cut: ffmpeg's muxer reports an error for such a block and leaves an incomplete file.

using System;
using System.Buffers.Binary;

namespace Jellyfin.Plugin.FastSub.Extraction.Writers;

internal enum SupCheck
{
    Ok,
    TruncatedSegment,
    TrailingBytes,
}

internal static class SupWriter
{
    public const int HeaderBytes = 10;

    /// <summary>
    /// First pass: validates the whole block and says how many bytes will be written for it (headers included).
    /// </summary>
    public static SupCheck Measure(ReadOnlySpan<byte> payload, out long outputBytes)
    {
        outputBytes = 0;
        ReadOnlySpan<byte> q = payload;
        while (q.Length > 2)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian(q.Slice(1, 2)) + 3;
            if (length > q.Length)
            {
                return SupCheck.TruncatedSegment;
            }

            outputBytes += HeaderBytes + length;
            q = q.Slice(length);
        }

        return q.Length != 0 ? SupCheck.TrailingBytes : SupCheck.Ok;
    }

    /// <summary>
    /// 'P' 'G', then the timestamp twice, big-endian: milliseconds to 90 kHz, truncated to the 32 bits of the field.
    /// </summary>
    public static void FormatHeader(long cueTimeMs, Span<byte> header)
    {
        uint pts = unchecked((uint)(cueTimeMs * 90));
        header[0] = (byte)'P';
        header[1] = (byte)'G';
        BinaryPrimitives.WriteUInt32BigEndian(header.Slice(2, 4), pts);
        BinaryPrimitives.WriteUInt32BigEndian(header.Slice(6, 4), pts);
    }

    /// <summary>
    /// Second pass: yields the next segment of a block that Measure accepted. Usage:
    /// <c>while (SupWriter.NextSegment(ref rest, out segment)) { write header; write segment; }</c>
    /// </summary>
    public static bool NextSegment(ref ReadOnlySpan<byte> rest, out ReadOnlySpan<byte> segment)
    {
        if (rest.Length <= 2)
        {
            segment = default;
            return false;
        }

        int length = BinaryPrimitives.ReadUInt16BigEndian(rest.Slice(1, 2)) + 3;
        segment = rest.Slice(0, length);
        rest = rest.Slice(length);
        return true;
    }
}
