// Parses one SimpleBlock or BlockGroup at a given file offset, from the span in memory or with a separate read.
// The size-field search (ClusterSizeResolver) depends on the exact acceptance rule of TryParse: a looser or stricter one
// changes which candidates count.

using System;
using System.Buffers.Binary;
using Jellyfin.Plugin.FastSub.Extraction.Ebml;
using Jellyfin.Plugin.FastSub.Extraction.IO;

namespace Jellyfin.Plugin.FastSub.Extraction.Pipeline;

internal enum BlockParseResult
{
    NotFound,
    Laced,
    Found,
}

internal struct ParsedBlock
{
    /// <summary>The block's payload as stored (before decoding). Lives in the span buffer or in the parser's scratch buffer.</summary>
    public ArraySegment<byte> Payload;

    /// <summary>BlockDuration, or -1 when absent (always -1 for a SimpleBlock).</summary>
    public long Duration;

    /// <summary>The block's own timestamp relative to its cluster (signed 16 bits). Used to check the cue's time.</summary>
    public int RelativeTimestamp;

    /// <summary>File offset of the first byte after the block element. Used to detect overlapping blocks.</summary>
    public long ElementEnd;

    /// <summary>True when Payload lives in the scratch buffer, which the next read outside a span overwrites.</summary>
    public bool InScratch;

    /// <summary>Value of ScratchGeneration when the block was parsed.</summary>
    public int ScratchGeneration;
}

internal sealed class BlockParser
{
    public const int MaxBlockElementBytes = 16 << 20;

    private readonly SourceReader _reader;
    private readonly byte[] _head = new byte[20];
    private byte[] _scratch = Array.Empty<byte>();
    private byte[] _span = Array.Empty<byte>();
    private long _spanStart;
    private int _spanLength;

    /// <param name="reader">The run's reader.</param>
    /// <param name="scratch">
    /// An array the run holds already and no longer needs (the header buffer of the index phase), used as the scratch
    /// buffer for as long as it is large enough. Null: the scratch buffer is allocated when first needed.
    /// </param>
    public BlockParser(SourceReader reader, byte[]? scratch = null)
    {
        _reader = reader;
        _scratch = scratch ?? Array.Empty<byte>();
    }

    /// <summary>Length of the scratch buffer now. For tests.</summary>
    public int ScratchBytes => _scratch.Length;

    /// <summary>Reads outside a span.</summary>
    public int ExtraReads { get; private set; }

    /// <summary>Incremented every time the scratch buffer is overwritten.</summary>
    public int ScratchGeneration { get; private set; }

    public void SetSpan(byte[] buffer, long start, int length)
    {
        _span = buffer;
        _spanStart = start;
        _spanLength = length;
    }

    public void ClearSpan()
    {
        _span = Array.Empty<byte>();
        _spanStart = 0;
        _spanLength = 0;
    }

    public void DropScratch()
    {
        _scratch = Array.Empty<byte>();
    }

    // A slice of the span if the range is fully inside it, otherwise a separate read, which may come back short at the
    // end of the file. For a range that starts outside the file nothing is read and the result is empty: no offset
    // outside the file ever reaches the source file.
    private ArraySegment<byte> Get(long offset, long count, bool body)
    {
        if (offset >= _spanStart && count <= _spanStart + _spanLength - offset)
        {
            return new ArraySegment<byte>(_span, (int)(offset - _spanStart), (int)count);
        }

        ExtraReads++;
        if (offset < 0 || offset >= _reader.Length)
        {
            return ArraySegment<byte>.Empty;
        }

        int wanted = (int)Math.Min(count, _reader.Length - offset);
        byte[] target;
        if (body)
        {
            if (_scratch.Length < wanted)
            {
                _scratch = Array.Empty<byte>();
                int capacity = 64 << 10;
                while (capacity < wanted)
                {
                    capacity <<= 1;   // ends at 16 MiB at the latest: wanted never exceeds MaxBlockElementBytes
                }

                _scratch = GC.AllocateUninitializedArray<byte>(Math.Min(MaxBlockElementBytes, capacity));
            }

            ScratchGeneration++;
            target = _scratch;
        }
        else
        {
            target = _head;
        }

        int got = _reader.ReadFully(target.AsSpan(0, wanted), offset);
        return new ArraySegment<byte>(target, 0, got);
    }

    /// <summary>
    /// Reads the SimpleBlock or BlockGroup at <paramref name="position"/>. <paramref name="strict"/> is used
    /// while working out how long the cluster's size field is: it only accepts the layout mkvmerge writes (Block first,
    /// right track number) and decides that from the first 20 bytes, before any further read.
    /// </summary>
    public BlockParseResult TryParse(long position, long trackNumber, bool strict, out ParsedBlock block)
    {
        block = default;
        block.Duration = -1;

        ArraySegment<byte> headSegment = Get(position, 20, body: false);
        ReadOnlySpan<byte> h = headSegment;
        if (h.Length < 6 || (h[0] != MatroskaIds.BlockGroup && h[0] != MatroskaIds.SimpleBlock))
        {
            return BlockParseResult.NotFound;
        }

        bool isGroup = h[0] == MatroskaIds.BlockGroup;
        if (!EbmlReader.TryReadSize(h, 1, out long size, out int n) || size < 4 || size > MaxBlockElementBytes)
        {
            return BlockParseResult.NotFound;
        }

        if (strict)
        {
            int q = 1 + n;
            if (isGroup)
            {
                if (q >= h.Length || h[q] != MatroskaIds.Block)
                {
                    return BlockParseResult.NotFound;
                }

                if (!EbmlReader.TryReadSize(h, q + 1, out _, out int n2))
                {
                    return BlockParseResult.NotFound;
                }

                q += 1 + n2;
            }

            if (!EbmlReader.TryReadSize(h, q, out long strictTrack, out _) || strictTrack != trackNumber)
            {
                return BlockParseResult.NotFound;
            }
        }

        // h is not used below this line: the next Get may reuse its storage.
        int generationBefore = ScratchGeneration;
        ArraySegment<byte> bodySegment = Get(position + 1 + n, size, body: true);
        if (bodySegment.Count != size)
        {
            return BlockParseResult.NotFound;
        }

        ReadOnlySpan<byte> body = bodySegment;
        int blockStart = 0;
        int blockEnd = body.Length;
        if (isGroup)
        {
            blockStart = -1;
            EbmlChildren children = EbmlReader.Children(body);
            while (children.MoveNext())
            {
                if (children.Id == MatroskaIds.Block)
                {
                    blockStart = children.DataStart;
                    blockEnd = children.DataEnd;
                }
                else if (children.Id == MatroskaIds.BlockDuration)
                {
                    block.Duration = EbmlReader.UintOf(children.Data);
                }
            }

            if (children.Malformed || blockStart < 0)
            {
                return BlockParseResult.NotFound;
            }
        }

        ReadOnlySpan<byte> blk = body.Slice(blockStart, blockEnd - blockStart);
        if (!EbmlReader.TryReadSize(blk, 0, out long track, out int tl) || track != trackNumber || blk.Length < tl + 3)
        {
            return BlockParseResult.NotFound;
        }

        block.RelativeTimestamp = BinaryPrimitives.ReadInt16BigEndian(blk.Slice(tl, 2));
        block.ElementEnd = position + 1 + n + size;
        if ((blk[tl + 2] & 0x06) != 0)
        {
            return BlockParseResult.Laced;
        }

        block.Payload = bodySegment.Slice(blockStart + tl + 3, blockEnd - blockStart - tl - 3);
        block.InScratch = ScratchGeneration != generationBefore;
        block.ScratchGeneration = ScratchGeneration;
        return BlockParseResult.Found;
    }
}
