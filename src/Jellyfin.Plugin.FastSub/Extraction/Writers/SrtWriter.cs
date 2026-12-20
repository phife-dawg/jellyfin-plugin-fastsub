// SubRip (.srt) output: what ffmpeg's srt muxer writes for a Matroska S_TEXT/UTF8 block with -c:s copy.
// Every byte is ASCII produced here or copied from the source: no StreamWriter, no Encoding, no Environment.NewLine,
// no culture.

using System;
using System.Buffers.Text;

namespace Jellyfin.Plugin.FastSub.Extraction.Writers;

internal static class SrtWriter
{
    /// <summary>Enough for a 19-digit cue number and two timestamps whose hour fields have up to 7 digits.</summary>
    public const int MaxHeaderBytes = 96;

    /// <summary>
    /// Formats "n\nHH:MM:SS,mmm --> HH:MM:SS,mmm\n". Both times must be within 0..2^41 milliseconds: a negative value
    /// would not be formatted correctly. Callers limit the cue time and the block duration to 2^40 each.
    /// </summary>
    public static int FormatHeader(long number, long startMs, long endMs, Span<byte> destination)
    {
        int n = 0;
        n += WriteNumber(number, 1, destination.Slice(n));
        destination[n++] = (byte)'\n';
        n += WriteTime(startMs, destination.Slice(n));
        destination[n++] = (byte)' ';
        destination[n++] = (byte)'-';
        destination[n++] = (byte)'-';
        destination[n++] = (byte)'>';
        destination[n++] = (byte)' ';
        n += WriteTime(endMs, destination.Slice(n));
        destination[n++] = (byte)'\n';
        return n;
    }

    private static int WriteTime(long t, Span<byte> destination)
    {
        int n = 0;
        n += WriteNumber(t / 3600000, 2, destination.Slice(n));
        destination[n++] = (byte)':';
        n += WriteNumber(t / 60000 % 60, 2, destination.Slice(n));
        destination[n++] = (byte)':';
        n += WriteNumber(t / 1000 % 60, 2, destination.Slice(n));
        destination[n++] = (byte)',';
        n += WriteNumber(t % 1000, 3, destination.Slice(n));
        return n;
    }

    // Decimal, at least minDigits digits, zero-padded. For non-negative values only.
    private static int WriteNumber(long value, int minDigits, Span<byte> destination)
    {
        if (!Utf8Formatter.TryFormat(value, destination, out int written, new System.Buffers.StandardFormat('D', (byte)minDigits)))
        {
            throw new InvalidOperationException("the SubRip header buffer is too small");
        }

        return written;
    }
}
