// Does a payload look exactly like what its track holds? Used only while working out the length of a cluster's size
// field.

using System;
using System.Buffers.Binary;
using System.Text.Unicode;

namespace Jellyfin.Plugin.FastSub.Extraction.Pipeline;

internal static class ContentValidator
{
    public static bool IsPlausible(SubtitleKind kind, ReadOnlySpan<byte> payload, long duration)
    {
        if (kind == SubtitleKind.Srt)
        {
            // Utf8.IsValid rejects truncated sequences, surrogates, overlong forms and values above U+10FFFF.
            return duration >= 0 && Utf8.IsValid(payload);
        }

        // PGS: a sequence of segments whose type is 0x14, 0x15, 0x16, 0x17 or 0x80 and whose lengths fill the payload
        // exactly. An empty payload passes here: the check that refuses empty blocks applies to the block that is
        // finally chosen, not to candidates.
        ReadOnlySpan<byte> d = payload;
        while (d.Length > 0)
        {
            if (d.Length < 3)
            {
                return false;
            }

            switch (d[0])
            {
                case 0x14:
                case 0x15:
                case 0x16:
                case 0x17:
                case 0x80:
                    break;
                default:
                    return false;
            }

            int length = BinaryPrimitives.ReadUInt16BigEndian(d.Slice(1, 2)) + 3;
            if (length > d.Length)
            {
                return false;
            }

            d = d.Slice(length);
        }

        return true;
    }
}
