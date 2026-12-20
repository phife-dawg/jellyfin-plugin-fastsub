// Decoding of a block's payload: zlib (compression algorithm 0), header stripping (3), or none. For zlib the Adler-32
// checksum of the output must be the last four bytes of the block, because .NET's ZLibStream accepts truncated streams
// without an error.
//
// One place uses a looser rule: while the length of a cluster's size field is being worked out (ClusterSizeResolver), a
// candidate also "decodes" when bytes follow the checksum. Real files contain such false candidates: one that starts two
// bytes before a zlib-compressed SimpleBlock and swallows what follows it. Counting it makes the search ambiguous, and
// the cluster's header is then read instead. The block that is finally written is always decoded with the strict rule.
//
// Two buffers. "Main" holds the payload that is going to be written. "Side" (at most 1 MiB) exists only so that, while
// the length of a cluster's size field is being worked out, a later candidate can be decoded without overwriting the
// first valid one; a candidate that does not fit there is decoded into Main instead, and the caller then parses the
// chosen block again. Neither buffer ever exceeds MaxDecodedBytes.

using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using Jellyfin.Plugin.FastSub.Extraction.Matroska;

namespace Jellyfin.Plugin.FastSub.Extraction.Pipeline;

internal enum DecodeResult
{
    Ok,

    /// <summary>Not a valid zlib stream, or one whose checksum is not where it must be.</summary>
    Failed,

    /// <summary>The decoded payload would exceed 10,000,000 bytes.</summary>
    TooLarge,

    /// <summary>Only when decoding into the side buffer: the payload does not fit into 1 MiB. Decode into Main instead.</summary>
    SideTooSmall,
}

internal sealed class PayloadDecoder
{
    public const int MaxDecodedBytes = 10_000_000;   // ffmpeg's Matroska demuxer may refuse a block that inflates to more than this
    public const int SideBufferBytes = 1 << 20;
    private const int MaxChecksumPlaces = 4;

    private byte[] _main = Array.Empty<byte>();
    private byte[] _side = Array.Empty<byte>();
    private readonly byte[] _probe = new byte[1];
    private byte[]? _check;

    /// <summary>Incremented every time the main buffer is overwritten.</summary>
    public int MainGeneration { get; private set; }

    public void DropBuffers()
    {
        _main = Array.Empty<byte>();
        _side = Array.Empty<byte>();
    }

    /// <summary>
    /// Decodes <paramref name="raw"/> as the track's ContentEncoding says. Without compression the result is the input
    /// itself. With compression it lives in the main buffer, or in the side buffer if <paramref name="intoSide"/>.
    /// </summary>
    public DecodeResult Decode(TrackInfo track, ArraySegment<byte> raw, bool intoSide, out ArraySegment<byte> decoded)
    {
        return Decode(track, raw, intoSide, acceptTrailingBytes: false, out decoded, out _);
    }

    /// <summary>
    /// As above. With <paramref name="acceptTrailingBytes"/>, a zlib stream that is complete and correct but followed
    /// by further bytes is reported as Ok with <paramref name="trailingBytes"/> set. Only the size-field search asks for
    /// that; such a block is never written.
    /// </summary>
    public DecodeResult Decode(TrackInfo track, ArraySegment<byte> raw, bool intoSide, bool acceptTrailingBytes, out ArraySegment<byte> decoded, out bool trailingBytes)
    {
        decoded = default;
        trailingBytes = false;
        switch (track.Compression)
        {
            case 0:
                return Inflate(raw, intoSide, acceptTrailingBytes, out decoded, out trailingBytes);
            case 3:
                return PrependHeader(track.StrippedHeader, raw, intoSide, out decoded);
            default:
                decoded = raw;
                return DecodeResult.Ok;
        }
    }

    // Header stripping: the stripped header bytes followed by the payload.
    private DecodeResult PrependHeader(byte[] header, ArraySegment<byte> raw, bool intoSide, out ArraySegment<byte> decoded)
    {
        decoded = default;
        long total = (long)header.Length + raw.Count;
        if (total > MaxDecodedBytes)
        {
            return DecodeResult.TooLarge;
        }

        if (intoSide && total > SideBufferBytes)
        {
            return DecodeResult.SideTooSmall;
        }

        byte[] target = Ensure(intoSide, (int)total, keep: 0);
        header.CopyTo(target, 0);
        raw.AsSpan().CopyTo(target.AsSpan(header.Length));
        decoded = new ArraySegment<byte>(target, 0, (int)total);
        return DecodeResult.Ok;
    }

    // zlib (RFC 1950): one stream per block, inflated up to the size limit, then checked against its Adler-32 checksum.
    private DecodeResult Inflate(ArraySegment<byte> raw, bool intoSide, bool acceptTrailingBytes, out ArraySegment<byte> decoded, out bool trailingBytes)
    {
        decoded = default;
        trailingBytes = false;
        if (raw.Count < 6 || raw.Array == null)
        {
            return DecodeResult.Failed;   // 2 header bytes + at least nothing + 4 checksum bytes
        }

        int limit = intoSide ? SideBufferBytes : MaxDecodedBytes;
        byte[] target = Ensure(intoSide, Math.Min(limit, Math.Max(64 << 10, raw.Count * 4)), keep: 0);
        int total = 0;
        try
        {
            using var input = new MemoryStream(raw.Array, raw.Offset, raw.Count, writable: false);
            using var inflater = new ZLibStream(input, CompressionMode.Decompress);
            while (true)
            {
                if (total == target.Length)
                {
                    if (total >= limit)
                    {
                        // The buffer is at its limit. One more byte of output means the payload is too large.
                        if (inflater.Read(_probe, 0, 1) > 0)
                        {
                            return intoSide ? DecodeResult.SideTooSmall : DecodeResult.TooLarge;
                        }

                        break;
                    }

                    target = Ensure(intoSide, (int)Math.Min(limit, (long)target.Length * 2), keep: total);
                }

                int n = inflater.Read(target, total, target.Length - total);
                if (n <= 0)
                {
                    break;
                }

                total += n;
            }
        }
        catch (Exception)
        {
            return DecodeResult.Failed;   // any exception: a bad header or corrupt data
        }

        // What restores strictness: a truncated stream yields a shorter output whose checksum does not match the last
        // four bytes of what is left; a stream followed by extra bytes does not end in its checksum either.
        uint expected = BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(raw.Count - 4, 4));
        uint actual = Adler32(target.AsSpan(0, total));
        if (actual != expected)
        {
            if (!acceptTrailingBytes || !EndsBeforeTheEnd(raw, total, actual))
            {
                return DecodeResult.Failed;
            }

            trailingBytes = true;
        }

        decoded = new ArraySegment<byte>(target, 0, total);
        return DecodeResult.Ok;
    }

    // Is some prefix of raw a complete zlib stream that inflates to exactly this output? The inflater does not say where
    // a stream ended, so the checksum is looked for in the input, and each place it is found is confirmed by inflating
    // that prefix alone.
    private bool EndsBeforeTheEnd(ArraySegment<byte> raw, int length, uint checksum)
    {
        ReadOnlySpan<byte> bytes = raw;
        Span<byte> wanted = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(wanted, checksum);
        // For an honest block the first place found is the end of its stream. The search stops after a few places, so
        // that a block built to contain its own checksum many times cannot buy an inflation per occurrence; such a
        // candidate then simply does not count.
        int attempts = 0;
        int from = 2;
        while (from <= bytes.Length - 5 && attempts < MaxChecksumPlaces)
        {
            int at = bytes.Slice(from, bytes.Length - 1 - from).IndexOf(wanted);   // the last position is the strict case, already refused
            if (at < 0)
            {
                return false;
            }

            attempts++;
            int end = from + at + 4;
            if (InflatesTo(new ArraySegment<byte>(raw.Array!, raw.Offset, end), length, checksum))
            {
                return true;
            }

            from += at + 1;
        }

        return false;
    }

    private bool InflatesTo(ArraySegment<byte> prefix, int length, uint checksum)
    {
        _check ??= new byte[8192];
        try
        {
            using var input = new MemoryStream(prefix.Array!, prefix.Offset, prefix.Count, writable: false);
            using var inflater = new ZLibStream(input, CompressionMode.Decompress);
            int total = 0;
            uint running = 1;
            while (true)
            {
                int n = inflater.Read(_check, 0, _check.Length);
                if (n <= 0)
                {
                    break;
                }

                total += n;
                if (total > length)
                {
                    return false;
                }

                running = Adler32(_check.AsSpan(0, n), running);
            }

            return total == length && running == checksum;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private byte[] Ensure(bool side, int size, int keep)
    {
        byte[] current = side ? _side : _main;
        if (!side && keep == 0)
        {
            MainGeneration++;
        }

        if (current.Length >= size)
        {
            return current;
        }

        byte[] bigger = GC.AllocateUninitializedArray<byte>(size);
        if (keep > 0)
        {
            current.AsSpan(0, keep).CopyTo(bigger);
        }

        if (side)
        {
            _side = bigger;
        }
        else
        {
            _main = bigger;
        }

        return bigger;
    }

    /// <summary>RFC 1950 Adler-32. The framework has no public one.</summary>
    public static uint Adler32(ReadOnlySpan<byte> data, uint seed = 1)
    {
        const uint Modulus = 65521;
        const int Block = 5552;   // the largest count for which the sums cannot overflow 32 bits
        uint a = seed & 0xFFFF;
        uint b = seed >> 16;
        while (data.Length > 0)
        {
            ReadOnlySpan<byte> chunk = data.Length > Block ? data.Slice(0, Block) : data;
            foreach (byte value in chunk)
            {
                a += value;
                b += a;
            }

            a %= Modulus;
            b %= Modulus;
            data = data.Slice(chunk.Length);
        }

        return (b << 16) | a;
    }
}
