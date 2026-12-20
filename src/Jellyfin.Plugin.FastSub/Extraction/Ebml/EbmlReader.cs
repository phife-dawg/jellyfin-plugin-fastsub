// EBML primitives: element IDs, element sizes, unsigned integers and the walk over child elements.
// Nothing here reads a file, allocates, or throws for malformed input: every failure is a false return.

using System;
using System.Numerics;

namespace Jellyfin.Plugin.FastSub.Extraction.Ebml;

internal static class EbmlReader
{
    /// <summary>Length of the variable-length integer that starts with this byte; 0 for a zero byte.</summary>
    public static int VintLength(byte first)
    {
        return first == 0 ? 0 : BitOperations.LeadingZeroCount((uint)first) - 23;
    }

    /// <summary>An element ID of 1 to 4 bytes, marker bit kept.</summary>
    public static bool TryReadId(ReadOnlySpan<byte> buffer, int position, out uint id, out int length)
    {
        id = 0;
        length = 0;
        if (position < 0 || position >= buffer.Length)
        {
            return false;
        }

        int n = VintLength(buffer[position]);
        if (n == 0 || n > 4 || n > buffer.Length - position)
        {
            return false;
        }

        uint v = 0;
        for (int i = 0; i < n; i++)
        {
            v = (v << 8) | buffer[position + i];
        }

        id = v;
        length = n;
        return true;
    }

    /// <summary>An element size of 1 to 8 bytes, marker bit removed. All value bits set means unknown: -1.</summary>
    public static bool TryReadSize(ReadOnlySpan<byte> buffer, int position, out long size, out int length)
    {
        size = 0;
        length = 0;
        if (position < 0 || position >= buffer.Length)
        {
            return false;
        }

        int n = VintLength(buffer[position]);
        if (n == 0 || n > buffer.Length - position)
        {
            return false;
        }

        long v = buffer[position] & (0xFF >> n);
        for (int i = 1; i < n; i++)
        {
            v = (v << 8) | buffer[position + i];
        }

        if (v == (1L << (7 * n)) - 1)
        {
            v = -1;
        }

        size = v;
        length = n;
        return true;
    }

    /// <summary>
    /// Big-endian bytes into a signed 64-bit value, WRAPPING for more than eight bytes and for a set top bit. The wrap
    /// is intended and relied on: a track UID with the top bit set gives the same bits on both sides of the tag lookup.
    /// </summary>
    public static long UintOf(ReadOnlySpan<byte> bytes)
    {
        long v = 0;
        foreach (byte c in bytes)
        {
            v = unchecked((v << 8) + c);
        }

        return v;
    }

    /// <summary>The child elements of buffer[start..end). A child of unknown size, or one that overruns the range, is an error.</summary>
    public static EbmlChildren Children(ReadOnlySpan<byte> buffer, int start, int end)
    {
        return new EbmlChildren(buffer, start, end);
    }

    public static EbmlChildren Children(ReadOnlySpan<byte> buffer)
    {
        return new EbmlChildren(buffer, 0, buffer.Length);
    }
}

/// <summary>
/// Enumerator over the children of a byte range. Usage:
/// <c>var c = EbmlReader.Children(buf, s, e); while (c.MoveNext()) { ... c.Id, c.DataStart, c.DataEnd ... } if (c.Malformed) fail;</c>
/// </summary>
internal ref struct EbmlChildren
{
    private readonly ReadOnlySpan<byte> _buffer;   // already cut at the end of the range
    private int _position;

    public EbmlChildren(ReadOnlySpan<byte> buffer, int start, int end)
    {
        if (start < 0 || end > buffer.Length || start > end)
        {
            _buffer = default;
            _position = 0;
            Malformed = true;
        }
        else
        {
            _buffer = buffer.Slice(0, end);
            _position = start;
            Malformed = false;
        }

        Id = 0;
        DataStart = 0;
        DataEnd = 0;
    }

    public uint Id { get; private set; }

    public int DataStart { get; private set; }

    public int DataEnd { get; private set; }

    /// <summary>True once the walk has met an element it could not read. MoveNext then returns false for good.</summary>
    public bool Malformed { get; private set; }

    public ReadOnlySpan<byte> Data => _buffer.Slice(DataStart, DataEnd - DataStart);

    public bool MoveNext()
    {
        if (Malformed || _position >= _buffer.Length)
        {
            return false;
        }

        if (!EbmlReader.TryReadId(_buffer, _position, out uint id, out int n1)
            || !EbmlReader.TryReadSize(_buffer, _position + n1, out long size, out int n2))
        {
            Malformed = true;
            return false;
        }

        int dataStart = _position + n1 + n2;
        if (size < 0 || size > _buffer.Length - dataStart)
        {
            Malformed = true;
            return false;
        }

        Id = id;
        DataStart = dataStart;
        DataEnd = dataStart + (int)size;
        _position = DataEnd;
        return true;
    }
}
