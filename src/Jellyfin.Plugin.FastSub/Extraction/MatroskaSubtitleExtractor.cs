// The implementation of ISubtitleExtractor.
// This file holds Start (validation, the token callback, the coordinator thread) and the outcome object.
// The work itself is in Pipeline/ExtractionCoordinator.cs; what outlives the coordinator is in ExtractionRunState.cs.
//
// No Jellyfin, MediaBrowser or Emby type appears anywhere under Extraction/, so the folder can be compiled and tested
// without the server's assemblies.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.FastSub.Extraction.IO;
using Jellyfin.Plugin.FastSub.Extraction.Pipeline;
using Jellyfin.Plugin.FastSub.Extraction.Writers;

namespace Jellyfin.Plugin.FastSub.Extraction;

internal sealed class MatroskaSubtitleExtractor : ISubtitleExtractor
{
    private readonly ISourceFileFactory _sourceFiles;
    private readonly IOutputFiles _outputFiles;
    private readonly SemaphoreSlim? _heavyPhase;

    /// <summary>
    /// Production: RandomAccessSourceFile and PhysicalOutputFiles. heavyPhase limits how many runs may be in their heavy
    /// phase at once (see <see cref="ISubtitleExtractor.Start"/>); null means no limit.
    /// </summary>
    public MatroskaSubtitleExtractor(SemaphoreSlim? heavyPhase = null)
        : this(RandomAccessSourceFileFactory.Instance, PhysicalOutputFiles.Instance, heavyPhase)
    {
    }

    /// <summary>Tests: fault injection and I/O counting.</summary>
    public MatroskaSubtitleExtractor(ISourceFileFactory sourceFiles, IOutputFiles outputFiles, SemaphoreSlim? heavyPhase = null)
    {
        _sourceFiles = sourceFiles;
        _outputFiles = outputFiles;
        _heavyPhase = heavyPhase;
    }

    /// <summary>
    /// How a thread of a run is started. Tests replace it to make a start fail. UnsafeStart, not Start: the caller's
    /// ExecutionContext must not flow into the thread.
    /// </summary>
    internal Action<Thread> StartThread { get; set; } = static thread => thread.UnsafeStart();

    /// <summary>
    /// true, and never anything else in the plugin: where the first bytes of a cluster that holds a wanted block lie
    /// inside a span that was read anyway, they are examined, and a block of that cluster is written only if the index,
    /// the cluster's own Timestamp and the block agree about its time. The check never issues a read: the reads are the
    /// same with it and without it. Tests set it to false to show what the check catches. Not part of
    /// <see cref="ISubtitleExtractor"/>: the shell cannot reach it.
    /// </summary>
    internal bool VerifyClusterTimestamps { get; set; } = true;

    public ExtractionRun Start(ExtractionRequest request, CancellationToken cancellationToken)
    {
        ExtractionRunState? run = null;
        try
        {
            run = new ExtractionRunState(_heavyPhase);

            // Validate first. An invalid request yields a completed, failed outcome and no thread.
            string? invalid = RequestValidator.Check(request, out ValidatedRequest? validated);
            if (invalid != null || validated == null)
            {
                run.TryPublish(new ExtractionOutcome(run, FallbackReason.InvalidRequest, invalid ?? "invalid request", default, default, NoStats));
                return new ExtractionRun(run.Outcome, run.Quiesced);
            }

            // Already cancelled: no thread, both tasks complete when Start returns.
            if (cancellationToken.IsCancellationRequested)
            {
                return new ExtractionRun(Task.FromCanceled<IExtractionOutcome>(cancellationToken), Task.CompletedTask);
            }

            var coordinator = new ExtractionCoordinator(run, validated, _sourceFiles, _outputFiles, StartThread, VerifyClusterTimestamps);
            var thread = new Thread(coordinator.ThreadMain, ExtractionCoordinator.ThreadStackBytes) { IsBackground = true, Name = "FastSub coordinator" };

            // Registered inside Start, before it returns. If the token fires right here, the callback runs inline,
            // cancels Outcome and sets the stop flag; the coordinator then sees the flag before it does anything.
            run.RegisterToken(cancellationToken);
            run.ThreadStarting();
            try
            {
                StartThread(thread);
            }
            catch (Exception e)
            {
                // A thread that could not be started is InternalError. If the token callback was first, Outcome is
                // already cancelled and TryPublish does nothing.
                run.TryPublish(new ExtractionOutcome(run, FallbackReason.InternalError, "the coordinator thread could not be started: " + ExceptionText.Describe(e), default, default, NoStats));
                run.ThreadExited();
            }

            return new ExtractionRun(run.Outcome, run.Quiesced);
        }
        catch (Exception e)
        {
            // "Never throws, whatever the arguments."
            return FailedStart(run, e);
        }
    }

    private static ExtractionStats NoStats => new ExtractionStats(0, 0, 0, 0, 0, 0, 0, 0, TimeSpan.Zero);

    private static ExtractionRun FailedStart(ExtractionRunState? run, Exception cause)
    {
        try
        {
            if (run != null)
            {
                run.Unregister();
                if (!run.OutcomeCompleted)
                {
                    run.TryPublish(new ExtractionOutcome(run, FallbackReason.InternalError, "the run could not be started: " + ExceptionText.Describe(cause), default, default, NoStats));
                }

                return new ExtractionRun(run.Outcome, run.Quiesced);
            }
        }
        catch (Exception)
        {
        }

        // Nothing was started and nothing is owned: a constant answer.
        return new ExtractionRun(Task.FromResult<IExtractionOutcome>(LastResortOutcome.Instance), Task.CompletedTask);
    }

    private sealed class LastResortOutcome : IExtractionOutcome
    {
        public static LastResortOutcome Instance { get; } = new LastResortOutcome();

        public bool Succeeded => false;

        public FallbackReason Reason => FallbackReason.InternalError;

        public string Detail => "the run could not be started";

        public bool Verified => false;

        public SourceStamp SourceAtOpen => default;

        public SourceStamp SourceAtEnd => default;

        public ExtractionStats Stats { get; } = new ExtractionStats(0, 0, 0, 0, 0, 0, 0, 0, TimeSpan.Zero);

        public IReadOnlyList<ExtractedOutput> Outputs => Array.Empty<ExtractedOutput>();

        public void Commit() => throw new InvalidOperationException("The extraction did not succeed.");

        public void Dispose()
        {
        }
    }
}

/// <summary>What makes a request invalid. Nothing here touches the file system.</summary>
internal static class RequestValidator
{
    public const int MaxOutputs = 1024;

    /// <summary>Returns null and a snapshot of the request if it is valid, otherwise the reason as text.</summary>
    public static string? Check(ExtractionRequest? request, out ValidatedRequest? validated)
    {
        validated = null;
        try
        {
            if (request == null)
            {
                return "the request is null";
            }

            if (string.IsNullOrEmpty(request.SourcePath))
            {
                return "the source path is null or empty";
            }

            ExtractionOptions? options = request.Options;
            if (options == null)
            {
                return "the options are null";
            }

            IReadOnlyList<TrackOutput>? outputs = request.Outputs;
            if (outputs == null)
            {
                return "the output list is null";
            }

            int count = outputs.Count;
            if (count < 1)
            {
                return "the request has no outputs";
            }

            if (count > MaxOutputs)
            {
                return "the request has more than 1024 outputs";
            }

            string? suffix = options.TempSuffix;
            if (string.IsNullOrEmpty(suffix))
            {
                return "the temporary-file suffix is null or empty";   // the temporary file would be the output itself
            }

            string? optionProblem = CheckOptions(options);
            if (optionProblem != null)
            {
                return optionProblem;
            }

            // The copy: the caller keeps its list and may change it; the run must not see that.
            var copy = new TrackOutput[count];
            var paths = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                TrackOutput output = outputs[i];
                if (string.IsNullOrEmpty(output.OutputPath))
                {
                    return "an output path is null or empty";
                }

                if (output.TrackIndex < 0)
                {
                    return "a track index is negative";
                }

                if (output.Kind != SubtitleKind.Srt && output.Kind != SubtitleKind.Sup)
                {
                    return "an output has an unknown kind";
                }

                // OutputPath values are unique; and no output's temporary file may be another output or another
                // output's temporary file.
                if (!paths.Add(output.OutputPath) || !paths.Add(output.OutputPath + suffix))
                {
                    return "two outputs share a path";
                }

                copy[i] = output;
            }

            if (copy.Length != count)
            {
                return "the output list changed while it was read";
            }

            validated = new ValidatedRequest(request.SourcePath, copy, options, request.ExpectedSource);
            return null;
        }
        catch (Exception e)
        {
            validated = null;
            return "the request could not be read: " + ExceptionText.Describe(e);
        }
    }

    // Values outside these ranges would either make the temporary files or the read-ahead window meaningless, or let
    // one request hold more memory than a run is meant to hold.
    private static string? CheckOptions(ExtractionOptions options)
    {
        if (options.HeavyPhaseWaitLimit < TimeSpan.Zero)
        {
            return "HeavyPhaseWaitLimit is negative";
        }

        if (options.MaxOutputBytes < 0 || options.MaxTotalOutputBytes < 0)
        {
            return "an output size limit is negative";
        }

        if (options.MaxSpanBytes < 1 || options.MaxSpanBytes > SpanBufferPool.LargestClass)
        {
            return "MaxSpanBytes is outside 1..4 MiB";
        }

        if (options.WindowBytes < 1 || options.WindowBytes > options.MaxSpanBytes)
        {
            return "WindowBytes is outside 1..MaxSpanBytes";
        }

        if (options.GapBytes < 0)
        {
            return "GapBytes is negative";
        }

        if (options.LookaheadSpans < 1 || options.LookaheadSpans > 1024)
        {
            return "LookaheadSpans is outside 1..1024";
        }

        if (options.LookaheadBytes < 1)
        {
            return "LookaheadBytes is below 1";
        }

        return null;
    }
}

/// <summary>The outcome object of a run. A successful one owns the temporary files until Commit or Dispose.</summary>
internal sealed class ExtractionOutcome : IExtractionOutcome
{
    private readonly ExtractionRunState _run;
    private readonly OutputSet? _outputs;
    private int _disposed;

    /// <summary>A failed outcome. Its temporary files are already closed and deleted.</summary>
    public ExtractionOutcome(ExtractionRunState run, FallbackReason reason, string detail, SourceStamp sourceAtOpen, SourceStamp sourceAtEnd, ExtractionStats stats)
    {
        _run = run;
        _outputs = null;
        Succeeded = false;
        Reason = reason == FallbackReason.None ? FallbackReason.InternalError : reason;
        Detail = detail ?? string.Empty;
        Verified = false;
        SourceAtOpen = sourceAtOpen;
        SourceAtEnd = sourceAtEnd;
        Stats = stats;
        Outputs = Array.Empty<ExtractedOutput>();
    }

    /// <summary>A successful outcome.</summary>
    public ExtractionOutcome(ExtractionRunState run, OutputSet outputs, ExtractedOutput[] described, bool verified, SourceStamp sourceAtOpen, SourceStamp sourceAtEnd, ExtractionStats stats)
    {
        _run = run;
        _outputs = outputs;
        Succeeded = true;
        Reason = FallbackReason.None;
        Detail = string.Empty;
        Verified = verified;
        SourceAtOpen = sourceAtOpen;
        SourceAtEnd = sourceAtEnd;
        Stats = stats;
        Outputs = described;
    }

    public bool Succeeded { get; }

    public FallbackReason Reason { get; }

    public string Detail { get; }

    public bool Verified { get; }

    public SourceStamp SourceAtOpen { get; }

    public SourceStamp SourceAtEnd { get; }

    public ExtractionStats Stats { get; }

    public IReadOnlyList<ExtractedOutput> Outputs { get; }

    // Counter of the check that VerifyClusterTimestamps controls. Not in ExtractionStats: the shell has no use for it,
    // only tests read it.

    /// <summary>Clusters whose header lay inside a span that was read anyway, and was examined. No read is issued for it.</summary>
    public long ClusterChecks { get; init; }

    public void Commit()
    {
        if (!Succeeded || _outputs == null)
        {
            throw new InvalidOperationException("The extraction did not succeed.");
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new InvalidOperationException("The outcome has been disposed.");
        }

        _outputs.Commit();
    }

    /// <summary>Deletes every temporary file that has not been renamed, then lets the run quiesce. Never throws. Idempotent.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _outputs?.CleanUp();
        }
        catch (Exception)
        {
        }

        _run.OutcomeDisposed();
    }
}
