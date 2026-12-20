// =====================================================================================================================
// The reasons for which the extractor leaves a file to ffmpeg. With ISubtitleExtractor.cs, the interface between the
// extractor and the shell.
//
// Names and numbers are stable: they appear in logs and tests. Append only. Never renumber, rename or remove a value.
// The shell has reasons of its own (ShellReason: SourceMissing, UnsupportedStream, ...); those are NOT part of this
// enum and do not belong here.
// =====================================================================================================================

namespace Jellyfin.Plugin.FastSub.Extraction;

/// <summary>Why the fast path was not taken. Names are stable: they appear in logs and tests. Append only once released.</summary>
internal enum FallbackReason
{
    None = 0,

    // request and environment
    InvalidRequest = 1,            // null or empty paths, no outputs or more than 1024, duplicate OutputPath, negative TrackIndex, options out of range
    SourceOpenFailed = 2,          // any exception from ISourceFileFactory.Open
    SourceReadFailed = 3,          // any exception from ISourceFile.Read or ISourceFile.GetStamp
    OutputCreateFailed = 4,
    OutputWriteFailed = 5,         // write, flush, sync or close failed (disk full lands here)
    InternalError = 6,             // any other exception on any thread of the run, or a thread that could not be started
    SourceStampMismatch = 7,       // the opened file is not the one ExpectedSource describes
    Busy = 8,                      // no heavy-phase slot within HeavyPhaseWaitLimit

    // container level
    NotMatroska = 10,              // no EBML header at offset 0
    UnsupportedDocType = 11,       // EBML DocType is not "matroska", or the EBML header is too long, unreadable or needs a newer reader
    NoSegment = 12,
    MalformedEbml = 13,
    IndexMissing = 14,             // no Info, Tracks or Cues element
    FileTruncated = 15,            // an index entry, element or computed offset lies outside the file, or a short read
    SeekEntryMismatch = 16,        // SeekHead entry does not point at the element it names
    IndexTooLarge = 17,            // a size or count in the index is over its limit (constants in MatroskaIndex)
    TimestampScaleNot1ms = 18,
    UnusualTrack = 19,             // unknown track type; CodecID missing, over 255 bytes or contradicting the type; track number 0, used twice or undefined
    CodecDelay = 20,               // any track, subtitle tracks included, has a codec delay
    StartNotZero = 21,             // could not confirm that an audio or video track starts at timestamp 0
    TrackTimestampScaleNot1 = 22,  // any track carries a TrackTimestampScale other than exactly 1.0

    // requested track
    TrackNotFound = 30,            // TrackIndex >= number of tracks
    UnsupportedCodec = 31,         // not (subtitle, S_TEXT/UTF8, Srt) and not (subtitle, S_HDMV/PGS, Sup)
    UnsupportedTrackEncoding = 32, // encrypted, more than one ContentEncoding, one that is not zlib / header stripping, or settings that are too large
    NoStatisticsTags = 33,
    StatisticsUnreadable = 34,
    CueCountMismatch = 35,         // NUMBER_OF_FRAMES differs from the number of cue entries for the track
    TrackNotInIndex = 36,          // no cue entries (only reachable with AllowUnverified)
    NoCueRelativePosition = 37,
    SubtitleDefaultDuration = 38,  // a requested text track has a non-zero DefaultDuration
    DuplicateCue = 39,             // two cue entries of one track resolve to the same position

    // blocks
    CueNotAtCluster = 40,
    LacedBlock = 41,
    BlockNotFound = 42,
    DecompressionFailed = 43,
    DecompressedTooLarge = 44,
    TimestampsNotMonotonic = 45,
    ClusterTimestampMismatch = 46,
    MissingBlockDuration = 47,
    TruncatedPgsSegment = 48,
    BlockCountMismatch = 49,
    ByteCountMismatch = 50,
    EmptyOutput = 51,
    EmptyBlock = 52,               // a block whose decoded payload has no bytes
    PgsTrailingBytes = 53,         // one or two bytes left after the last PGS segment of a block
    OutputTooLarge = 54,
    TimestampOutOfRange = 55,      // a cue time or a text block duration above 2^40 ms
    BlockOverlap = 56,             // a block of a track starts before the end of that track's previous block
}
