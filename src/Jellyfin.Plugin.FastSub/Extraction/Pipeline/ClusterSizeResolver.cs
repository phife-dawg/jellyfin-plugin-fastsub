// The length of a cluster's size field, worked out once per cluster.
//
// A cue gives a block's position relative to the start of its cluster's data, which begins after a size field 1 to 8
// bytes long. Rather than spend a seek reading every cluster header, all eight possibilities are tried; a candidate
// counts if a strict parse finds a non-laced block of this track there, it decodes, and it passes the content check.
// If exactly one counts, that is the length. Anything else: read the cluster's header and be exact.

using System;
using System.Globalization;
using Jellyfin.Plugin.FastSub.Extraction.Ebml;
using Jellyfin.Plugin.FastSub.Extraction.IO;
using Jellyfin.Plugin.FastSub.Extraction.Matroska;

namespace Jellyfin.Plugin.FastSub.Extraction.Pipeline;

internal sealed class ClusterSizeResolver
{
    private readonly SourceReader _reader;
    private readonly BlockParser _parser;
    private readonly PayloadDecoder _decoder;
    private readonly long _segmentStart;

    private readonly bool _segmentSizeKnown;

    public ClusterSizeResolver(SourceReader reader, BlockParser parser, PayloadDecoder decoder, long segmentStart, bool segmentSizeKnown)
    {
        _reader = reader;
        _parser = parser;
        _decoder = decoder;
        _segmentStart = segmentStart;
        _segmentSizeKnown = segmentSizeKnown;
    }

    /// <summary>Clusters whose size-field length had to be read from the header.</summary>
    public int HeaderReads { get; private set; }

    /// <summary>
    /// Returns the length (1 to 8). When <paramref name="haveBlock"/> is true, <paramref name="block"/> and
    /// <paramref name="decoded"/> are the one valid candidate, still intact in their buffers, and the caller can use them;
    /// otherwise it parses the block again at the resolved position. For a candidate whose buffer was overwritten that
    /// gives the same result (a strict success implies a non-strict success); one that counted only because bytes after
    /// its zlib stream were tolerated fails there.
    /// </summary>
    public int Resolve(in Want want, TrackJob job, out bool haveBlock, out ParsedBlock block, out ArraySegment<byte> decoded)
    {
        haveBlock = false;
        block = default;
        decoded = default;

        TrackInfo track = job.Track;
        bool usesBuffer = track.Compression == 0 || track.Compression == 3;
        int valid = 0;
        int length = 0;
        int mainGeneration = 0;
        bool onlyByTheReferencesRule = false;   // true: the one valid candidate counted only because bytes after its zlib stream were tolerated
        for (int c = 1; c <= 8; c++)
        {
            if (_parser.TryParse(want.Off + c - 1, track.Number, strict: true, out ParsedBlock candidate) != BlockParseResult.Found)
            {
                continue;   // not found, or laced
            }

            // Once a valid candidate sits in the main buffer, later ones are decoded beside it.
            bool intoSide = usesBuffer && valid == 1;
            // Here a zlib stream followed by further bytes counts as decodable, so that such a candidate makes the
            // search ambiguous rather than being passed over (see PayloadDecoder). It is never written: if it is the only
            // one, the caller parses the block again, and it then fails the strict rule.
            DecodeResult result = _decoder.Decode(track, candidate.Payload, intoSide, acceptTrailingBytes: true, out ArraySegment<byte> candidateDecoded, out bool trailingBytes);
            if (result == DecodeResult.SideTooSmall)
            {
                result = _decoder.Decode(track, candidate.Payload, intoSide: false, acceptTrailingBytes: true, out candidateDecoded, out trailingBytes);
            }

            if (result == DecodeResult.TooLarge)
            {
                // Fails the request instead of skipping the candidate, so that the limit cannot change which one wins.
                throw new ExtractionAbortException(
                    FallbackReason.DecompressedTooLarge,
                    "a block of stream " + track.Index.ToString(CultureInfo.InvariantCulture) + " decodes to more than 10,000,000 bytes");
            }

            if (result != DecodeResult.Ok || !ContentValidator.IsPlausible(job.Kind, candidateDecoded, candidate.Duration))
            {
                continue;
            }

            valid++;
            length = c;
            if (valid == 1)
            {
                block = candidate;
                decoded = candidateDecoded;
                mainGeneration = _decoder.MainGeneration;
                onlyByTheReferencesRule = trailingBytes;
            }
        }

        if (valid != 1)
        {
            // None or several: the cluster's own header decides.
            long clusterOffset = _segmentStart + want.Cluster;
            if (!_reader.TryReadElementHeader(clusterOffset, out uint id, out long clusterSize, out long data) || id != MatroskaIds.Cluster)
            {
                throw new ExtractionAbortException(FallbackReason.CueNotAtCluster, "the index does not point at a cluster (offset " + clusterOffset.ToString(CultureInfo.InvariantCulture) + ")");
            }

            // ffmpeg rejects a Cluster of unknown size inside a Segment of known size. Checked here because the header
            // had to be read anyway; MatroskaIndex.Open does the same for the first cluster.
            if (clusterSize < 0 && _segmentSizeKnown)
            {
                throw new ExtractionAbortException(FallbackReason.MalformedEbml, "a Cluster of unknown size inside a Segment of known size");
            }

            HeaderReads++;
            block = default;
            decoded = default;
            return (int)(data - clusterOffset - 4);
        }

        // Is the one valid candidate still where it was? Later candidates may have overwritten the scratch buffer (a
        // block read outside the span) or the main decode buffer (a candidate too large for the side buffer).
        bool rawIntact = !block.InScratch || block.ScratchGeneration == _parser.ScratchGeneration;
        haveBlock = !onlyByTheReferencesRule && (usesBuffer ? mainGeneration == _decoder.MainGeneration : rawIntact);
        if (!haveBlock)
        {
            block = default;
            decoded = default;
        }

        return length;
    }
}
