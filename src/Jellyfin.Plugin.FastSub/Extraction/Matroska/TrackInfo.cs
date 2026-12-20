// The fields of one Matroska TrackEntry that the extractor needs. The array index of a TrackInfo is the ffmpeg stream
// index.

using System;

namespace Jellyfin.Plugin.FastSub.Extraction.Matroska;

internal sealed class TrackInfo
{
    public const int MaxCodecIdBytes = 255;             // a longer one is not kept: CodecIdTooLong
    public const int MaxCompSettingsBytes = 64 * 1024;  // longer ones are not kept: CompSettingsTooLong

    public static ReadOnlySpan<byte> CodecText => "S_TEXT/UTF8"u8;

    public static ReadOnlySpan<byte> CodecPgs => "S_HDMV/PGS"u8;

    /// <summary>Zero-based ordinal of the TrackEntry in Tracks: the ffmpeg stream index (-map 0:N).</summary>
    public int Index { get; init; }

    public long Number { get; set; }

    public long Uid { get; set; }

    public long Type { get; set; }

    /// <summary>Raw CodecID bytes, no trimming. Empty when absent, empty or over 255 bytes (then CodecIdTooLong is set).</summary>
    public byte[] CodecId { get; set; } = Array.Empty<byte>();

    public bool CodecIdTooLong { get; set; }

    public long CodecDelay { get; set; }

    /// <summary>True when a TrackTimestampScale element is present whose payload is not exactly the IEEE encoding of 1.0.</summary>
    public bool TimestampScaleNot1 { get; set; }

    /// <summary>Value of DefaultDuration; 0 when absent.</summary>
    public long DefaultDuration { get; set; }

    /// <summary>-1: none. Otherwise the ContentCompAlgo (0 zlib, 3 header stripping) of the encoding that applies to the frame contents.</summary>
    public long Compression { get; set; } = -1;

    /// <summary>ContentCompSettings of that encoding: the stripped header bytes for algorithm 3. Filled in for requested tracks only.</summary>
    public byte[] StrippedHeader { get; set; } = Array.Empty<byte>();

    /// <summary>Some ContentCompSettings of this track exceeded 64 KiB and were not kept.</summary>
    public bool CompSettingsTooLong { get; set; }

    public bool Encrypted { get; set; }

    public int Encodings { get; set; }

    /// <summary>
    /// A ContentEncoding of this track has a ContentEncodingType other than 0 (compression). ffmpeg 8.1.3 then reports
    /// "Unsupported encoding type" and copies the stored bytes undecoded. A request for such a track is declined.
    /// </summary>
    public bool EncodingTypeNotCompression { get; set; }

    /// <summary>
    /// A ContentEncoding of this track has neither a ContentCompression nor a ContentEncryption element. ffmpeg 8.1.3
    /// takes that for zlib (the default algorithm). A request for such a track is declined.
    /// </summary>
    public bool EncodingWithoutMethod { get; set; }

    /// <summary>
    /// Where the ContentCompSettings that apply to this track lie in the Tracks element while it is being parsed. They
    /// are copied into <see cref="StrippedHeader"/> only for requested tracks: a file may carry 64 KiB of them on
    /// each of 1,024 tracks.
    /// </summary>
    public int StrippedHeaderStart { get; set; }

    public int StrippedHeaderLength { get; set; }

    public bool IsSubtitle => Type == Ebml.MatroskaIds.TrackTypeSubtitle;

    public bool IsText => IsSubtitle && CodecId.AsSpan().SequenceEqual(CodecText);

    public bool IsPgs => IsSubtitle && CodecId.AsSpan().SequenceEqual(CodecPgs);

    /// <summary>Hexadecimal form of file-supplied bytes, for messages, which never contain the raw bytes.</summary>
    public static string Hex(ReadOnlySpan<byte> bytes)
    {
        const int Limit = 40;
        ReadOnlySpan<byte> shown = bytes.Length > Limit ? bytes.Slice(0, Limit) : bytes;
        string hex = Convert.ToHexString(shown);
        return bytes.Length > Limit ? hex + "..." : hex;
    }
}
