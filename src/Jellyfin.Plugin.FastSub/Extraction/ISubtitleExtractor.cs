// =====================================================================================================================
// The interface between the two parts of the plugin: the extractor (Extraction/), which reads Matroska files and knows
// nothing about the server, and the shell (Shell/), which decides for Jellyfin what to extract and where it goes.
//
// This file and FallbackReason.cs are the whole interface. Nothing else crosses. The doc comments state what each side
// guarantees to the other.
//
// No type in this file may refer to a Jellyfin, MediaBrowser or Emby type: the folder Extraction/ can be compiled and
// tested with no reference to any server assembly.
// =====================================================================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.FastSub.Extraction;

/// <summary>Extracts subtitle tracks from one Matroska file into temporary files and, on request, renames them into place.</summary>
/// <remarks>
/// <para>
/// What the shell may assume: the temporary files of a successful outcome are byte-identical to what
/// <c>ffmpeg -nostdin -y -i file:SOURCE {-map 0:TrackIndex -an -vn -c:s copy -flush_packets 1 OUT}...</c> writes, for
/// a file that is as its muxer wrote it. A file that fails any check of the extractor yields a failed outcome (a
/// fallback to ffmpeg).
/// </para>
/// <para>
/// What the shell must do itself: create the cache directory, decide which streams to request, pass
/// <see cref="ExtractionRequest.ExpectedSource"/>, compare the source's identity again after the run (the extractor
/// only reports stamps), call <see cref="IExtractionOutcome.Commit"/>, write the <c>.meta</c> sidecars, dispose the
/// outcome, release what it tied to the run when <see cref="ExtractionRun.Quiesced"/> completes, log, and cache
/// decisions.
/// </para>
/// </remarks>
internal interface ISubtitleExtractor
{
    /// <summary>
    /// Starts one all-or-nothing extraction and returns at once. Never throws, whatever the arguments.
    /// The work happens on threads the extractor owns. <see cref="ExtractionRun"/> describes the two tasks of the run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Concurrency: may be called concurrently for different requests. The CALLER guarantees that no two runs that
    /// have not yet quiesced share an <see cref="TrackOutput.OutputPath"/> (the shell's <c>FolderGate</c> does that).
    /// </para>
    /// <para>
    /// Invalid request: the returned run's <see cref="ExtractionRun.Outcome"/> is already complete with
    /// <see cref="FallbackReason.InvalidRequest"/>, and no thread was started. A null request, a null output list and
    /// null options count as invalid.
    /// </para>
    /// <para>
    /// Token already cancelled: no thread is started and both tasks are complete when the method returns.
    /// </para>
    /// <para>
    /// Threads: one coordinator thread per run and up to <see cref="ExtractionOptions.MaxParallelReads"/> reader
    /// threads in the heavy phase, all created by the extractor (background, 256 KiB stack, started with
    /// <c>UnsafeStart</c>, so the caller's <c>ExecutionContext</c> is not copied). No thread-pool thread is ever
    /// blocked on file I/O and no asynchronous file handle is used. No exception leaves a thread the extractor
    /// created: one that reaches a thread's outermost frame ends the run with <see cref="FallbackReason.InternalError"/>.
    /// </para>
    /// <para>
    /// Token callback: registered inside this method, before it returns. The run never touches the token again
    /// after <see cref="ExtractionRun.Outcome"/> has completed; the caller may then dispose its token source.
    /// </para>
    /// <para>
    /// Heavy phase: if the extractor was constructed with a semaphore, the run waits for it on its own thread,
    /// for at most <see cref="ExtractionOptions.HeavyPhaseWaitLimit"/> and no longer than the token allows, before the
    /// first of: reading a header element larger than 8 MiB, keeping more than 262,144 wanted blocks, creating a
    /// temporary file. It fails with <see cref="FallbackReason.Busy"/> if it does not get the slot. The slot is
    /// released exactly once, at the moment the run quiesces.
    /// </para>
    /// </remarks>
    ExtractionRun Start(ExtractionRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Outcome:  completes with an outcome object, or ends Canceled no later than 2 seconds after the token is cancelled,
///           whatever any thread of the run is doing at that moment. Never faults.
/// Quiesced: completes (never faults, never cancels) when nothing of the run is left: every thread it started has
///           exited, the source handle is closed, the heavy-phase slot is released, and no temporary file is still
///           owned by the run. Where an outcome object was handed out, that means: after it has been disposed.
/// </summary>
/// <remarks>
/// <para>
/// <c>Outcome</c> completes exactly once. With an outcome object, when the coordinator has finished; for a failed
/// outcome the temporary files are already closed and deleted. As Canceled, when the token is cancelled first; no
/// outcome object exists then, temporary files may still exist and may still be open, and no <c>OutputPath</c> is
/// touched, now or later. A coordinator that finishes successfully but loses the race to publish treats the run as
/// cancelled and cleans up.
/// </para>
/// <para>
/// After cancellation the run stops by itself: a thread inside a system call sees the stop flag when the call
/// returns. An abandoned run keeps that thread, its buffers, its open temporary files and its heavy-phase slot until
/// then. <c>Quiesced</c> completes only when all of that is gone; after it the run touches nothing, on disk or in
/// memory.
/// </para>
/// <para>
/// Both tasks come from completion sources created with <c>TaskCreationOptions.RunContinuationsAsynchronously</c>:
/// a continuation never runs on the thread that completed the task, nor inline in the token callback.
/// </para>
/// <para>
/// A timeout is the caller's business: it cancels a linked token and tells its own deadline apart from its
/// caller's cancellation.
/// </para>
/// </remarks>
internal readonly record struct ExtractionRun(Task<IExtractionOutcome> Outcome, Task Quiesced);

/// <summary>What ffmpeg's muxer would have produced with -c:s copy: SubRip text or a PGS .sup stream.</summary>
internal enum SubtitleKind
{
    Srt = 1,   // Matroska CodecID S_TEXT/UTF8  -> SubRip file
    Sup = 2,   // Matroska CodecID S_HDMV/PGS   -> PGS .sup file
}

/// <summary>One output. TrackIndex is the ffmpeg stream index (-map 0:N): the zero-based ordinal of the TrackEntry in the Tracks element.</summary>
/// <remarks>
/// For every output the only paths the extractor ever touches are <c>OutputPath + TempSuffix</c> (create, write,
/// delete, rename away) and, inside <see cref="IExtractionOutcome.Commit"/>, <c>OutputPath</c> (as a rename
/// destination). It does not create directories and never reads an output path.
/// </remarks>
internal readonly record struct TrackOutput(int TrackIndex, SubtitleKind Kind, string OutputPath);

/// <summary>One all-or-nothing extraction: one source file, one or more outputs, and the options of the run.</summary>
/// <remarks>
/// The constructor stores its arguments as given. It does not validate and does not throw: validation belongs to
/// <see cref="ISubtitleExtractor.Start"/>, which answers an invalid request with
/// <see cref="FallbackReason.InvalidRequest"/> (null or empty paths, no outputs or more than 1024, duplicate
/// OutputPath, negative TrackIndex).
/// </remarks>
internal sealed class ExtractionRequest
{
    public ExtractionRequest(string sourcePath, IReadOnlyList<TrackOutput> outputs, ExtractionOptions options)
    {
        SourcePath = sourcePath;
        Outputs = outputs;
        Options = options;
    }

    /// <summary>The media file. Opened read-only, never modified.</summary>
    public string SourcePath { get; }

    /// <summary>1 to 1024 entries. OutputPath values are unique (ordinal). The same TrackIndex may appear more than once.</summary>
    public IReadOnlyList<TrackOutput> Outputs { get; }

    public ExtractionOptions Options { get; }

    /// <summary>
    /// If set, the stamp read from the opened handle must equal it; otherwise the run fails with SourceStampMismatch
    /// before any other read. The shell passes what IFileSystem.GetFileInfo reported for the path.
    /// </summary>
    public SourceStamp? ExpectedSource { get; init; }
}

/// <summary>Options of one run. Immutable once constructed; <see cref="Default"/> is shared and safe to share.</summary>
internal sealed class ExtractionOptions
{
    public static ExtractionOptions Default { get; } = new ExtractionOptions();

    /// <summary>false: a track without statistics tags makes the whole request fall back. true: it is extracted unverified.</summary>
    public bool AllowUnverified { get; init; }

    /// <summary>Upper bound on concurrent positional reads. The extractor clamps it to 1..64.</summary>
    public int MaxParallelReads { get; init; } = 16;

    /// <summary>
    /// true: an output of zero bytes fails the request with EmptyOutput. The plugin always passes true: Jellyfin treats
    /// an empty cache file as missing.
    /// </summary>
    public bool RejectEmptyOutputs { get; init; } = true;

    /// <summary>
    /// true: every temporary file is flushed to disk (fsync) before it is closed. The plugin always passes true: a file
    /// that a power cut left incomplete would otherwise be served as if it were complete.
    /// </summary>
    public bool SyncOutputs { get; init; } = true;

    /// <summary>Appended to OutputPath to form the temporary file name. The plugin always sets its own (ShellLimits.TempSuffix).</summary>
    public string TempSuffix { get; init; } = ".fastsub-tmp";

    /// <summary>Longest wait for a heavy-phase slot. Longer: the run fails with Busy.</summary>
    public TimeSpan HeavyPhaseWaitLimit { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Limits on what one request may write. Exceeding either fails the request with OutputTooLarge.</summary>
    public long MaxOutputBytes { get; init; } = 1L << 30;        // per output
    public long MaxTotalOutputBytes { get; init; } = 4L << 30;   // all outputs of the request

    // Tuning. The first three shape the reads (Pipeline/SpanPlanner.cs), the last two limit how far the reader threads
    // run ahead of the coordinator, in spans and in bytes (Pipeline/SpanReader.cs).
    public int WindowBytes { get; init; } = 96 * 1024;
    public int GapBytes { get; init; } = 384 * 1024;
    public int MaxSpanBytes { get; init; } = 4 * 1024 * 1024;
    public int LookaheadSpans { get; init; } = 48;
    public long LookaheadBytes { get; init; } = 48L * 1024 * 1024;
}

/// <summary>Length and modification time of the opened source, read from the handle (fstat).</summary>
internal readonly record struct SourceStamp(long Length, long LastWriteTimeUtcTicks);

/// <summary>One finished output of a successful run: where it will go, where it is now, and what it holds.</summary>
internal readonly record struct ExtractedOutput(int TrackIndex, SubtitleKind Kind, string OutputPath, string TempPath, long Bytes, long Blocks);

/// <summary>Counters of one run, for logs and tests.</summary>
internal sealed record ExtractionStats(
    int Tracks,               // distinct tracks extracted
    long Blocks,              // subtitle blocks read, all tracks
    int Spans,                // planned span reads
    int ExtraReads,           // reads outside a span (blocks larger than the window)
    int ClusterHeaderReads,   // clusters whose size-field length had to be read from the header
    long ReadCalls,           // ISourceFile.Read calls
    long BytesRead,
    long BytesWritten,
    TimeSpan Elapsed);

/// <summary>
/// The result of one extraction. Owns the temporary files until Commit() or Dispose().
/// The caller MUST dispose it; the run does not quiesce before that.
/// </summary>
/// <remarks>
/// <para>Not thread-safe. One caller uses it, then disposes it.</para>
/// <para>State of the disk at each moment:</para>
/// <list type="bullet">
/// <item><description>
/// Success, when <see cref="ExtractionRun.Outcome"/> completes: every temporary file is complete, flushed to disk
/// (<see cref="ExtractionOptions.SyncOutputs"/>) and closed; its length equals <c>Outputs[i].Bytes</c>; with
/// <see cref="ExtractionOptions.RejectEmptyOutputs"/> every length is greater than 0; block and byte counts matched the
/// statistics tags (or <see cref="Verified"/> is false). No <c>OutputPath</c> has been touched.
/// </description></item>
/// <item><description>
/// <see cref="Commit"/> returned: every <c>OutputPath</c> holds the new content, no temporary file remains, renames
/// were done in request order.
/// </description></item>
/// <item><description>
/// <see cref="Commit"/> threw: outputs before the failing one hold the new content; the failing one and all later
/// ones are unchanged and their temporary files still exist until <c>Dispose()</c>.
/// </description></item>
/// <item><description>
/// <c>Dispose()</c> after success without <see cref="Commit"/>: all temporary files deleted, no <c>OutputPath</c>
/// touched.
/// </description></item>
/// <item><description>
/// Failure (<see cref="Succeeded"/> is false), when <see cref="ExtractionRun.Outcome"/> completes: all temporary files
/// this run created have been closed and deleted; no <c>OutputPath</c> touched; <see cref="Outputs"/> is empty. A
/// delete that fails is retried once and then ignored; <see cref="Detail"/> says so.
/// </description></item>
/// <item><description>
/// The source file is opened read-only, sharing read, write and delete with other openers; it is never written,
/// renamed or deleted.
/// </description></item>
/// </list>
/// </remarks>
internal interface IExtractionOutcome : IDisposable
{
    bool Succeeded { get; }

    /// <summary>None if and only if Succeeded.</summary>
    FallbackReason Reason { get; }

    /// <summary>
    /// One line for logs only. Never parsed. The extractor writes bytes taken from the file (a CodecID, a tag value)
    /// as hexadecimal; the shell still passes the whole string through its sanitiser before logging.
    /// </summary>
    string Detail { get; }

    /// <summary>false when at least one track was extracted without statistics tags (only possible with AllowUnverified).</summary>
    bool Verified { get; }

    /// <summary>Stamp taken right after the source was opened. default if the source was never opened.</summary>
    SourceStamp SourceAtOpen { get; }

    /// <summary>Stamp taken from the same handle after the last read.</summary>
    SourceStamp SourceAtEnd { get; }

    ExtractionStats Stats { get; }

    /// <summary>Same order as the request. Empty unless Succeeded.</summary>
    IReadOnlyList<ExtractedOutput> Outputs { get; }

    /// <summary>
    /// Renames every temporary file onto its OutputPath, replacing an existing file, in request order.
    /// Call at most once, only when Succeeded. Throws IOException or UnauthorizedAccessException from the first
    /// rename that fails; files renamed before it stay renamed. InvalidOperationException if not Succeeded or already called.
    /// </summary>
    void Commit();

    // Dispose(): deletes every temporary file that has not been renamed. Never throws. Idempotent.
}

// ---- seams: every read and every output-file operation of the extractor goes through these ----

/// <summary>Seam for opening the source. Production: RandomAccessSourceFile. Tests: fault injection and I/O counting.</summary>
internal interface ISourceFileFactory
{
    /// <summary>Opens the file for shared, read-only, random access. Throws on failure.</summary>
    /// <remarks>
    /// No exception thrown here escapes the run, whatever its type. <see cref="FallbackReason.SourceOpenFailed"/> is
    /// defined as any exception from this call.
    /// </remarks>
    ISourceFile Open(string path);
}

/// <summary>Seam for every read of the source. Disposed by the run when the last thread that uses it has returned.</summary>
/// <remarks>
/// No exception from <see cref="Read"/> or <see cref="GetStamp"/> escapes the run, whatever its type (the production
/// read throws ArgumentOutOfRangeException, not IOException, for a negative offset).
/// <see cref="FallbackReason.SourceReadFailed"/> is defined as any exception from these two calls.
/// </remarks>
internal interface ISourceFile : IDisposable
{
    /// <summary>Current length and modification time of the open file (from the handle, not the path).</summary>
    SourceStamp GetStamp();

    /// <summary>
    /// Positional read. Thread-safe. fileOffset must be >= 0; the extractor never passes anything else.
    /// Returns the number of bytes read, which may be less than requested; a read at or past the end returns 0.
    /// The extractor's ReadFully helper loops until the buffer is full or 0 is returned.
    /// </summary>
    int Read(Span<byte> buffer, long fileOffset);
}

/// <summary>Seam for every output-file operation. Production: PhysicalOutputFiles. Tests: fault injection.</summary>
/// <remarks>
/// <para>
/// The extractor calls these only for <c>OutputPath + TempSuffix</c> and, as the destination of
/// <see cref="Move"/> inside <see cref="IExtractionOutcome.Commit"/>, for <c>OutputPath</c>.
/// </para>
/// <para>
/// No exception from <see cref="Create"/>, from a stream it returned, from <see cref="FlushToDisk"/> or from
/// <see cref="Delete"/> escapes the run, whatever its type. A failed <see cref="Create"/> is
/// <see cref="FallbackReason.OutputCreateFailed"/>; a failed write, flush, <see cref="FlushToDisk"/> or close is
/// <see cref="FallbackReason.OutputWriteFailed"/>. An exception from <see cref="Move"/> inside
/// <see cref="IExtractionOutcome.Commit"/> is the one that reaches the caller, as documented there.
/// </para>
/// <para>
/// Clean-up closes and deletes each file inside its own guard and never throws, although a stream that failed once
/// may throw again from <c>Dispose</c>.
/// </para>
/// </remarks>
internal interface IOutputFiles
{
    /// <summary>Creates or truncates. The directory must exist.</summary>
    Stream Create(string path, int bufferSize);

    /// <summary>Flushes a stream returned by Create all the way to the device (FileStream.Flush(true)).</summary>
    void FlushToDisk(Stream stream);

    /// <summary>Renames, replacing an existing destination.</summary>
    void Move(string sourcePath, string destinationPath);

    /// <summary>Deletes. No error if the file or its directory does not exist.</summary>
    void Delete(string path);
}
