// The index phase of a run: open, top-level scan, SeekHead, Info, Tracks, Cues, Tags, every gate that needs no block
// read, the start-at-zero check, and the list of wanted blocks.
//
// A gate is a check that declines the file: when it fails, it throws ExtractionAbortException. The gates run in a fixed
// order, which decides the reason that is reported for a file that would fail several of them.
//
// Memory: one header buffer, reused for every element; at most 1,024 TrackInfo objects; one exact-size array of
// 32-byte wants for requested tracks only; at most 20 bytes per statistics value per requested track.

using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.FastSub.Extraction.Ebml;
using Jellyfin.Plugin.FastSub.Extraction.IO;
using Jellyfin.Plugin.FastSub.Extraction.Pipeline;

namespace Jellyfin.Plugin.FastSub.Extraction.Matroska;

/// <summary>One statistics tag value of a requested track: absent, at most 20 bytes, or "too long".</summary>
internal struct StatisticValue
{
    public const int MaxBytes = 20;

    public bool Present;
    public bool TooLong;
    public byte[]? Bytes;

    public static StatisticValue From(ReadOnlySpan<byte> value)
    {
        if (value.Length > MaxBytes)
        {
            return new StatisticValue { Present = true, TooLong = true };
        }

        return new StatisticValue { Present = true, Bytes = value.ToArray() };
    }

    /// <summary>
    /// Accepts an optional single '+' or '-', then 1 to 19 ASCII digits and nothing else; only then is it parsed.
    /// The byte test is not optional: .NET's parser accepts trailing NUL characters. A negative value is unreadable.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> value, out long result)
    {
        result = 0;
        if (value.Length == 0 || value.Length > MaxBytes)
        {
            return false;
        }

        int digitsFrom = value[0] == (byte)'+' || value[0] == (byte)'-' ? 1 : 0;
        int digits = value.Length - digitsFrom;
        if (digits < 1 || digits > 19)
        {
            return false;
        }

        for (int i = digitsFrom; i < value.Length; i++)
        {
            if (value[i] < (byte)'0' || value[i] > (byte)'9')
            {
                return false;
            }
        }

        if (!long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long parsed))
        {
            return false;
        }

        if (parsed < 0)
        {
            return false;
        }

        result = parsed;
        return true;
    }

    public readonly bool TryParse(out long result)
    {
        result = 0;
        return Present && !TooLong && Bytes != null && TryParse(Bytes, out result);
    }

    public readonly string Describe()
    {
        if (!Present)
        {
            return "absent";
        }

        return TooLong ? "longer than 20 bytes" : "0x" + TrackInfo.Hex(Bytes);
    }
}

/// <summary>One requested track: what the index says about it, and the running totals while its blocks are processed.</summary>
internal sealed class TrackJob
{
    public TrackJob(TrackInfo track)
    {
        Track = track;
    }

    public TrackInfo Track { get; }

    public SubtitleKind Kind { get; set; }

    /// <summary>Indices into the request's output list, in request order.</summary>
    public List<int> OutputIndices { get; } = new List<int>(1);

    public bool GatesPassed { get; set; }

    // from Cues
    public long CueCount { get; set; }

    public bool AnyCueWithoutRelativePosition { get; set; }

    // from Tags
    public StatisticValue TagFrames;
    public StatisticValue TagBytes;

    /// <summary>Expected number of blocks: the track's cue count.</summary>
    public long WantFrames { get; set; }

    /// <summary>Expected number of bytes, from the statistics tags. -1: no statistics tags.</summary>
    public long WantBytes { get; set; } = -1;

    // running totals, touched by the coordinator only
    public long Frames;
    public long RawBytes;
    public long DecodedBytes;
    public long LastTime;

    /// <summary>
    /// End of the previous block element of this track that was processed; the next one must not start before it.
    /// 0 before the first.
    /// </summary>
    public long PreviousElementEnd;

    /// <summary>A block of this track with a BlockDuration above 0 has been processed.</summary>
    public bool SawPositiveDuration;
}

internal sealed class MatroskaIndex
{
    // Limits on what a run reads whole and keeps, whatever the file states. LightHeaderElementBytes and LightWants are
    // thresholds: a run must be in the heavy phase before it goes above them. The first is also the limit for Info.
    public const int MaxEbmlHeaderBytes = 4 * 1024;
    public const int MaxSeekHeadBytes = 1 << 20;
    public const int MaxHeaderElementBytes = 64 << 20;   // only caps the rounded-up size of the header buffer (EnsureHeader); the limits per element follow

    // The largest index elements a run reads whole. Cues can be large (about 20 bytes for each of up to 1,000,000
    // wanted blocks, plus the entries of other tracks); Tracks and Tags are normally kilobytes. The header buffer of
    // the index phase is one array of at most the largest of these, and it stays with the run for the heavy phase
    // (TakeHeaderBuffer).
    public const int MaxCuesElementBytes = 32 << 20;
    public const int MaxTracksElementBytes = 16 << 20;
    public const int MaxTagsElementBytes = 16 << 20;
    public const int LightHeaderElementBytes = 8 << 20;
    public const int MaxTracks = 1024;
    public const int MaxCuePositionsPerPoint = 1024;
    public const int MaxTagUidsPerTag = 1024;
    public const int MaxWants = 1_000_000;
    public const int LightWants = 262_144;
    public const long MaxTimestamp = 1L << 40;   // milliseconds, about 34 years; below it no time calculation overflows
    private const int MaxTopLevelElements = 2000; // how far the scan looks for the first Cluster

    private readonly SourceReader _reader;
    private readonly ExtractionOptions _options;
    private readonly Action _enterHeavyPhase;
    private readonly Func<TrackInfo[], IReadOnlyList<TrackOutput>> _selectOutputs;

    private byte[] _header = Array.Empty<byte>();
    private byte[] _headerAfterRun = Array.Empty<byte>();

    private long _infoData = -1, _infoSize;
    private long _tracksData = -1, _tracksSize;
    private long _cuesData = -1, _cuesSize;
    private long _tagsData = -1, _tagsSize;
    private long _seekHeadData = -1, _seekHeadSize;

    private Dictionary<long, int> _slotByNumber = new Dictionary<long, int>();
    private Dictionary<long, int> _slotByUid = new Dictionary<long, int>();
    private int[] _nextSlotSameUid = Array.Empty<int>();
    private int[] _slotOfOutput = Array.Empty<int>();
    private HashSet<long> _trackNumbers = new HashSet<long>();
    private long? _undefinedCueTrack;
    private bool _compSettingsOverTotal;

    /// <param name="reader">The opened source.</param>
    /// <param name="options">Options of the run.</param>
    /// <param name="enterHeavyPhase">Called before a large index element is read or a large list of wanted blocks is allocated. May throw Busy.</param>
    /// <param name="selectOutputs">Given the parsed tracks, returns the outputs to extract. A run returns its request's list.</param>
    public MatroskaIndex(SourceReader reader, ExtractionOptions options, Action enterHeavyPhase, Func<TrackInfo[], IReadOnlyList<TrackOutput>> selectOutputs)
    {
        _reader = reader;
        _options = options;
        _enterHeavyPhase = enterHeavyPhase;
        _selectOutputs = selectOutputs;
    }

    // ---- results ----

    /// <summary>Offset of the Segment's data: the base of every position in the index.</summary>
    public long SegmentStart { get; private set; }

    /// <summary>First offset behind the Segment's data, or long.MaxValue for a Segment of unknown size.</summary>
    public long SegmentEnd { get; private set; } = long.MaxValue;

    public bool SegmentSizeKnown => SegmentEnd != long.MaxValue;

    /// <summary>Offset of the first Cluster found by the top-level scan, or -1.</summary>
    public long FirstCluster { get; private set; } = -1;

    public long TimestampScale { get; private set; } = 1000000;

    private const uint MuxingAppId = 0x4D80;
    private const uint WritingAppId = 0x5741;

    /// <summary>Info/MuxingApp and Info/WritingApp, cut to 96 bytes. Informational only.</summary>
    public byte[] MuxingApp { get; private set; } = Array.Empty<byte>();

    public byte[] WritingApp { get; private set; } = Array.Empty<byte>();

    /// <summary>Set as soon as Tracks has been parsed, also when a later gate fails.</summary>
    public TrackInfo[] Tracks { get; private set; } = Array.Empty<TrackInfo>();

    public IReadOnlyList<TrackOutput> Outputs { get; private set; } = Array.Empty<TrackOutput>();

    /// <summary>One per distinct requested track, in order of first appearance in the request.</summary>
    public TrackJob[] Jobs { get; private set; } = Array.Empty<TrackJob>();

    /// <summary>For each output of the request, the index of its job.</summary>
    public int[] JobOfOutput => _slotOfOutput;

    /// <summary>Sorted by (Off, Job, Sequence) once Run has returned.</summary>
    public Want[] Wants { get; private set; } = Array.Empty<Want>();

    public bool Verified { get; private set; } = true;

    public int SpanCount { get; private set; }

    /// <summary>Largest span the planner will produce, in bytes. Informational: the readers choose a buffer class per span.</summary>
    public long LargestSpanBytes { get; private set; }

    /// <summary>
    /// The whole index phase. Returns normally only when every gate that needs no block read has passed.
    /// The header buffer is then set aside for <see cref="TakeHeaderBuffer"/>, also when this throws.
    /// </summary>
    public void Run()
    {
        try
        {
            Open();
            FileLevelGates();
            OutputGates();
            StartCheck();
            BuildWants();
        }
        finally
        {
            _headerAfterRun = _header;
            _header = Array.Empty<byte>();
        }
    }

    /// <summary>
    /// The header buffer as the index phase left it (at most <see cref="MaxCuesElementBytes"/>); the index lets go of it.
    /// The coordinator hands it to the block parser as its scratch buffer, so that the array is used instead of being
    /// garbage of unknown lifetime while the pipeline allocates its own buffers.
    /// </summary>
    public byte[] TakeHeaderBuffer()
    {
        byte[] buffer = _headerAfterRun;
        _headerAfterRun = Array.Empty<byte>();
        return buffer;
    }

    private static ExtractionAbortException Abort(FallbackReason reason, string detail)
    {
        return new ExtractionAbortException(reason, detail);
    }

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private byte[] EnsureHeader(int size)
    {
        if (_header.Length < size)
        {
            _header = Array.Empty<byte>();   // let the old array go before the new one is allocated
            int rounded = (int)Math.Min(((long)size + 0xFFFF) & ~0xFFFFL, MaxHeaderElementBytes);
            _header = GC.AllocateUninitializedArray<byte>(Math.Max(rounded, size));
        }

        return _header;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Finds the index elements (Info, Tracks, Cues, Tags) and parses them.
    // ------------------------------------------------------------------------------------------------------------

    private void Open()
    {
        // The element at offset 0 must be an EBML header of known size.
        if (!_reader.TryReadElementHeader(0, out uint id, out long size, out long data) || id != MatroskaIds.Ebml || size < 0)
        {
            throw Abort(FallbackReason.NotMatroska, "no EBML header at offset 0");
        }

        // The header must not exceed 4 KiB and must name the DocType "matroska".
        if (size > MaxEbmlHeaderBytes)
        {
            throw Abort(FallbackReason.UnsupportedDocType, "the EBML header is " + Num(size) + " bytes long");
        }

        byte[] header = EnsureHeader((int)size);
        int got = _reader.ReadFully(header.AsSpan(0, (int)size), data);
        if (got != size)
        {
            throw Abort(FallbackReason.FileTruncated, "the file ends inside its EBML header");
        }

        CheckDocType(header.AsSpan(0, got));

        // The next element must be a Segment.
        long segmentOffset = data + size;
        if (!_reader.TryReadElementHeader(segmentOffset, out id, out long segmentSize, out data) || id != MatroskaIds.Segment)
        {
            throw Abort(FallbackReason.NoSegment, "no Segment after the EBML header");
        }

        SegmentStart = data;

        // The Segment's size matters: ffmpeg reads no block beyond the end of a Segment of known size (see BuildWants
        // and the coordinator), and it rejects a Cluster of unknown size inside one.
        SegmentEnd = segmentSize >= 0 && segmentSize <= long.MaxValue - data ? data + segmentSize : long.MaxValue;

        // Walk the top-level elements up to the first Cluster.
        long offset = data;
        for (int i = 0; i < MaxTopLevelElements && offset < _reader.Length; i++)
        {
            if (!_reader.TryReadElementHeader(offset, out id, out size, out long elementData))
            {
                throw Abort(FallbackReason.MalformedEbml, "unreadable element header at " + Num(offset));
            }

            if (id == MatroskaIds.Cluster)
            {
                FirstCluster = offset;
                if (size < 0 && SegmentSizeKnown)
                {
                    // ffmpeg 8.1.3 reports "Unknown-sized element at 0x... inside parent with finite size" and then
                    // resynchronises, which can skip the first cluster altogether: the output then lacks blocks and
                    // every timestamp is shifted.
                    throw Abort(FallbackReason.MalformedEbml, "a Cluster of unknown size inside a Segment of known size");
                }

                break;
            }

            if (size < 0)
            {
                break;
            }

            RememberFirst(id, elementData, size);
            if (size > long.MaxValue - elementData)
            {
                throw Abort(FallbackReason.FileTruncated, "an element size overflows the file offset");
            }

            offset = elementData + size;
        }

        // The SeekHead locates what the scan did not reach: elements stored behind the first Cluster.
        if (_seekHeadData >= 0)
        {
            ReadSeekHead(_seekHeadData, _seekHeadSize, 0);
        }

        if (_infoData < 0 || _tracksData < 0 || _cuesData < 0)
        {
            throw Abort(
                FallbackReason.IndexMissing,
                "no " + (_infoData < 0 ? "Info" : _tracksData < 0 ? "Tracks" : "Cues") + " element");
        }

        // Info, Tracks, Cues, Tags: each read whole and parsed before the next is read.
        ReadOnlySpan<byte> element = ReadHeaderElement("Info", _infoData, _infoSize, LightHeaderElementBytes);
        ParseInfo(element);

        element = ReadHeaderElement("Tracks", _tracksData, _tracksSize, MaxTracksElementBytes);
        Tracks = ParseTracks(element);
        BuildSlots();
        KeepStrippedHeaders(element);

        element = ReadHeaderElement("Cues", _cuesData, _cuesSize, MaxCuesElementBytes);
        ParseCues(element);

        if (_tagsData >= 0)
        {
            element = ReadHeaderElement("Tags", _tagsData, _tagsSize, MaxTagsElementBytes);
            ParseTags(element);
        }
    }

    private static void CheckDocType(ReadOnlySpan<byte> header)
    {
        bool found = false;
        EbmlChildren children = EbmlReader.Children(header);
        while (children.MoveNext())
        {
            // ffmpeg 8.1.3 answers "is not implemented" and exits with an error for each of these: an EBML read version
            // above 1, IDs longer than 4 bytes, sizes longer than 8 bytes, or a DocType read version above 3. Absent
            // elements have defaults ffmpeg accepts.
            long limit = children.Id switch
            {
                MatroskaIds.EbmlReadVersion => 1,
                MatroskaIds.EbmlMaxIdLength => 4,
                MatroskaIds.EbmlMaxSizeLength => 8,
                MatroskaIds.DocTypeReadVersion => 3,
                _ => -1,
            };
            if (limit >= 0)
            {
                long value = EbmlReader.UintOf(children.Data);
                if (children.Data.Length > 8 || value < 0 || value > limit)
                {
                    throw Abort(
                        FallbackReason.UnsupportedDocType,
                        "the EBML header asks for a reader this plugin and ffmpeg are not (element 0x" + children.Id.ToString("X", CultureInfo.InvariantCulture) + " is 0x" + TrackInfo.Hex(children.Data) + ", at most " + Num(limit) + " is supported)");
                }

                continue;
            }

            if (children.Id != MatroskaIds.DocType)
            {
                continue;
            }

            if (!children.Data.SequenceEqual("matroska"u8))
            {
                throw Abort(FallbackReason.UnsupportedDocType, "DocType is 0x" + TrackInfo.Hex(children.Data));
            }

            found = true;
        }

        if (children.Malformed)
        {
            throw Abort(FallbackReason.UnsupportedDocType, "the EBML header cannot be read");
        }

        if (!found)
        {
            throw Abort(FallbackReason.UnsupportedDocType, "the EBML header has no DocType");
        }
    }

    // The first location found for an ID wins.
    private void RememberFirst(uint id, long data, long size)
    {
        switch (id)
        {
            case MatroskaIds.Info:
                if (_infoData < 0)
                {
                    _infoData = data;
                    _infoSize = size;
                }

                break;
            case MatroskaIds.Tracks:
                if (_tracksData < 0)
                {
                    _tracksData = data;
                    _tracksSize = size;
                }

                break;
            case MatroskaIds.Cues:
                if (_cuesData < 0)
                {
                    _cuesData = data;
                    _cuesSize = size;
                }

                break;
            case MatroskaIds.Tags:
                if (_tagsData < 0)
                {
                    _tagsData = data;
                    _tagsSize = size;
                }

                break;
            case MatroskaIds.SeekHead:
                if (_seekHeadData < 0)
                {
                    _seekHeadData = data;
                    _seekHeadSize = size;
                }

                break;
        }
    }

    // depth 0: the SeekHead the top-level scan found; depth 1: the one it points at. Never deeper.
    private void ReadSeekHead(long data, long size, int depth)
    {
        if (size > MaxSeekHeadBytes)
        {
            throw Abort(FallbackReason.IndexTooLarge, "a SeekHead of " + Num(size) + " bytes");   // before the read
        }

        // The nested SeekHead is processed in the middle of the outer one (the order decides which location wins), so it
        // gets an array of its own instead of the header buffer. Both are at most 1 MiB.
        byte[] buffer = depth == 0 ? EnsureHeader((int)size) : GC.AllocateUninitializedArray<byte>((int)size);
        int got = _reader.ReadFully(buffer.AsSpan(0, (int)size), data);   // a short read is accepted
        ReadOnlySpan<byte> span = buffer.AsSpan(0, got);

        EbmlChildren seeks = EbmlReader.Children(span);
        while (seeks.MoveNext())
        {
            if (seeks.Id != MatroskaIds.Seek)
            {
                continue;
            }

            uint seekId = 0;
            long seekPosition = -1;
            EbmlChildren fields = EbmlReader.Children(span, seeks.DataStart, seeks.DataEnd);
            while (fields.MoveNext())
            {
                if (fields.Id == MatroskaIds.SeekId)
                {
                    seekId = unchecked((uint)EbmlReader.UintOf(fields.Data));
                }
                else if (fields.Id == MatroskaIds.SeekPosition)
                {
                    seekPosition = EbmlReader.UintOf(fields.Data);
                }
            }

            if (fields.Malformed)
            {
                throw Abort(FallbackReason.MalformedEbml, "malformed Seek entry");
            }

            if (seekId != MatroskaIds.Cues && seekId != MatroskaIds.Tags && seekId != MatroskaIds.Tracks
                && seekId != MatroskaIds.Info && seekId != MatroskaIds.SeekHead)
            {
                continue;
            }

            if (seekPosition < 0)
            {
                continue;
            }

            // Written as a subtraction, so that the sum below cannot overflow.
            if (seekPosition >= _reader.Length - SegmentStart)
            {
                throw Abort(FallbackReason.FileTruncated, "a SeekHead entry points past the end of the file");
            }

            long target = SegmentStart + seekPosition;
            if (!_reader.TryReadElementHeader(target, out uint foundId, out long foundSize, out long foundData)
                || foundId != seekId || foundSize < 0)
            {
                throw Abort(FallbackReason.SeekEntryMismatch, "a SeekHead entry does not point at the element it names");
            }

            if (seekId == MatroskaIds.SeekHead)
            {
                if (depth == 0 && foundData != data)
                {
                    ReadSeekHead(foundData, foundSize, 1);
                }

                continue;
            }

            RememberFirst(seekId, foundData, foundSize);
        }

        if (seeks.Malformed)
        {
            throw Abort(FallbackReason.MalformedEbml, "malformed SeekHead");
        }
    }

    // Reads one index element whole into the header buffer. A large one is read in the heavy phase only.
    private ReadOnlySpan<byte> ReadHeaderElement(string name, long data, long size, int limit)
    {
        if (size > _reader.Length - data)
        {
            throw Abort(FallbackReason.FileTruncated, name + " runs past the end of the file");
        }

        if (size > limit)
        {
            throw Abort(FallbackReason.IndexTooLarge, name + " is " + Num(size) + " bytes long (at most " + Num(limit) + " are read)");
        }

        if (size > LightHeaderElementBytes)
        {
            _enterHeavyPhase();
        }

        byte[] buffer = EnsureHeader((int)size);
        int got = _reader.ReadFully(buffer.AsSpan(0, (int)size), data);
        if (got != size)
        {
            throw Abort(FallbackReason.FileTruncated, "short read of " + name);
        }

        return buffer.AsSpan(0, got);
    }

    private void ParseInfo(ReadOnlySpan<byte> buffer)
    {
        EbmlChildren children = EbmlReader.Children(buffer);
        while (children.MoveNext())
        {
            if (children.Id == MatroskaIds.TimestampScale)
            {
                TimestampScale = EbmlReader.UintOf(children.Data);
            }
            else if (children.Id == MuxingAppId || children.Id == WritingAppId)
            {
                // Informational: not used by any gate.
                byte[] kept = children.Data.Slice(0, Math.Min(children.Data.Length, 96)).ToArray();
                if (children.Id == MuxingAppId)
                {
                    MuxingApp = kept;
                }
                else
                {
                    WritingApp = kept;
                }
            }
        }

        if (children.Malformed)
        {
            throw Abort(FallbackReason.MalformedEbml, "malformed Info");
        }
    }

    // One loop per level of the schema; nothing recurses to a depth the file chooses.
    private static TrackInfo[] ParseTracks(ReadOnlySpan<byte> buffer)
    {
        var tracks = new List<TrackInfo>();
        EbmlChildren entries = EbmlReader.Children(buffer);
        while (entries.MoveNext())
        {
            if (entries.Id != MatroskaIds.TrackEntry)
            {
                continue;
            }

            if (tracks.Count >= MaxTracks)
            {
                throw Abort(FallbackReason.IndexTooLarge, "more than 1024 TrackEntry elements");
            }

            var track = new TrackInfo { Index = tracks.Count };
            EbmlChildren fields = EbmlReader.Children(buffer, entries.DataStart, entries.DataEnd);
            while (fields.MoveNext())
            {
                switch (fields.Id)
                {
                    case MatroskaIds.TrackNumber:
                        track.Number = EbmlReader.UintOf(fields.Data);
                        break;
                    case MatroskaIds.TrackUid:
                        track.Uid = EbmlReader.UintOf(fields.Data);
                        break;
                    case MatroskaIds.TrackType:
                        track.Type = EbmlReader.UintOf(fields.Data);
                        break;
                    case MatroskaIds.CodecId:
                        if (fields.Data.Length > TrackInfo.MaxCodecIdBytes)
                        {
                            track.CodecId = Array.Empty<byte>();
                            track.CodecIdTooLong = true;
                        }
                        else
                        {
                            track.CodecId = fields.Data.ToArray();
                            track.CodecIdTooLong = false;
                        }

                        break;
                    case MatroskaIds.CodecDelay:
                        track.CodecDelay = EbmlReader.UintOf(fields.Data);
                        break;
                    case MatroskaIds.TrackTimestampScale:
                        if (!IsFloatOne(fields.Data))
                        {
                            track.TimestampScaleNot1 = true;
                        }

                        break;
                    case MatroskaIds.DefaultDuration:
                        track.DefaultDuration = EbmlReader.UintOf(fields.Data);
                        break;
                    case MatroskaIds.ContentEncodings:
                        ParseContentEncodings(buffer, fields.DataStart, fields.DataEnd, track);
                        break;
                }
            }

            if (fields.Malformed)
            {
                throw Abort(FallbackReason.MalformedEbml, "malformed TrackEntry");
            }

            tracks.Add(track);
        }

        if (entries.Malformed)
        {
            throw Abort(FallbackReason.MalformedEbml, "malformed Tracks");
        }

        return tracks.ToArray();
    }

    // True for exactly the 4-byte or the 8-byte IEEE encoding of 1.0.
    private static bool IsFloatOne(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> single = [0x3F, 0x80, 0x00, 0x00];
        ReadOnlySpan<byte> real = [0x3F, 0xF0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        return data.SequenceEqual(single) || data.SequenceEqual(real);
    }

    // An encoding applies to the frame contents when bit 0 of its scope is set; only its compression counts.
    private static void ParseContentEncodings(ReadOnlySpan<byte> buffer, int start, int end, TrackInfo track)
    {
        EbmlChildren encodings = EbmlReader.Children(buffer, start, end);
        while (encodings.MoveNext())
        {
            if (encodings.Id != MatroskaIds.ContentEncoding)
            {
                continue;
            }

            track.Encodings++;
            long scope = 1;
            long compression = -1;
            int settingsStart = 0;
            int settingsLength = 0;
            bool hasMethod = false;
            EbmlChildren fields = EbmlReader.Children(buffer, encodings.DataStart, encodings.DataEnd);
            while (fields.MoveNext())
            {
                switch (fields.Id)
                {
                    case MatroskaIds.ContentEncodingScope:
                        scope = EbmlReader.UintOf(fields.Data);
                        break;
                    case MatroskaIds.ContentEncodingType:
                        if (fields.Data.Length > 8 || EbmlReader.UintOf(fields.Data) != 0)
                        {
                            track.EncodingTypeNotCompression = true;
                        }

                        break;
                    case MatroskaIds.ContentEncryption:
                        track.Encrypted = true;
                        hasMethod = true;
                        break;
                    case MatroskaIds.ContentCompression:
                        hasMethod = true;
                        compression = 0;
                        EbmlChildren comp = EbmlReader.Children(buffer, fields.DataStart, fields.DataEnd);
                        while (comp.MoveNext())
                        {
                            if (comp.Id == MatroskaIds.ContentCompAlgo)
                            {
                                compression = EbmlReader.UintOf(comp.Data);
                            }
                            else if (comp.Id == MatroskaIds.ContentCompSettings)
                            {
                                if (comp.Data.Length > TrackInfo.MaxCompSettingsBytes)
                                {
                                    settingsStart = 0;
                                    settingsLength = 0;
                                    track.CompSettingsTooLong = true;   // not kept; the track's encoding is unsupported
                                }
                                else
                                {
                                    // Remembered by position only. KeepStrippedHeaders copies them, for requested tracks.
                                    settingsStart = comp.DataStart;
                                    settingsLength = comp.DataEnd - comp.DataStart;
                                }
                            }
                        }

                        if (comp.Malformed)
                        {
                            throw Abort(FallbackReason.MalformedEbml, "malformed ContentCompression");
                        }

                        break;
                }
            }

            if (fields.Malformed)
            {
                throw Abort(FallbackReason.MalformedEbml, "malformed ContentEncoding");
            }

            if (!hasMethod)
            {
                track.EncodingWithoutMethod = true;
            }

            if ((scope & 1) != 0)
            {
                track.Compression = compression;
                track.StrippedHeaderStart = settingsStart;
                track.StrippedHeaderLength = settingsLength;
            }
        }

        if (encodings.Malformed)
        {
            throw Abort(FallbackReason.MalformedEbml, "malformed ContentEncodings");
        }
    }

    // One job per distinct requested track that exists. Cue entries and statistics tags are kept for these only.
    private void BuildSlots()
    {
        IReadOnlyList<TrackOutput> outputs = _selectOutputs(Tracks);
        Outputs = outputs;
        var jobs = new List<TrackJob>();
        var slotByTrackIndex = new Dictionary<int, int>();
        _slotOfOutput = new int[outputs.Count];
        for (int i = 0; i < outputs.Count; i++)
        {
            int trackIndex = outputs[i].TrackIndex;
            if (trackIndex < 0 || trackIndex >= Tracks.Length)
            {
                _slotOfOutput[i] = -1;   // TrackNotFound, reported at its place in the gate order
                continue;
            }

            if (!slotByTrackIndex.TryGetValue(trackIndex, out int slot))
            {
                slot = jobs.Count;
                slotByTrackIndex.Add(trackIndex, slot);
                jobs.Add(new TrackJob(Tracks[trackIndex]));
            }

            _slotOfOutput[i] = slot;
        }

        _trackNumbers = new HashSet<long>(Tracks.Length);
        foreach (TrackInfo t in Tracks)
        {
            _trackNumbers.Add(t.Number);
        }

        Jobs = jobs.ToArray();
        _slotByNumber = new Dictionary<long, int>(Jobs.Length);
        _slotByUid = new Dictionary<long, int>(Jobs.Length);
        _nextSlotSameUid = new int[Jobs.Length];
        for (int slot = Jobs.Length - 1; slot >= 0; slot--)
        {
            // Lowest slot first in each chain. Two requested tracks can only share a number in a file that
            // FileLevelGates rejects before anything is extracted; the first one gets the cue entries until then.
            _slotByNumber[Jobs[slot].Track.Number] = slot;
            _nextSlotSameUid[slot] = _slotByUid.TryGetValue(Jobs[slot].Track.Uid, out int next) ? next : -1;
            _slotByUid[Jobs[slot].Track.Uid] = slot;
        }
    }

    /// <summary>Stripped headers of the requested tracks together: above this many bytes the request is refused.</summary>
    public const int MaxKeptCompSettingsBytes = 1 << 20;

    // ContentCompSettings (the stripped header of algorithm 3) are copied out of the Tracks element for requested
    // tracks only, while that element is still in the header buffer. Each is at most 64 KiB; a request may name 1,024
    // tracks, so their sum is limited too. A request over the limit is refused in OutputGates, at the place the
    // per-track limit is reported.
    private void KeepStrippedHeaders(ReadOnlySpan<byte> tracksElement)
    {
        long total = 0;
        foreach (TrackJob job in Jobs)
        {
            TrackInfo t = job.Track;
            if (t.Compression != 3 || t.StrippedHeaderLength <= 0 || t.StrippedHeader.Length != 0)
            {
                continue;   // only header stripping uses its settings; a track requested twice has one job
            }

            total += t.StrippedHeaderLength;
            if (total > MaxKeptCompSettingsBytes)
            {
                _compSettingsOverTotal = true;
                return;
            }

            t.StrippedHeader = tracksElement.Slice(t.StrippedHeaderStart, t.StrippedHeaderLength).ToArray();
        }
    }

    // Two passes over the buffer: validate and count, then fill an array of exactly that size.
    private void ParseCues(ReadOnlySpan<byte> buffer)
    {
        long kept = 0;
        int visited = 0;
        EbmlChildren points = EbmlReader.Children(buffer);
        while (points.MoveNext())
        {
            if (points.Id != MatroskaIds.CuePoint)
            {
                continue;
            }

            if ((++visited & 0xFFF) == 0)
            {
                _reader.ThrowIfStopping();   // a Cues element can hold millions of entries
            }

            long cueTime = -1;
            int positions = 0;
            bool incomplete = false;
            EbmlChildren fields = EbmlReader.Children(buffer, points.DataStart, points.DataEnd);
            while (fields.MoveNext())
            {
                if (fields.Id == MatroskaIds.CueTime)
                {
                    cueTime = EbmlReader.UintOf(fields.Data);
                }
                else if (fields.Id == MatroskaIds.CueTrackPositions)
                {
                    if (positions >= MaxCuePositionsPerPoint)
                    {
                        throw Abort(FallbackReason.IndexTooLarge, "more than 1024 CueTrackPositions in one CuePoint");
                    }

                    positions++;
                    ReadCuePosition(buffer, fields.DataStart, fields.DataEnd, out long track, out long cluster, out long relative);
                    if (track < 0 || cluster < 0)
                    {
                        incomplete = true;
                    }
                    else if (_slotByNumber.TryGetValue(track, out int slot))
                    {
                        kept++;
                        TrackJob job = Jobs[slot];
                        job.CueCount++;
                        if (relative < 0)
                        {
                            job.AnyCueWithoutRelativePosition = true;
                        }
                    }
                    else if (!_undefinedCueTrack.HasValue && !_trackNumbers.Contains(track))
                    {
                        _undefinedCueTrack = track;   // reported with the other track gates, at its place in the order
                    }
                }
            }

            if (fields.Malformed)
            {
                throw Abort(FallbackReason.MalformedEbml, "malformed CuePoint");
            }

            // Every position of a cue point needs a time, a track and a cluster position.
            if (positions > 0 && (cueTime < 0 || incomplete))
            {
                throw Abort(FallbackReason.MalformedEbml, "a cue entry lacks its time, track or cluster position");
            }
        }

        if (points.Malformed)
        {
            throw Abort(FallbackReason.MalformedEbml, "malformed Cues");
        }

        if (kept > MaxWants)
        {
            throw Abort(FallbackReason.IndexTooLarge, Num(kept) + " blocks to extract");   // before the array exists
        }

        if (kept > LightWants)
        {
            _enterHeavyPhase();
        }

        var wants = new Want[kept];
        int n = 0;
        points = EbmlReader.Children(buffer);
        while (points.MoveNext())
        {
            if (points.Id != MatroskaIds.CuePoint)
            {
                continue;
            }

            if ((++visited & 0xFFF) == 0)
            {
                _reader.ThrowIfStopping();
            }

            long cueTime = -1;
            EbmlChildren fields = EbmlReader.Children(buffer, points.DataStart, points.DataEnd);
            while (fields.MoveNext())
            {
                if (fields.Id == MatroskaIds.CueTime)
                {
                    cueTime = EbmlReader.UintOf(fields.Data);
                }
            }

            fields = EbmlReader.Children(buffer, points.DataStart, points.DataEnd);
            while (fields.MoveNext())
            {
                if (fields.Id != MatroskaIds.CueTrackPositions)
                {
                    continue;
                }

                ReadCuePosition(buffer, fields.DataStart, fields.DataEnd, out long track, out long cluster, out long relative);
                if (_slotByNumber.TryGetValue(track, out int slot))
                {
                    // Off holds the relative position until BuildWants turns it into a file offset.
                    wants[n] = new Want { Off = relative, Time = cueTime, Cluster = cluster, Job = slot, Sequence = n };
                    n++;
                }
            }
        }

        if (n != wants.Length)
        {
            throw Abort(FallbackReason.InternalError, "the two passes over Cues disagree");
        }

        Wants = wants;
    }

    private static void ReadCuePosition(ReadOnlySpan<byte> buffer, int start, int end, out long track, out long cluster, out long relative)
    {
        track = -1;
        cluster = -1;
        relative = -1;
        EbmlChildren fields = EbmlReader.Children(buffer, start, end);
        while (fields.MoveNext())
        {
            switch (fields.Id)
            {
                case MatroskaIds.CueTrack:
                    track = EbmlReader.UintOf(fields.Data);
                    break;
                case MatroskaIds.CueClusterPosition:
                    cluster = EbmlReader.UintOf(fields.Data);
                    break;
                case MatroskaIds.CueRelativePosition:
                    relative = EbmlReader.UintOf(fields.Data);
                    break;
            }
        }

        if (fields.Malformed)
        {
            throw Abort(FallbackReason.MalformedEbml, "malformed CueTrackPositions");
        }
    }

    // Names are compared as bytes; a value is kept only for the UID of a requested track, as at most 20
    // bytes or the mark "too long"; no string is ever created from a tag.
    private void ParseTags(ReadOnlySpan<byte> buffer)
    {
        // Tracks that share a UID form a chain and always receive the same values. While the Tags element is walked,
        // only the first track of a chain (its head: the slot _slotByUid names) is marked and given the values; the
        // rest of each chain gets them once, after the walk. A Tag therefore costs one lookup per UID it names,
        // however many requested tracks share that UID. A crafted file could otherwise combine 1,000 tracks without a
        // TrackUID with millions of Tags naming UID 0, at one walk of the chain per Tag.
        int[] matched = new int[Jobs.Length];
        int[] stamp = new int[Jobs.Length];
        int serial = 0;
        ReadOnlySpan<byte> framesName = "NUMBER_OF_FRAMES"u8;
        ReadOnlySpan<byte> framesPrefix = "NUMBER_OF_FRAMES-"u8;
        ReadOnlySpan<byte> bytesName = "NUMBER_OF_BYTES"u8;
        ReadOnlySpan<byte> bytesPrefix = "NUMBER_OF_BYTES-"u8;

        EbmlChildren tags = EbmlReader.Children(buffer);
        while (tags.MoveNext())
        {
            if (tags.Id != MatroskaIds.Tag)
            {
                continue;
            }

            serial++;
            if ((serial & 0xFF) == 0)
            {
                _reader.ThrowIfStopping();   // a Tags element can hold a million tags
            }

            int matchedCount = 0;
            int uidCount = 0;
            int framesStart = 0, framesEnd = 0;   // an empty range counts as absent
            int bytesStart = 0, bytesEnd = 0;
            EbmlChildren fields = EbmlReader.Children(buffer, tags.DataStart, tags.DataEnd);
            while (fields.MoveNext())
            {
                if (fields.Id == MatroskaIds.Targets)
                {
                    EbmlChildren targets = EbmlReader.Children(buffer, fields.DataStart, fields.DataEnd);
                    while (targets.MoveNext())
                    {
                        if (targets.Id != MatroskaIds.TagTrackUid)
                        {
                            continue;
                        }

                        if (uidCount >= MaxTagUidsPerTag)
                        {
                            throw Abort(FallbackReason.IndexTooLarge, "more than 1024 TagTrackUID in one Tag");
                        }

                        uidCount++;
                        long uid = EbmlReader.UintOf(targets.Data);
                        if (_slotByUid.TryGetValue(uid, out int slot) && stamp[slot] != serial)
                        {
                            stamp[slot] = serial;
                            matched[matchedCount++] = slot;   // the head of the chain stands for all of it
                            TagChainSteps++;
                        }
                    }

                    if (targets.Malformed)
                    {
                        throw Abort(FallbackReason.MalformedEbml, "malformed Targets");
                    }
                }
                else if (fields.Id == MatroskaIds.SimpleTag)
                {
                    int nameStart = 0, nameEnd = 0, valueStart = 0, valueEnd = 0;
                    EbmlChildren simple = EbmlReader.Children(buffer, fields.DataStart, fields.DataEnd);
                    while (simple.MoveNext())
                    {
                        if (simple.Id == MatroskaIds.TagName)
                        {
                            nameStart = simple.DataStart;
                            nameEnd = simple.DataEnd;
                        }
                        else if (simple.Id == MatroskaIds.TagString)
                        {
                            valueStart = simple.DataStart;
                            valueEnd = simple.DataEnd;
                        }
                    }

                    if (simple.Malformed)
                    {
                        throw Abort(FallbackReason.MalformedEbml, "malformed SimpleTag");
                    }

                    // mkvmerge writes NUMBER_OF_FRAMES; older versions NUMBER_OF_FRAMES-eng. The exact name takes
                    // precedence.
                    ReadOnlySpan<byte> name = buffer.Slice(nameStart, nameEnd - nameStart);
                    if (name.SequenceEqual(framesName) || (framesEnd == framesStart && name.StartsWith(framesPrefix)))
                    {
                        framesStart = valueStart;
                        framesEnd = valueEnd;
                    }

                    if (name.SequenceEqual(bytesName) || (bytesEnd == bytesStart && name.StartsWith(bytesPrefix)))
                    {
                        bytesStart = valueStart;
                        bytesEnd = valueEnd;
                    }
                }
            }

            if (fields.Malformed)
            {
                throw Abort(FallbackReason.MalformedEbml, "malformed Tag");
            }

            // An empty value counts as absent; a later Tag for the same UID overwrites.
            if (matchedCount > 0)
            {
                // One copy per Tag, shared by every track the Tag names; the values are never changed afterwards.
                StatisticValue frames = framesEnd > framesStart ? StatisticValue.From(buffer.Slice(framesStart, framesEnd - framesStart)) : default;
                StatisticValue bytes = bytesEnd > bytesStart ? StatisticValue.From(buffer.Slice(bytesStart, bytesEnd - bytesStart)) : default;
                for (int i = 0; i < matchedCount; i++)
                {
                    TrackJob job = Jobs[matched[i]];
                    if (frames.Present)
                    {
                        job.TagFrames = frames;
                    }

                    if (bytes.Present)
                    {
                        job.TagBytes = bytes;
                    }
                }
            }
        }

        if (tags.Malformed)
        {
            throw Abort(FallbackReason.MalformedEbml, "malformed Tags");
        }

        // The rest of each chain: the same values as its head.
        foreach (int head in _slotByUid.Values)
        {
            TrackJob first = Jobs[head];
            for (int slot = _nextSlotSameUid[head]; slot >= 0; slot = _nextSlotSameUid[slot])
            {
                Jobs[slot].TagFrames = first.TagFrames;
                Jobs[slot].TagBytes = first.TagBytes;
                TagChainSteps++;
            }
        }
    }

    /// <summary>Slots marked or filled while the Tags element was processed. For tests: bounded by the TagTrackUID elements read plus the requested tracks.</summary>
    public long TagChainSteps { get; private set; }

    // ------------------------------------------------------------------------------------------------------------
    // Gates on the file as a whole and on every track of it, requested or not: track by track, in TrackEntry order.
    // ------------------------------------------------------------------------------------------------------------

    private void FileLevelGates()
    {
        if (TimestampScale != 1000000)
        {
            throw Abort(FallbackReason.TimestampScaleNot1ms, "timestamp scale " + Num(TimestampScale) + " is not 1 ms");
        }

        var numbers = new HashSet<long>();
        foreach (TrackInfo t in Tracks)
        {
            string stream = "stream " + Num(t.Index);
            if (t.Type != MatroskaIds.TrackTypeVideo && t.Type != MatroskaIds.TrackTypeAudio && t.Type != MatroskaIds.TrackTypeSubtitle)
            {
                throw Abort(FallbackReason.UnusualTrack, stream + " has track type " + Num(t.Type));
            }

            if (t.CodecIdTooLong)
            {
                throw Abort(FallbackReason.UnusualTrack, stream + " has a CodecID over 255 bytes");
            }

            if (t.CodecId.Length == 0)
            {
                throw Abort(FallbackReason.UnusualTrack, stream + " has no CodecID");
            }

            // ffmpeg creates no stream for a track whose CodecID contradicts its type, and -map 0:N then names
            // another track.
            byte first = t.CodecId[0];
            bool consistent = t.Type == MatroskaIds.TrackTypeVideo ? first == (byte)'V'
                : t.Type == MatroskaIds.TrackTypeAudio ? first == (byte)'A'
                : first == (byte)'S' || first == (byte)'D';
            if (!consistent)
            {
                throw Abort(FallbackReason.UnusualTrack, stream + " has CodecID 0x" + TrackInfo.Hex(t.CodecId) + ", which contradicts track type " + Num(t.Type));
            }

            // Blocks and cue entries name their track by its number, so it must be unique and not 0.
            if (t.Number == 0 || !numbers.Add(t.Number))
            {
                throw Abort(FallbackReason.UnusualTrack, stream + " has track number " + Num(t.Number) + ", which is 0 or used twice");
            }

            // ffmpeg shifts timestamps by the codec delay, those of a subtitle track too: no track may have one.
            if (t.CodecDelay != 0)
            {
                throw Abort(FallbackReason.CodecDelay, stream + " has a codec delay of " + Num(t.CodecDelay) + " ns");
            }

            // ffmpeg scales the track's timestamps by this value; the extractor does not.
            if (t.TimestampScaleNot1)
            {
                throw Abort(FallbackReason.TrackTimestampScaleNot1, stream + " has a TrackTimestampScale other than 1.0");
            }
        }

        // ffmpeg fails a block whose track number Tracks does not define ("Invalid track number") and then loses the
        // rest of that cluster. A cue entry for such a number means the file has such blocks.
        if (_undefinedCueTrack.HasValue)
        {
            throw Abort(FallbackReason.UnusualTrack, "the index names track number " + Num(_undefinedCueTrack.Value) + ", which Tracks does not define");
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Gates on the requested tracks: per output, in request order.
    // ------------------------------------------------------------------------------------------------------------

    private void OutputGates()
    {
        for (int i = 0; i < Outputs.Count; i++)
        {
            TrackOutput output = Outputs[i];
            string stream = "stream " + Num(output.TrackIndex);
            if (_slotOfOutput[i] < 0)
            {
                throw Abort(FallbackReason.TrackNotFound, stream + " does not exist (the file has " + Num(Tracks.Length) + " tracks)");
            }

            TrackJob job = Jobs[_slotOfOutput[i]];
            TrackInfo t = job.Track;
            bool kindMatches = (output.Kind == SubtitleKind.Sup && t.IsPgs) || (output.Kind == SubtitleKind.Srt && t.IsText);
            if (!kindMatches)
            {
                throw Abort(
                    FallbackReason.UnsupportedCodec,
                    stream + " (track type " + Num(t.Type) + ", CodecID 0x" + TrackInfo.Hex(t.CodecId) + ") cannot be copied to " + output.Kind);
            }

            if (t.Encrypted || t.Encodings > 1 || (t.Compression != -1 && t.Compression != 0 && t.Compression != 3) || t.CompSettingsTooLong
                || t.EncodingTypeNotCompression || t.EncodingWithoutMethod || _compSettingsOverTotal)
            {
                throw Abort(
                    FallbackReason.UnsupportedTrackEncoding,
                    stream + " uses an unsupported encoding (encrypted=" + (t.Encrypted ? "1" : "0") + ", encodings=" + Num(t.Encodings)
                        + ", algorithm=" + Num(t.Compression) + (t.CompSettingsTooLong ? ", settings over 64 KiB" : string.Empty)
                        + (t.EncodingTypeNotCompression ? ", an encoding type other than compression" : string.Empty)
                        + (t.EncodingWithoutMethod ? ", an encoding that names neither compression nor encryption" : string.Empty)
                        + (_compSettingsOverTotal ? ", settings of the requested tracks over 1 MiB together" : string.Empty) + ")");
            }

            // ffmpeg substitutes the default duration for a missing or zero block duration of a text track.
            if (output.Kind == SubtitleKind.Srt && t.DefaultDuration != 0)
            {
                throw Abort(FallbackReason.SubtitleDefaultDuration, stream + " has a default duration of " + Num(t.DefaultDuration) + " ns");
            }

            if (!job.GatesPassed)
            {
                job.Kind = output.Kind;
                job.WantFrames = job.CueCount;
                if (job.TagFrames.Present && job.TagBytes.Present)
                {
                    if (!job.TagFrames.TryParse(out long frames) || !job.TagBytes.TryParse(out long bytes))
                    {
                        throw Abort(
                            FallbackReason.StatisticsUnreadable,
                            stream + " has unreadable statistics tags (frames " + job.TagFrames.Describe() + ", bytes " + job.TagBytes.Describe() + ")");
                    }

                    if (frames != job.CueCount)
                    {
                        throw Abort(FallbackReason.CueCountMismatch, stream + ": the index lists " + Num(job.CueCount) + " blocks but the track has " + Num(frames));
                    }

                    job.WantBytes = bytes;
                }
                else
                {
                    if (!_options.AllowUnverified)
                    {
                        throw Abort(FallbackReason.NoStatisticsTags, stream + " has no statistics tags to verify against");
                    }

                    if (job.CueCount == 0)
                    {
                        throw Abort(FallbackReason.TrackNotInIndex, stream + " is not in the index");
                    }

                    Verified = false;
                }

                if (job.AnyCueWithoutRelativePosition)
                {
                    throw Abort(FallbackReason.NoCueRelativePosition, stream + ": the index has no block positions (old muxer)");
                }

                // A track without blocks could only give an empty file.
                if (_options.RejectEmptyOutputs && job.CueCount == 0)
                {
                    throw Abort(FallbackReason.EmptyOutput, stream + " has no blocks");
                }

                job.GatesPassed = true;
            }

            job.OutputIndices.Add(i);
        }
    }

    // Cue times can be written as they are only if ffmpeg would use 0 as the file's start time; see StartAtZeroCheck.
    private void StartCheck()
    {
        if (FirstCluster < 0)
        {
            throw Abort(FallbackReason.StartNotZero, "no Cluster among the first top-level elements");
        }

        byte[] buffer = EnsureHeader(StartAtZeroCheck.ReadBytes);
        int got = _reader.ReadFully(buffer.AsSpan(0, StartAtZeroCheck.ReadBytes), FirstCluster);
        var byNumber = new Dictionary<long, TrackInfo>(Tracks.Length);
        foreach (TrackInfo t in Tracks)
        {
            byNumber[t.Number] = t;
        }

        if (!StartAtZeroCheck.Run(buffer.AsSpan(0, got), byNumber, out StartVerdict why, out long firstTimestamp))
        {
            throw Abort(
                FallbackReason.StartNotZero,
                why switch
                {
                    StartVerdict.FirstBlockNotAtZero => "the first audio or video block of the file has timestamp " + Num(firstTimestamp) + " ms, not 0",
                    StartVerdict.LateBlockFirst => "a block at 1 s or later is stored in front of the first audio or video block; ffmpeg may take a later start time",
                    _ => "could not confirm that the file starts at timestamp 0",
                });
        }

        // On the bytes that are in memory anyway: a block of a track number that Tracks does not define.
        if (StartAtZeroCheck.FindBlockOfUndefinedTrack(buffer.AsSpan(0, got), byNumber, out long undefined))
        {
            throw Abort(FallbackReason.UnusualTrack, "the first clusters hold a block of track number " + Num(undefined) + ", which Tracks does not define");
        }
    }

    // Turns the cue entries into validated file offsets, sorts them, rejects duplicates and counts the spans.
    private void BuildWants()
    {
        Want[] wants = Wants;
        long length = _reader.Length;
        long room = length - SegmentStart;   // SegmentStart <= length: its header was read from the file
        for (int i = 0; i < wants.Length; i++)
        {
            long relative = wants[i].Off;
            long cluster = wants[i].Cluster;

            // off = segment + cluster + 5 + relative, the block position if the cluster's size field were one byte long.
            // The cluster position and the relative position must each be below the file length, and so must the sum.
            if (cluster < 0 || relative < 0 || cluster >= length || relative >= length
                || cluster >= room || relative >= room - cluster || 5 >= room - cluster - relative)
            {
                throw Abort(
                    FallbackReason.FileTruncated,
                    "a cue entry points outside the file (cluster " + Num(cluster) + ", relative " + Num(relative) + ", file " + Num(length) + ")");
            }

            if (wants[i].Time > MaxTimestamp)
            {
                throw Abort(FallbackReason.TimestampOutOfRange, "a cue time of " + Num(wants[i].Time) + " ms");
            }

            // ffmpeg reads nothing behind the end of a Segment of known size.
            if (SegmentStart + cluster + 5 + relative >= SegmentEnd)
            {
                throw Abort(FallbackReason.MalformedEbml, "a cue entry points past the end of the Segment");
            }

            wants[i].Off = SegmentStart + cluster + 5 + relative;
        }

        // Array.Sort is not stable; WantOrder compares (Off, Job, Sequence), which leaves no ties.
        Array.Sort(wants, WantOrder.Instance);

        for (int i = 1; i < wants.Length; i++)
        {
            if (wants[i].Off == wants[i - 1].Off && wants[i].Job == wants[i - 1].Job)
            {
                throw Abort(
                    FallbackReason.DuplicateCue,
                    "two cue entries of stream " + Num(Jobs[wants[i].Job].Track.Index) + " point at offset " + Num(wants[i].Off));
            }
        }

        var planner = new SpanPlanner(wants, _options);
        int spans = 0;
        long largest = 0;
        while (planner.TryNext(out PlannedSpan span))
        {
            spans++;
            largest = Math.Max(largest, span.End - span.Start);
        }

        SpanCount = spans;
        LargestSpanBytes = largest;
    }
}
