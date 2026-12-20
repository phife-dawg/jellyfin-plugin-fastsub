// The coordinator of one run: opens the source, has the index read, creates the temporary files, takes the wanted
// blocks out of the spans, checks and writes them, and verifies the totals.
// Plain synchronous code on its own thread. Only the span reads are parallel.
//
// Rules of this file:
//   - No exception leaves ThreadMain. One that did would end the server process.
//   - Only this thread touches the temporary files while the run is at work.
//   - Every way out goes through the same guarded clean-up, then publishes at most one outcome.
//   - The stop flag is checked before any work, before each header read, before each span is waited for, before each
//     block is processed and before each write.

using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using Jellyfin.Plugin.FastSub.Extraction.IO;
using Jellyfin.Plugin.FastSub.Extraction.Matroska;
using Jellyfin.Plugin.FastSub.Extraction.Writers;

namespace Jellyfin.Plugin.FastSub.Extraction.Pipeline;

/// <summary>A request whose shape has been checked, with the output list copied so that the caller cannot change it under the run.</summary>
internal sealed class ValidatedRequest
{
    public ValidatedRequest(string sourcePath, TrackOutput[] outputs, ExtractionOptions options, SourceStamp? expectedSource)
    {
        SourcePath = sourcePath;
        Outputs = outputs;
        Options = options;
        ExpectedSource = expectedSource;
    }

    public string SourcePath { get; }

    public TrackOutput[] Outputs { get; }

    public ExtractionOptions Options { get; }

    public SourceStamp? ExpectedSource { get; }
}

internal sealed class ExtractionCoordinator
{
    public const int ThreadStackBytes = 256 * 1024;   // for the coordinator and for each reader thread

    private readonly ExtractionRunState _run;
    private readonly ValidatedRequest _request;
    private readonly ISourceFileFactory _sourceFiles;
    private readonly IOutputFiles _outputFiles;
    private readonly Action<Thread> _startThread;
    private readonly bool _verifyClusters;
    private readonly Stopwatch _clock = new Stopwatch();

    // What the outcome reports, filled in as the run proceeds so that a failed outcome carries what is known.
    private SourceStamp _sourceAtOpen;
    private SourceStamp _sourceAtEnd;
    private SourceReader? _reader;
    private OutputSet? _outputs;
    private SpanReader? _spans;
    private BlockParser? _parser;
    private ClusterSizeResolver? _resolver;
    private TrackJob[] _jobs = Array.Empty<TrackJob>();
    private int[] _jobOfOutput = Array.Empty<int>();
    private int _spanCount;
    private bool _verified = true;
    private long _clusterChecks;

    /// <param name="verifyClusters">
    /// true (always, in the plugin): where the first bytes of a cluster that holds a wanted block lie inside a span that
    /// was read anyway, they are examined, and each block's cue time must then equal the cluster's own Timestamp plus the
    /// block's relative timestamp. No read is ever issued for this: the reads are the same with the check and without it.
    /// false: for tests only, to show what the check catches.
    /// </param>
    public ExtractionCoordinator(ExtractionRunState run, ValidatedRequest request, ISourceFileFactory sourceFiles, IOutputFiles outputFiles, Action<Thread> startThread, bool verifyClusters = true)
    {
        _run = run;
        _request = request;
        _sourceFiles = sourceFiles;
        _outputFiles = outputFiles;
        _startThread = startThread;
        _verifyClusters = verifyClusters;
    }

    /// <summary>Body of the coordinator thread.</summary>
    public void ThreadMain()
    {
        try
        {
            Execute();
        }
        catch (Exception e)
        {
            // Execute guards every step itself. This is the frame of last resort.
            try
            {
                _run.Fail(FallbackReason.InternalError, e);
                _outputs?.CleanUp();
                _run.TryPublish(new ExtractionOutcome(_run, FallbackReason.InternalError, "unexpected failure in the coordinator", _sourceAtOpen, _sourceAtEnd, EmptyStats()));
            }
            catch (Exception)
            {
            }
        }
        finally
        {
            _run.ThreadExited();
        }
    }

    private void Execute()
    {
        FallbackReason reason = FallbackReason.None;
        string detail = string.Empty;
        bool stopped = false;
        _clock.Start();
        try
        {
            RunPipeline();
        }
        catch (ExtractionAbortException abort)
        {
            reason = abort.Reason == FallbackReason.None ? FallbackReason.InternalError : abort.Reason;
            detail = abort.Detail;
        }
        catch (RunStoppedException)
        {
            stopped = true;
        }
        catch (Exception e)
        {
            reason = FallbackReason.InternalError;
            detail = "unexpected " + ExceptionText.Describe(e);
        }

        // A reader thread may have failed the run (an unexpected exception there is InternalError). That is a failure of
        // the run even if this thread only noticed the stop flag, or noticed nothing at all.
        if (_run.TryGetFailure(out FallbackReason failedReason, out Exception? failedException, out string? failedDetail)
            && (stopped || reason == FallbackReason.None))
        {
            reason = failedReason;
            detail = failedDetail ?? ("unexpected " + ExceptionText.Describe(failedException));
            stopped = false;
        }

        _clock.Stop();
        bool succeeded = !stopped && reason == FallbackReason.None;

        if (succeeded)
        {
            ExtractionOutcome outcome;
            try
            {
                OutputSet outputs = _outputs!;
                TrackJob[] jobs = _jobs;
                int[] jobOfOutput = _jobOfOutput;
                ExtractedOutput[] described = outputs.Describe(i => jobs[jobOfOutput[i]].Frames);
                outcome = new ExtractionOutcome(_run, outputs, described, _verified, _sourceAtOpen, _sourceAtEnd, BuildStats())
                {
                    ClusterChecks = _clusterChecks,
                };
            }
            catch (Exception e)
            {
                outcome = null!;
                succeeded = false;
                reason = FallbackReason.InternalError;
                detail = "unexpected " + ExceptionText.Describe(e);
            }

            if (succeeded)
            {
                if (!_run.TryPublish(outcome))
                {
                    // The token callback was first. The run counts as cancelled; nothing of it may remain.
                    _outputs?.CleanUp();
                }

                return;
            }
        }

        // Failure or stop: readers must end, the temporary files must go, then at most one failed outcome.
        _run.StopThreads();
        _spans?.DropBuffers();
        int undeleted = _outputs?.CleanUp() ?? 0;
        if (stopped)
        {
            if (_run.OutcomeCompleted)
            {
                return;   // cancelled: the token callback has completed Outcome; no outcome object exists
            }

            // The token callback completes Outcome before it sets the stop flag (ExtractionRunState.OnTokenCancelled),
            // so a stop by the token never arrives here with Outcome open. Should it (the callback could not complete
            // Outcome), the run is still a cancelled one and must not be reported as a failure of the extractor.
            if (_run.CancelRequested && _run.CompleteAsCancelled())
            {
                return;
            }

            // Only the token callback and Fail set the stop flag, and Fail leaves a reason. Outcome must still complete.
            reason = FallbackReason.InternalError;
            detail = "the run was stopped without a reason";
        }

        if (undeleted > 0)
        {
            detail += " (" + undeleted.ToString(CultureInfo.InvariantCulture) + " temporary file(s) could not be deleted)";
        }

        _run.TryPublish(new ExtractionOutcome(_run, reason, detail, _sourceAtOpen, _sourceAtEnd, BuildStats()));
    }

    private static ExtractionAbortException Abort(FallbackReason reason, string detail)
    {
        return new ExtractionAbortException(reason, detail);
    }

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private ExtractionStats EmptyStats()
    {
        return new ExtractionStats(0, 0, 0, 0, 0, 0, 0, 0, _clock.Elapsed);
    }

    private ExtractionStats BuildStats()
    {
        try
        {
            long blocks = 0;
            int tracks = 0;
            foreach (TrackJob job in _jobs)
            {
                blocks += job.Frames;
                if (job.GatesPassed)
                {
                    tracks++;
                }
            }

            return new ExtractionStats(
                tracks,
                blocks,
                _spanCount,
                _parser?.ExtraReads ?? 0,
                _resolver?.HeaderReads ?? 0,
                _reader?.ReadCalls ?? 0,
                _reader?.BytesRead ?? 0,
                _outputs?.TotalBytes ?? 0,
                _clock.Elapsed);
        }
        catch (Exception)
        {
            return EmptyStats();
        }
    }

    // ------------------------------------------------------------------------------------------------------------

    private void RunPipeline()
    {
        ExtractionOptions options = _request.Options;
        _run.ThrowIfStopping();

        // ---- index phase: at most 17 MiB held; an index that needs more takes the heavy-phase slot early ----

        // Any exception from the source file factory is SourceOpenFailed.
        ISourceFile source;
        try
        {
            source = _sourceFiles.Open(_request.SourcePath) ?? throw new InvalidOperationException("the source seam returned no file");
        }
        catch (Exception e)
        {
            throw new ExtractionAbortException(FallbackReason.SourceOpenFailed, "cannot open the source: " + ExceptionText.Describe(e), e);
        }

        _run.SetSource(source);   // closed when the last thread of the run has exited
        _run.ThrowIfStopping();
        _sourceAtOpen = GetStamp(source);
        if (_sourceAtOpen.Length < 0)
        {
            throw Abort(FallbackReason.SourceReadFailed, "the source reports a negative length");
        }

        // Before any read: a source that was replaced or is being rewritten costs one open, not a full pass.
        if (_request.ExpectedSource is SourceStamp expected && expected != _sourceAtOpen)
        {
            throw Abort(
                FallbackReason.SourceStampMismatch,
                "opened " + Num(_sourceAtOpen.Length) + ":" + Num(_sourceAtOpen.LastWriteTimeUtcTicks) + ", expected " + Num(expected.Length) + ":" + Num(expected.LastWriteTimeUtcTicks));
        }

        var reader = new SourceReader(source, _sourceAtOpen.Length, _run);
        _reader = reader;

        TrackOutput[] requested = _request.Outputs;
        var index = new MatroskaIndex(reader, options, EnterHeavyPhase, _ => requested);
        try
        {
            index.Run();
        }
        finally
        {
            _jobs = index.Jobs;
            _jobOfOutput = index.JobOfOutput;
            _spanCount = index.SpanCount;
            _verified = index.Verified;
        }

        // ---- heavy phase: needs a slot, so that only a few runs hold large buffers at the same time ----

        _run.ThrowIfStopping();
        EnterHeavyPhase();

        Want[] wants = index.Wants;
        TrackJob[] jobs = index.Jobs;
        var table = new ClusterTable(wants);

        var outputs = new OutputSet(_outputFiles, requested, options.TempSuffix, _run);
        _outputs = outputs;
        outputs.CreateAll();

        // The index's header buffer is not dropped, it becomes the parser's scratch buffer: a dropped array would stay in
        // memory beside the pipeline's buffers until the garbage collector ran. And the read-ahead window gets what the
        // run's lists leave of the budget they share with it.
        byte[] headerBuffer = index.TakeHeaderBuffer();
        long lookahead = SpanBudget(options.LookaheadBytes, wants.Length, table.Count, headerBuffer.Length);
        var parser = new BlockParser(reader, headerBuffer);
        var decoder = new PayloadDecoder();
        var resolver = new ClusterSizeResolver(reader, parser, decoder, index.SegmentStart, index.SegmentSizeKnown);
        long segmentEnd = index.SegmentEnd;
        _parser = parser;
        _resolver = resolver;

        bool verifyClusters = _verifyClusters;
        if (index.SpanCount > 0)
        {
            var spans = new SpanReader(_run, reader, wants, options, lookahead);
            _spans = spans;
            StartReaders(spans, Math.Min(Math.Clamp(options.MaxParallelReads, 1, 64), index.SpanCount));

            // Spans in order; within a span, wants in offset order.
            Span<byte> header = stackalloc byte[SrtWriter.MaxHeaderBytes];
            for (int s = 0; s < index.SpanCount; s++)
            {
                PlannedSpan span = spans.WaitFor(s, out byte[] buffer, out int length);
                parser.SetSpan(buffer, span.Start, length);
                if (verifyClusters)
                {
                    _clusterChecks += ExamineClusterHeaders(table, buffer.AsSpan(0, length), span.Start, index.SegmentStart);
                }

                for (int w = span.FirstWant; w < span.EndWant; w++)
                {
                    _run.ThrowIfStopping();
                    ProcessWant(in wants[w], jobs, table, parser, decoder, resolver, outputs, options, header, segmentEnd, verifyClusters, index.SegmentStart);
                }

                parser.ClearSpan();
                spans.Release(s);
            }

            spans.DropBuffers();
        }

        parser.DropScratch();
        decoder.DropBuffers();

        // Per track in job order: as many blocks as the index names, and the byte total of the statistics tag if there is
        // one. Muxers differ in whether that total counts the bytes before or after decompression; either is accepted.
        foreach (TrackJob job in jobs)
        {
            if (job.Frames != job.WantFrames)
            {
                throw Abort(FallbackReason.BlockCountMismatch, "stream " + Num(job.Track.Index) + ": got " + Num(job.Frames) + " blocks, expected " + Num(job.WantFrames));
            }

            if (job.WantBytes >= 0 && job.DecodedBytes != job.WantBytes && job.RawBytes != job.WantBytes)
            {
                throw Abort(FallbackReason.ByteCountMismatch, "stream " + Num(job.Track.Index) + ": got " + Num(job.DecodedBytes) + " bytes, the file says " + Num(job.WantBytes));
            }
        }

        // Unreachable once the earlier checks hold; kept as an assertion.
        if (options.RejectEmptyOutputs)
        {
            for (int i = 0; i < outputs.Count; i++)
            {
                if (outputs.BytesOf(i) == 0)
                {
                    throw Abort(FallbackReason.EmptyOutput, "output " + Num(i) + " would be empty");
                }
            }
        }

        // Flush, sync, close; then the stamp after the last read.
        outputs.FinishAll(options.SyncOutputs);
        _run.ThrowIfStopping();
        _sourceAtEnd = GetStamp(source);
    }

    private void EnterHeavyPhase()
    {
        _run.EnterHeavyPhase(_request.Options.HeavyPhaseWaitLimit);
    }

    private static SourceStamp GetStamp(ISourceFile source)
    {
        try
        {
            return source.GetStamp();
        }
        catch (Exception e)
        {
            throw new ExtractionAbortException(FallbackReason.SourceReadFailed, "cannot read the source's length and time: " + ExceptionText.Describe(e), e);
        }
    }

    // If a thread cannot be started, the run stops the threads already started and ends with InternalError.
    private void StartReaders(SpanReader spans, int count)
    {
        for (int i = 0; i < count; i++)
        {
            _run.ThrowIfStopping();
            _run.ThreadStarting();
            try
            {
                var thread = new Thread(spans.ReaderThreadMain, ThreadStackBytes) { IsBackground = true, Name = "FastSub read" };
                _startThread(thread);
            }
            catch (Exception e)
            {
                _run.ThreadExited();
                throw new ExtractionAbortException(FallbackReason.InternalError, "a reader thread could not be started: " + ExceptionText.Describe(e), e);
            }
        }
    }

    /// <summary>What the wants, the cluster table and the spans in flight may hold together: 64 MiB.</summary>
    public const long ListsAndSpansBytes = 64L << 20;

    /// <summary>
    /// The byte budget of the read-ahead window for one run. The configured budget (48 MiB by default) stands for every
    /// file whose lists are of ordinary size (up to about 300,000 wanted blocks). A run whose wants and cluster table
    /// are larger, or which carries a header buffer above the 16 MiB a scratch buffer may have anyway, reads less far
    /// ahead, down to one span of the largest class. The reads issued are the same; only how many are in flight at once
    /// changes. This keeps the memory of a run bounded for crafted files too.
    /// </summary>
    internal static long SpanBudget(long configured, int wants, int clusters, int headerBufferBytes)
    {
        long lists = ((long)wants * WantBytes) + ((long)clusters * ClusterTable.BytesPerCluster);
        long headerAboveScratch = Math.Max(0, (long)headerBufferBytes - BlockParser.MaxBlockElementBytes);
        long room = ListsAndSpansBytes - lists - headerAboveScratch;
        return Math.Max(1, Math.Min(configured, Math.Max(room, SpanBufferPool.LargestClass)));
    }

    /// <summary>Size of one <see cref="Want"/>.</summary>
    internal const int WantBytes = 32;

    /// <summary>
    /// The free cluster check: every cluster of the table whose first <see cref="ClusterHeader.ProbeBytes"/> bytes lie
    /// inside the span that was just read has them examined, once. Free because it issues no read. Returns the number of
    /// clusters examined. Coordinator thread only.
    /// </summary>
    /// <param name="table">The run's clusters.</param>
    /// <param name="data">What the span's read returned.</param>
    /// <param name="spanStart">File offset of the first byte of <paramref name="data"/>.</param>
    /// <param name="segmentStart">File offset of the Segment's data: the base of the cluster positions.</param>
    internal static int ExamineClusterHeaders(ClusterTable table, ReadOnlySpan<byte> data, long spanStart, long segmentStart)
    {
        if (data.Length < ClusterHeader.ProbeBytes)
        {
            return 0;
        }

        // Positions and offsets were validated against the file's length when the wants were built: no overflow.
        long lastStart = spanStart + data.Length - ClusterHeader.ProbeBytes;
        int examined = 0;
        for (int c = table.LowerBound(spanStart - segmentStart); c < table.Count; c++)
        {
            long offset = segmentStart + table.GetPosition(c);
            if (offset > lastStart)
            {
                break;
            }

            if (table.GetCheck(c) != ClusterCheck.None || table.GetSizeLength(c) != 0)
            {
                continue;   // examined with an earlier span (spans may overlap), or its blocks are being processed already
            }

            ClusterCheck result = ClusterHeader.Parse(data.Slice((int)(offset - spanStart), ClusterHeader.ProbeBytes), out int sizeLength, out long size, out long timestamp);
            table.SetHeader(c, result, sizeLength, size, timestamp);
            examined++;
        }

        return examined;
    }

    // Finds the block of one want, checks it against its cluster, the Segment and the track's earlier blocks, and writes
    // it to every output of its track. A failed check ends the whole run.
    private static void ProcessWant(
        in Want want,
        TrackJob[] jobs,
        ClusterTable table,
        BlockParser parser,
        PayloadDecoder decoder,
        ClusterSizeResolver resolver,
        OutputSet outputs,
        ExtractionOptions options,
        Span<byte> header,
        long segmentEnd,
        bool verifyClusters,
        long segmentStart)
    {
        TrackJob job = jobs[want.Job];
        TrackInfo track = job.Track;

        // The length of the cluster's size field is worked out once, for the first block processed in the cluster.
        int cluster = table.Find(want.Cluster);
        int sizeLength = table.GetSizeLength(cluster);
        bool firstOfCluster = sizeLength == 0;

        // None unless the cluster's first bytes lay inside a span that was read anyway (and always None without the check).
        ClusterCheck clusterState = verifyClusters ? table.GetCheck(cluster) : ClusterCheck.None;
        bool headerKnown = clusterState == ClusterCheck.Ok || clusterState == ClusterCheck.BlockFirst || clusterState == ClusterCheck.TimestampNotFirst;
        bool haveBlock = false;
        ParsedBlock block = default;
        ArraySegment<byte> payload = default;
        if (firstOfCluster)
        {
            // The resolver below reads a cluster's header only when it cannot tell the length of the size field from the
            // block. Where the header's bytes lay inside a span that was read anyway, they have been examined
            // (ExamineClusterHeaders), and what the index calls a cluster must then be one that ffmpeg would read the same
            // blocks from.
            if (clusterState == ClusterCheck.NotACluster)
            {
                throw Abort(FallbackReason.CueNotAtCluster, "the index does not point at a cluster (offset " + Num(segmentStart + want.Cluster) + ")");
            }

            if (clusterState == ClusterCheck.BlockFirst)
            {
                throw Abort(
                    FallbackReason.ClusterTimestampMismatch,
                    "the cluster at offset " + Num(segmentStart + want.Cluster) + " begins with a block, not with its Timestamp: ffmpeg gives its first blocks a different time");
            }

            if (headerKnown)
            {
                // As ClusterSizeResolver and MatroskaIndex.Open do for the headers they read: ffmpeg rejects a Cluster of
                // unknown size inside a Segment of known size and resynchronises.
                if (table.HeaderSaysUnknownSize(cluster) && segmentEnd != long.MaxValue)
                {
                    throw Abort(FallbackReason.MalformedEbml, "a Cluster of unknown size inside a Segment of known size");
                }

                // What the header says about the cluster's length must fit the file around it: ffmpeg takes whatever
                // lies inside that length for the cluster's content and nothing else. A cluster that claims to reach
                // past the Segment, or into another cluster the index names, is damaged in a way that makes ffmpeg
                // lose blocks which the index still points at.
                long clusterEnd = table.GetEnd(cluster, segmentStart);
                if (clusterEnd != long.MaxValue && clusterEnd > segmentEnd)
                {
                    throw Abort(FallbackReason.MalformedEbml, "the cluster at offset " + Num(segmentStart + want.Cluster) + " says it reaches past the end of the Segment");
                }

                // Neighbours in the table are neighbours by position.
                if (cluster + 1 < table.Count && clusterEnd != long.MaxValue && clusterEnd > segmentStart + table.GetPosition(cluster + 1))
                {
                    throw Abort(
                        FallbackReason.MalformedEbml,
                        "the cluster at offset " + Num(segmentStart + want.Cluster) + " says it reaches into the cluster at offset " + Num(segmentStart + table.GetPosition(cluster + 1)));
                }
            }

            if (cluster > 0 && table.HeaderKnown(cluster - 1) && table.GetEnd(cluster - 1, segmentStart) != long.MaxValue
                && table.GetEnd(cluster - 1, segmentStart) > segmentStart + want.Cluster)
            {
                throw Abort(
                    FallbackReason.MalformedEbml,
                    "the cluster at offset " + Num(segmentStart + table.GetPosition(cluster - 1)) + " says it reaches into the cluster at offset " + Num(segmentStart + want.Cluster));
            }

            sizeLength = resolver.Resolve(in want, job, out haveBlock, out block, out payload);
            if (sizeLength < 1 || sizeLength > 8)
            {
                throw Abort(FallbackReason.CueNotAtCluster, "the cluster header of stream " + Num(track.Index) + " cannot be used");
            }

            // The block must be where the cluster's own header puts it, not merely where something that
            // looks like a block of this track was found.
            if (headerKnown && sizeLength != table.GetHeaderSizeLength(cluster))
            {
                throw Abort(
                    FallbackReason.CueNotAtCluster,
                    "the cluster at offset " + Num(segmentStart + want.Cluster) + " has a size field of " + Num(table.GetHeaderSizeLength(cluster)) + " bytes, but the block of stream " + Num(track.Index) + " was found as if it had " + Num(sizeLength));
            }

            table.SetSizeLength(cluster, sizeLength);
        }

        // Unless the resolver has left the block in its buffers, it is parsed and decoded here.
        long position = want.Off + sizeLength - 1;
        if (!haveBlock)
        {
            BlockParseResult parsed = parser.TryParse(position, track.Number, strict: false, out block);
            if (parsed == BlockParseResult.Laced)
            {
                throw Abort(FallbackReason.LacedBlock, "a laced block in stream " + Num(track.Index) + " at " + Num(want.Time) + " ms");
            }

            if (parsed != BlockParseResult.Found)
            {
                throw Abort(FallbackReason.BlockNotFound, "no block of stream " + Num(track.Index) + " where the index says (" + Num(want.Time) + " ms)");
            }

            DecodeResult decodedResult = decoder.Decode(track, block.Payload, intoSide: false, out payload);
            if (decodedResult == DecodeResult.TooLarge)
            {
                throw Abort(FallbackReason.DecompressedTooLarge, "a block of stream " + Num(track.Index) + " decodes to more than 10,000,000 bytes");
            }

            if (decodedResult != DecodeResult.Ok)
            {
                throw Abort(FallbackReason.DecompressionFailed, "a block of stream " + Num(track.Index) + " at " + Num(want.Time) + " ms cannot be decompressed");
            }
        }

        // ffmpeg reads nothing behind the end of a Segment of known size.
        if (block.ElementEnd > segmentEnd)
        {
            throw Abort(FallbackReason.MalformedEbml, "a block of stream " + Num(track.Index) + " at " + Num(want.Time) + " ms reaches past the end of the Segment");
        }

        // Nor does it take for a cluster's content what lies behind the length the cluster's header states (a size field
        // that understates the cluster makes ffmpeg lose the blocks behind it). Checked where the header is known.
        if (headerKnown && block.ElementEnd > table.GetEnd(cluster, segmentStart))
        {
            throw Abort(FallbackReason.MalformedEbml, "a block of stream " + Num(track.Index) + " at " + Num(want.Time) + " ms reaches past the end its cluster's header states");
        }

        // ffmpeg drops a text cue with an empty payload and renumbers.
        if (payload.Count == 0)
        {
            throw Abort(FallbackReason.EmptyBlock, "an empty block in stream " + Num(track.Index) + " at " + Num(want.Time) + " ms");
        }

        // ffmpeg reads the file front to back and meets each block once.
        if (position < job.PreviousElementEnd)
        {
            throw Abort(FallbackReason.BlockOverlap, "a block of stream " + Num(track.Index) + " at " + Num(want.Time) + " ms starts inside the previous one");
        }

        job.PreviousElementEnd = block.ElementEnd;

        if (want.Time < job.LastTime)
        {
            throw Abort(FallbackReason.TimestampsNotMonotonic, "timestamps of stream " + Num(track.Index) + " go backwards at " + Num(want.Time) + " ms");
        }

        job.LastTime = want.Time;

        // What is written below is the cue's time. ffmpeg writes the cluster's Timestamp plus the block's relative
        // timestamp. The two are the same time only if the cue's time minus the block's relative timestamp is the
        // cluster's Timestamp.
        //   - Where the cluster's Timestamp is known (its header lay inside a span that was read anyway), that is checked
        //     for every block.
        //   - Otherwise the difference must at least be the same for every block of one cluster. That says nothing about
        //     a block that is alone in its cluster, and nothing about a cluster whose Timestamp element itself is
        //     damaged. Closing that gap would take one more read for nearly every cluster, so it is accepted: on a file
        //     damaged after muxing the times can differ from ffmpeg's.
        long clusterTimestamp = want.Time - block.RelativeTimestamp;
        if (clusterState == ClusterCheck.Ok)
        {
            if (table.GetTimestamp(cluster) != clusterTimestamp)
            {
                throw Abort(
                    FallbackReason.ClusterTimestampMismatch,
                    "the index gives a block of stream " + Num(track.Index) + " the time " + Num(want.Time) + " ms, its cluster and the block itself give " + Num(table.GetTimestamp(cluster) + block.RelativeTimestamp) + " ms");
            }
        }
        else if (firstOfCluster)
        {
            table.SetTimestamp(cluster, clusterTimestamp);
        }
        else if (table.GetTimestamp(cluster) != clusterTimestamp)
        {
            throw Abort(FallbackReason.ClusterTimestampMismatch, "cue times and block timestamps of one cluster disagree (stream " + Num(track.Index) + ", " + Num(want.Time) + " ms)");
        }

        job.RawBytes += block.Payload.Count;
        job.DecodedBytes += payload.Count;
        job.Frames++;

        // With a byte tag, the final check of the byte total can no longer pass once both totals exceed it.
        if (job.WantBytes >= 0 && job.RawBytes > job.WantBytes && job.DecodedBytes > job.WantBytes)
        {
            throw Abort(FallbackReason.ByteCountMismatch, "stream " + Num(track.Index) + " holds more bytes than the " + Num(job.WantBytes) + " its statistics tag states");
        }

        // When the first packets of a stream carry no duration and a later one does, the demuxing layer of ffmpeg 8.1.3
        // fills the earlier ones in from it while they are still in its probe buffer (and may renumber their timestamps):
        // a first text cue stored with BlockDuration 0 comes out with the second cue's duration. So the first block of a
        // track that has a positive duration must be the track's first block. Tracks where no block has one (PGS in
        // SimpleBlocks) and tracks where every block has one (what mkvmerge writes) are not affected.
        if (block.Duration > 0)
        {
            if (!job.SawPositiveDuration && job.Frames > 1)
            {
                throw Abort(
                    FallbackReason.MissingBlockDuration,
                    "stream " + Num(track.Index) + ": blocks without a duration precede the first block that has one (at " + Num(want.Time) + " ms); ffmpeg would fill them in");
            }

            job.SawPositiveDuration = true;
        }

        // The size limits, first with what is certain before the block is looked into (every output receives at least the
        // payload), then again below with the exact amount, before anything is written.
        CheckOutputLimits(job, outputs, options, payload.Count);

        ReadOnlySpan<byte> data = payload;
        if (job.Kind == SubtitleKind.Sup)
        {
            // Validated as a whole first, so that nothing of a malformed block is written.
            SupCheck check = SupWriter.Measure(data, out long outputBytes);
            if (check == SupCheck.TruncatedSegment)
            {
                throw Abort(FallbackReason.TruncatedPgsSegment, "a truncated PGS segment in stream " + Num(track.Index) + " at " + Num(want.Time) + " ms");
            }

            if (check == SupCheck.TrailingBytes)
            {
                throw Abort(FallbackReason.PgsTrailingBytes, "bytes after the last PGS segment of a block in stream " + Num(track.Index) + " at " + Num(want.Time) + " ms");
            }

            CheckOutputLimits(job, outputs, options, outputBytes);
            Span<byte> pg = header.Slice(0, SupWriter.HeaderBytes);
            SupWriter.FormatHeader(want.Time, pg);
            ReadOnlySpan<byte> rest = data;
            while (SupWriter.NextSegment(ref rest, out ReadOnlySpan<byte> segment))
            {
                foreach (int output in job.OutputIndices)
                {
                    outputs.Write(output, pg);
                    outputs.Write(output, segment);
                }
            }
        }
        else
        {
            if (block.Duration < 0)
            {
                throw Abort(FallbackReason.MissingBlockDuration, "a text block without a duration in stream " + Num(track.Index) + " at " + Num(want.Time) + " ms");
            }

            if (block.Duration > MatroskaIndex.MaxTimestamp)
            {
                throw Abort(FallbackReason.TimestampOutOfRange, "a block duration of " + Num(block.Duration) + " ms in stream " + Num(track.Index));   // keeps the sum below from overflowing
            }

            int headerLength = SrtWriter.FormatHeader(job.Frames, want.Time, want.Time + block.Duration, header);
            CheckOutputLimits(job, outputs, options, (long)headerLength + data.Length + 2);
            ReadOnlySpan<byte> head = header.Slice(0, headerLength);
            ReadOnlySpan<byte> tail = "\n\n"u8;
            foreach (int output in job.OutputIndices)
            {
                outputs.Write(output, head);
                outputs.Write(output, data);
                outputs.Write(output, tail);
            }
        }
    }

    // Tested before each write, so that never more than the limits allow is written.
    private static void CheckOutputLimits(TrackJob job, OutputSet outputs, ExtractionOptions options, long add)
    {
        foreach (int output in job.OutputIndices)
        {
            if (add > options.MaxOutputBytes - outputs.BytesOf(output))
            {
                throw Abort(FallbackReason.OutputTooLarge, "output " + Num(output) + " would exceed " + Num(options.MaxOutputBytes) + " bytes");
            }
        }

        if (add > (options.MaxTotalOutputBytes - outputs.TotalBytes) / job.OutputIndices.Count)
        {
            throw Abort(FallbackReason.OutputTooLarge, "the request would write more than " + Num(options.MaxTotalOutputBytes) + " bytes");
        }
    }
}
