using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.FastSub.Configuration;
using Jellyfin.Plugin.FastSub.Extraction;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// The step the decorator (<see cref="FastSubtitleEncoder"/>) runs before it calls Jellyfin's own subtitle encoder,
/// "the built-in". Each method answers with null, or with the cache folder in which PREPARE saw stale streams and left
/// them stale. No method throws, and the returned task never faults or cancels; the decorator does not rely on that.
/// </summary>
internal interface IPreparer
{
    ValueTask<string?> ForItem(BaseItem item, string mediaSourceId, int subtitleStreamIndex, CancellationToken cancellationToken);

    ValueTask<string?> ForStream(MediaStream subtitleStream, MediaSourceInfo mediaSource, CancellationToken cancellationToken);

    ValueTask<string?> ForSource(MediaSourceInfo mediaSource, CancellationToken cancellationToken);

    /// <summary>
    /// The cache folder under which every call of the built-in for this source has to be counted, also one for which PREPARE
    /// answered null; null if that is not necessary.
    /// </summary>
    string? FolderToCount(string? mediaSourceId);
}

/// <summary>
/// PREPARE: if the built-in is about to run ffmpeg for a media source, and every stream it would extract can be
/// produced by the fast extractor, write those cache files and their sidecars first, so that the built-in finds
/// everything fresh. In every other case do nothing.
/// </summary>
/// <remarks>
/// No subtitle file or sidecar appears in the cache before the commit. Until then the only things created are the
/// cache folder (as the built-in creates it before it starts ffmpeg) and the extractor's temporary files.
/// </remarks>
internal sealed class Preparer : IPreparer
{
    private const string StagePrepare = "prepare";
    private const string StageFreshness = "freshness check";
    private const string StageCacheDirectory = "cache directory";
    private const string StageExtraction = "extraction";
    private const string StageIdentity = "source identity";
    private const string StageCommit = "commit";
    private const string StageSidecar = "sidecar";
    private const string StagePostcondition = "postcondition";

    private readonly IMediaSourceManager _mediaSources;
    private readonly IPathManager _paths;
    private readonly IFileSystem _fileSystem;
    private readonly IServerConfigurationManager _serverConfig;
    private readonly ISubtitleExtractor _extractor;
    private readonly ShellLimits _limits;
    private readonly CacheRules _rules;
    private readonly ICacheFiles _files;
    private readonly FallbackLog _log;
    private readonly ConfigReader _config;
    private readonly VerdictCache _verdicts;
    private readonly DeclineCache _declines;
    private readonly FolderGate _gate = new FolderGate();
    private readonly InFlightCalls _inFlight;
    private readonly BoundedCache<string, string> _refused = new BoundedCache<string, string>(512);     // folder, streams
    private readonly SemaphoreSlim _runSlots;
    private readonly CancellationToken _shutdown;

    /// <param name="rules">The rule set of the running server.</param>
    /// <param name="files">null: the real file system.</param>
    /// <param name="configuration">null: the plugin object's configuration.</param>
    /// <param name="uninstalling">null: the plugin's uninstall flag.</param>
    /// <param name="serverFfmpegPath">
    /// The path of the program the server runs as ffmpeg (production: <c>IMediaEncoder.EncoderPath</c>). While that
    /// program is the fastsub wrapper, which fills the subtitle cache itself, PREPARE is inactive
    /// (<see cref="ServerFfmpeg"/>). null: nothing is known about the server's ffmpeg and nothing is checked (tests of
    /// other things).
    /// </param>
    public Preparer(
        IMediaSourceManager mediaSources,
        IPathManager paths,
        IFileSystem fileSystem,
        IServerConfigurationManager serverConfig,
        ILogger logger,
        ISubtitleExtractor extractor,
        ShellLimits limits,
        InFlightCalls inFlight,
        CancellationToken shutdown,
        CacheRules rules,
        ICacheFiles? files = null,
        Func<PluginConfiguration?>? configuration = null,
        Func<bool>? uninstalling = null,
        Func<string?>? serverFfmpegPath = null)
    {
        _mediaSources = mediaSources;
        _paths = paths;
        _fileSystem = fileSystem;
        _serverConfig = serverConfig;
        _extractor = extractor;
        _limits = limits;
        _rules = rules;
        _inFlight = inFlight;
        _shutdown = shutdown;
        _files = files ?? PhysicalCacheFiles.Instance;
        _log = new FallbackLog(logger, limits);
        _verdicts = new VerdictCache(limits);
        _declines = new DeclineCache(limits);
        _runSlots = new SemaphoreSlim(limits.MaxLiveRuns, limits.MaxLiveRuns);
        _config = new ConfigReader(
            configuration ?? ConfigReader.FromPlugin,
            uninstalling ?? (static () => Plugin.Uninstalling),
            () => _declines.BreakerTripped,
            () =>
            {
                _verdicts.ClearVerdicts();
                _declines.ClearDeclines();
                _inFlight.ForgetWritten();
                _refused.Clear();
            },
            limits,
            _log,
            serverFfmpegPath is null ? null : new ServerFfmpeg(serverFfmpegPath, limits));
    }

    internal VerdictCache Verdicts => _verdicts;

    internal DeclineCache Declines => _declines;

    internal FolderGate Gate => _gate;

    /// <summary>Run slots that are free right now (tests).</summary>
    internal int FreeRunSlots => _runSlots.CurrentCount;

    // ----------------------------------------------------------------------------------------------------------
    // entry points
    // ----------------------------------------------------------------------------------------------------------

    public ValueTask<string?> ForItem(BaseItem item, string mediaSourceId, int subtitleStreamIndex, CancellationToken cancellationToken)
    {
        try
        {
            ShellSettings settings = _config.Read();
            if (!settings.Enabled)
            {
                return default;
            }

            // The built-in throws for these itself.
            if (item is null || string.IsNullOrWhiteSpace(mediaSourceId))
            {
                return default;
            }

            // No cache folder exists for an id that is not a GUID.
            if (!Guid.TryParse(mediaSourceId, out Guid requestedId))
            {
                return default;
            }

            // An ordinary external subtitle file, decided earlier. Lookups by the request's id are harmless:
            // entries are only ever stored under ids PREPARE examined. Where the stream list matters, the number may belong to
            // another stream by now, and the source is looked up for every request anyway.
            if (!_rules.DependsOnStreams && _verdicts.IsSkipped(requestedId, subtitleStreamIndex))
            {
                return default;
            }

            // The hot path, before the source is resolved. It has no answer where the stream list matters.
            if (HotPath(requestedId, null, subtitleStreamIndex))
            {
                return default;
            }

            // Only library videos. Nothing is recorded: the id came from the request.
            if (!SourceResolver.IsLibraryVideo(item))
            {
                return default;
            }

            // No static source with that id, a pending metadata probe, or no such subtitle stream: nothing to do.
            if (!SourceResolver.TryResolve(_mediaSources, item, mediaSourceId, subtitleStreamIndex, _rules.DependsOnStreams, out MediaSourceInfo source, out MediaStream stream, out bool probePending))
            {
                if (probePending)
                {
                    _log.Debug("a metadata probe is pending; nothing to prepare", item.Path);
                }

                return default;
            }

            return Core(source, stream, settings, cancellationToken);
        }
        catch (Exception ex)
        {
            ReportBug(ex, StagePrepare, null);
            return default;
        }
    }

    public ValueTask<string?> ForStream(MediaStream subtitleStream, MediaSourceInfo mediaSource, CancellationToken cancellationToken)
    {
        try
        {
            ShellSettings settings = _config.Read();
            if (!settings.Enabled)
            {
                return default;
            }

            if (subtitleStream is null || mediaSource is null)
            {
                return default;
            }

            return Core(mediaSource, subtitleStream, settings, cancellationToken);
        }
        catch (Exception ex)
        {
            ReportBug(ex, StagePrepare, null);
            return default;
        }
    }

    public ValueTask<string?> ForSource(MediaSourceInfo mediaSource, CancellationToken cancellationToken)
    {
        try
        {
            ShellSettings settings = _config.Read();
            if (!settings.Enabled)
            {
                return default;
            }

            if (mediaSource is null)
            {
                return default;
            }

            // ExtractAllExtractableSubtitles extracts regardless of any one stream.
            return Core(mediaSource, null, settings, cancellationToken);
        }
        catch (Exception ex)
        {
            ReportBug(ex, StagePrepare, null);
            return default;
        }
    }

    /// <summary>
    /// Where the stream list matters, PREPARE can find everything fresh and the built-in still extract: it reads the list
    /// again, and a subtitle file may have been added beside the video since. It also writes there for a subtitle file it
    /// converts. A run for the list as it was must not put its files under such a call's, so all calls are counted.
    /// </summary>
    public string? FolderToCount(string? mediaSourceId)
        => _rules.DependsOnStreams && Guid.TryParse(mediaSourceId, out _) ? _paths.GetSubtitleFolderPath(mediaSourceId) : null;

    // ----------------------------------------------------------------------------------------------------------
    // the core
    // ----------------------------------------------------------------------------------------------------------

    private async ValueTask<string?> Core(MediaSourceInfo source, MediaStream? requestedStream, ShellSettings settings, CancellationToken ct)
    {
        string? folder = null;          // set once streams are stale; every later exit that leaves them stale returns it
        string? sourcePath = null;      // for log text only
        string? signature = null;
        FileVersion version = default;
        bool haveVersion = false;
        Guid id = default;
        string stage = StagePrepare;
        try
        {
            // Identity of the cache folder.
            if (!Guid.TryParse(source.Id, out id) || source.MediaStreams is null)
            {
                return null;
            }

            sourcePath = source.Path;

            // Does the built-in extract for this request at all? The condition of SubtitleEncoder.GetReadableFile.
            if (requestedStream is not null && requestedStream.IsExternal)
            {
                if (requestedStream.Path is null)
                {
                    return null;    // the built-in throws NullReferenceException there; that is left to it
                }

                if (!BuiltInRules.RequestTriggersExtraction(requestedStream))
                {
                    _verdicts.SetSkip(id, requestedStream.Index);     // an ordinary external subtitle file; remembered for VerdictTtl
                    return null;
                }
            }

            // Hot path.
            if (HotPath(id, source, requestedStream?.Index))
            {
                return null;
            }

            // Source check: only plain local files. No I/O.
            if (!BuiltInRules.IsPlainLocalFile(source))
            {
                _verdicts.SetNothingToDo(id);
                _log.Debug("not a plain local file; nothing to prepare", source.Path);
                return null;
            }

            // The streams the built-in treats as extractable, in MediaStreams order.
            List<StaleStream>? extractable = BuiltInRules.EnumerateExtractable(source, _paths);
            if (extractable is null)
            {
                return null;        // external stream without a path: the built-in throws, logs that and extracts nothing
            }

            if (extractable.Count == 0)
            {
                _verdicts.SetNothingToDo(id);
                return null;
            }

            string? cacheFolder = _paths.GetSubtitleFolderPath(source.Id);

            // Freshness by the built-in's own rule.
            stage = StageFreshness;
            FileSystemMetadata stat;
            List<StaleStream> stale;
            try
            {
                stat = _fileSystem.GetFileInfo(source.Path);
                version = MakeVersion(id, stat);
                haveVersion = true;
                stale = SelectStale(extractable);
            }
            catch (Exception ex)
            {
                // Any exception ends PREPARE for this request with no action. Whether the built-in is about
                // to extract is unknown, so the folder is reported as possibly busy.
                FreshnessCheckFailed(haveVersion, version, ex, source.Path);
                return cacheFolder;
            }

            if (stale.Count == 0)
            {
                if (stat.Exists)
                {
                    _verdicts.SetAllFresh(id, version, source.Path, Required(extractable), DescribeStreams(source.Path, extractable));
                }

                return null;
            }

            if (cacheFolder is null)
            {
                return null;
            }

            folder = cacheFolder;
            stage = StagePrepare;

            // Can every stale stream be produced? Pure, no I/O.
            string? streams = DescribeStreams(source.Path, extractable);
            signature = Signature(stale, streams);
            if (!IsEligible(source, stale, stat, out string reason, out string detail))
            {
                Decline(version, signature, reason, detail, DeclineLifetime.Permanent, source.Path);
                return folder;
            }

            // Reasons not to start, all without I/O.
            if (_declines.Contains(version, signature))
            {
                return folder;
            }

            if (_declines.IsUnstable(id))
            {
                return folder;      // the source changed under a recent run
            }

            if (WasNotAccepted(folder, version, streams, stale, stat))
            {
                _log.NotAccepted(source.Path);
                Decline(version, signature, ShellReason.NotAccepted, "the server extracted these streams again after FastSub had", DeclineLifetime.Permanent, source.Path);
                return folder;
            }

            if (_inFlight.Any(folder))
            {
                _log.Debug("the built-in may be extracting right now; nothing to prepare", source.Path);
                return folder;
            }

            // The server is stopping (the decorator was disposed): a run started now would be cancelled at once, after
            // it had taken a folder entry and a run slot and created the cache folder.
            if (_shutdown.IsCancellationRequested)
            {
                return folder;
            }

            // The built-in's own limit for its ffmpeg. Below one minute it would cancel its own extraction at once.
            EncodingOptions? encoding = _serverConfig.GetEncodingOptions();
            if (encoding is null || encoding.SubtitleExtractionTimeoutMinutes < 1)
            {
                _log.Debug("the server's subtitle extraction timeout is below one minute; nothing to prepare", source.Path);
                return folder;
            }

            // One deadline for everything this request waits for.
            long deadline = _limits.Now() + Math.Min(ShellLimits.ToMilliseconds(_limits.PrepareTimeoutCap), encoding.SubtitleExtractionTimeoutMinutes * 60_000L);

            // One run per cache folder; the first request leads, the others only wait and look.
            FolderGate.Entry? lead = _gate.TryEnter(folder, out Task? leaderDone);
            if (lead is null)
            {
                if (leaderDone is null || leaderDone.IsCompleted)
                {
                    // An earlier run for this folder has not quiesced (abandoned, or winding down).
                    Decline(version, signature, ShellReason.Busy, "an earlier run is still stopping", DeclineLifetime.DoNotCache, source.Path);
                    return folder;
                }

                try
                {
                    await leaderDone.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(0L, deadline - _limits.Now())), ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    Decline(version, signature, ShellReason.Busy, "waited for another request", DeclineLifetime.DoNotCache, source.Path);
                    return folder;
                }

                // A follower never extracts. It only looks: everything fresh, or delegate.
                if (HotPath(id, source, requestedStream?.Index))
                {
                    return null;
                }

                return LooksFresh(source) ? null : folder;
            }

            bool handedOver = false;
            bool slotHeld = false;
            try
            {
                // Everything observed so far is observed again as leader.
                settings = _config.Read();
                if (!settings.Enabled)
                {
                    return folder;
                }

                extractable = BuiltInRules.EnumerateExtractable(source, _paths);
                if (extractable is null)
                {
                    return folder;
                }

                stage = StageFreshness;
                FileSystemMetadata stat0;
                try
                {
                    stat0 = _fileSystem.GetFileInfo(source.Path);
                    version = MakeVersion(id, stat0);
                    stale = SelectStale(extractable);
                }
                catch (Exception ex)
                {
                    FreshnessCheckFailed(true, version, ex, source.Path);
                    return folder;
                }

                stage = StagePrepare;
                if (stale.Count == 0)
                {
                    // Another request finished between the first freshness check and the entry into the folder gate.
                    if (stat0.Exists)
                    {
                        _verdicts.SetAllFresh(id, version, source.Path, Required(extractable), DescribeStreams(source.Path, extractable));
                    }

                    return null;
                }

                streams = DescribeStreams(source.Path, extractable);
                signature = Signature(stale, streams);
                if (!IsEligible(source, stale, stat0, out reason, out detail))
                {
                    Decline(version, signature, reason, detail, DeclineLifetime.Permanent, source.Path);
                    return folder;
                }

                if (_declines.Contains(version, signature) || _declines.IsUnstable(id) || _inFlight.Any(folder) || _shutdown.IsCancellationRequested)
                {
                    return folder;
                }

                // At most MaxLiveRuns runs exist in the process; no waiting.
                if (!_runSlots.Wait(0))
                {
                    Decline(version, signature, ShellReason.Busy, "run limit reached", DeclineLifetime.DoNotCache, source.Path);
                    return folder;
                }

                slotHeld = true;

                // The folder, created as the built-in does before it starts ffmpeg; then leftovers of a killed process.
                // No run of this decorator is alive for this folder, so no file with the plugin's own suffix is in use.
                // Only those are deleted. A file that ends in ShellLimits.WrapperTempSuffix is not the plugin's: it may be
                // the working file of the fastsub wrapper (see ServerFfmpeg), started by the built-in for this
                // folder in a call the decorator did not count. Deleting it would make that program's rename fail and
                // send it on to the real ffmpeg, over files this run is about to commit.
                stage = StageCacheDirectory;
                _files.CreateDirectory(folder);
                foreach (string leftover in _files.EnumerateFiles(folder, "*" + ShellLimits.TempSuffix))
                {
                    try
                    {
                        _files.Delete(leftover);
                    }
                    catch (Exception)
                    {
                        // Litter the next run will try again to remove. Nothing reads it.
                    }
                }

                // Outputs in MediaStreams order.
                stage = StagePrepare;
                var outputs = new List<TrackOutput>(stale.Count);
                foreach (StaleStream candidate in stale)
                {
                    if (!BuiltInRules.TryClassify(candidate.Stream, out SubtitleKind kind))
                    {
                        // The eligibility check excluded this; a request with a wrong kind must never be built.
                        throw new InvalidOperationException("an unsupported stream passed the eligibility check");
                    }

                    outputs.Add(new TrackOutput(BuiltInRules.GetStreamIndexForFfmpeg(source, candidate.Stream), kind, candidate.CachePath));
                }

                var options = new ExtractionOptions
                {
                    AllowUnverified = settings.AllowUnverified,
                    MaxParallelReads = settings.MaxParallelReads,
                    RejectEmptyOutputs = true,
                    SyncOutputs = true,
                    TempSuffix = ShellLimits.TempSuffix,
                    HeavyPhaseWaitLimit = _limits.SlotWaitLimit,
                };
                var request = new ExtractionRequest(source.Path, outputs, options)
                {
                    ExpectedSource = new SourceStamp(stat0.Length, stat0.LastWriteTimeUtc.Ticks),
                };

                // Start the run; from here the slot and the gate entry belong to the run.
                stage = StageExtraction;
                using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown);
                long remaining = Math.Max(0L, deadline - _limits.Now());
                _limits.CancelAfter(linked, TimeSpan.FromMilliseconds(remaining));
                ExtractionRun run = _extractor.Start(request, linked.Token);
                FolderGate.Entry entry = lead;
                _ = run.Quiesced.ContinueWith(
                    _ => ReleaseRun(entry),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default);
                handedOver = true;

                // An outcome, or OperationCanceledException within 2 s of the deadline: that is what ExtractionRun
                // promises. The request itself waits no longer than the deadline plus a grace period, whatever the
                // extractor does, and no longer than its own caller wants: the caller's token ends the wait at once, also
                // when the extractor is slow to honour the linked token.
                IExtractionOutcome answered;
                try
                {
                    answered = await run.Outcome.WaitAsync(TimeSpan.FromMilliseconds(remaining + ShellLimits.ToMilliseconds(_limits.OutcomeGrace)), ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // The extractor did not keep that promise. If an outcome object arrives after all, it must still be
                    // disposed, or the run could never quiesce and its temporary files would stay.
                    DisposeWhenItArrives(run.Outcome);
                    Decline(version, signature, ShellReason.TimedOut, "the extractor did not answer the deadline", DeclineLifetime.Transient, source.Path);
                    return folder;
                }
                catch (OperationCanceledException)
                {
                    // Either Outcome ended Canceled (then no outcome object exists and the rest of this block does
                    // nothing), or the caller's token ended the wait before the extractor answered. In the second case
                    // the run must be told to stop here and now: the caller's token reaches it only through the linked
                    // source, which is disposed when this method is left, and a registration that has not fired by then
                    // never fires. An outcome object that still arrives must be disposed, as after a timeout.
                    // The handlers at the end tell caller, shutdown and deadline apart.
                    try
                    {
                        linked.Cancel();
                    }
                    catch (Exception)
                    {
                        // A token callback of the extractor that throws. The run is abandoned and keeps its slot until it
                        // has quiesced.
                    }

                    DisposeWhenItArrives(run.Outcome);
                    throw;
                }

                using IExtractionOutcome outcome = answered;

                if (!outcome.Succeeded)
                {
                    // A failed outcome that arrives after the run's token was cancelled is the end of a cancelled run,
                    // whatever reason it carries (an extractor whose clean-up races with the token callback could answer
                    // InternalError here). It is handled as the cancellation it is: nothing recorded for the caller's
                    // token or a shutdown, TimedOut for the deadline. It is never remembered under the extractor's reason
                    // and never counted by the InternalError breaker.
                    if (linked.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(linked.Token);
                    }

                    FallbackReason why = outcome.Reason;
                    if (why == FallbackReason.Busy)
                    {
                        Decline(version, signature, ShellReason.Busy, outcome.Detail, DeclineLifetime.DoNotCache, source.Path);
                        return folder;
                    }

                    if (why == FallbackReason.None)
                    {
                        // A failed outcome must carry a reason; one without is an error of the extractor.
                        Decline(version, signature, ShellReason.InternalError, "the extractor failed without a reason", DeclineLifetime.Transient, source.Path);
                        return folder;
                    }

                    if (why == FallbackReason.SourceStampMismatch)
                    {
                        _declines.SetUnstable(id);
                    }

                    Decline(version, signature, why.ToString(), outcome.Detail, IsTransient(why) ? DeclineLifetime.Transient : DeclineLifetime.Permanent, source.Path);
                    return folder;
                }

                if (outcome.Outputs is null || outcome.Outputs.Count != outputs.Count)
                {
                    Decline(version, signature, ShellReason.InternalError, "the extractor's outputs do not match the request", DeclineLifetime.Transient, source.Path);
                    return folder;
                }

                // The source must still be the file the leader saw (the extractor compared its handle with stat0 at open).
                stage = StageIdentity;
                FileSystemMetadata stat1 = _fileSystem.GetFileInfo(source.Path);
                SourceStamp atOpen = outcome.SourceAtOpen;
                bool same = stat1.Exists
                    && stat1.Length == stat0.Length
                    && stat1.LastWriteTimeUtc.Ticks == stat0.LastWriteTimeUtc.Ticks
                    && atOpen == outcome.SourceAtEnd
                    && atOpen.Length == stat1.Length
                    && atOpen.LastWriteTimeUtcTicks == stat1.LastWriteTimeUtc.Ticks;
                if (!same)
                {
                    _declines.SetUnstable(id);      // no further run for this source for UnstableSourceTtl
                    Decline(version, signature, ShellReason.SourceChanged, "the source file changed during the extraction", DeclineLifetime.DoNotCache, source.Path);
                    return folder;
                }

                // Disabled while extracting: write nothing.
                stage = StagePrepare;
                if (!_config.Read().Enabled)
                {
                    _log.Debug("turned off during the extraction; the result is discarded", source.Path);
                    return folder;
                }

                // What the sidecars will say, one per output and in the same order.
                var sidecars = new string[outputs.Count];
                for (int i = 0; i < sidecars.Length; i++)
                {
                    sidecars[i] = _rules.FormatCacheMeta(stale[i], stat1.Length, stat1.LastWriteTimeUtc);
                }

                // A file name is the public number of a stream. When a subtitle file is added beside the video or removed, the
                // same name stands for another track in requests that see the new list, and only the sidecar tells which. If
                // the built-in is extracting for such a request, it would write its sidecar for the track that is put there now.
                stage = StageCommit;
                if (streams is not null && !_inFlight.TryBeginCommit(folder))
                {
                    Decline(version, signature, ShellReason.Busy, "the built-in is extracting for this file", DeclineLifetime.DoNotCache, source.Path);
                    return folder;
                }

                try
                {
                    // For the same reason the old sidecars go first: one left by an interruption would vouch for the new files.
                    if (streams is not null)
                    {
                        foreach (TrackOutput output in outputs)
                        {
                            _files.Delete(BuiltInRules.GetCacheMetaPath(output.OutputPath));
                        }
                    }

                    // Subtitle files (already synced), in request order.
                    outcome.Commit();

                    // Sidecars, same order, each through a temporary file and a rename, so that no reader sees one half
                    // written. They come last: a subtitle file without a matching sidecar is stale, so a failure in between
                    // leaves a state the built-in repairs, while a new sidecar next to an old file would be judged fresh.
                    stage = StageSidecar;
                    for (int i = 0; i < sidecars.Length; i++)
                    {
                        string metaPath = BuiltInRules.GetCacheMetaPath(outputs[i].OutputPath);
                        string metaTemp = metaPath + ShellLimits.TempSuffix;
                        try
                        {
                            _files.WriteAllText(metaTemp, sidecars[i]);
                            _files.Move(metaTemp, metaPath);
                        }
                        catch (Exception)
                        {
                            try
                            {
                                _files.Delete(metaTemp);
                            }
                            catch (Exception)
                            {
                                // The next run in this folder removes it.
                            }

                            throw;
                        }
                    }

                    if (streams is not null)
                    {
                        _inFlight.Wrote(folder, version, streams);
                    }
                }
                finally
                {
                    if (streams is not null)
                    {
                        _inFlight.EndCommit(folder);
                    }
                }

                // Post-condition, by the built-in's own rule.
                stage = StagePostcondition;
                if (!LooksFresh(extractable))
                {
                    _log.PostconditionFailed(source.Path);
                    Decline(version, signature, ShellReason.PostconditionFailed, "a stream is still stale after the files were written", DeclineLifetime.Transient, source.Path);
                    return folder;
                }

                _verdicts.SetAllFresh(id, MakeVersion(id, stat1), source.Path, Required(extractable), streams);

                _log.Extracted(source.Path, outcome);
                return null;
            }
            finally
            {
                // outcome.Dispose() has run by now (it is the inner scope): its leftover temp files are gone, and the run
                // can quiesce.
                _gate.LeaderDone(lead);
                if (!handedOver)
                {
                    if (slotHeld)
                    {
                        try
                        {
                            _runSlots.Release();
                        }
                        catch (Exception)
                        {
                            // never reached: the slot was taken above
                        }
                    }

                    _gate.Exit(lead);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller cancelled: no decline entry, no Information line. The built-in is called with the same token.
            _log.Debug("cancelled by the caller", sourcePath);
            return null;
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            return null;            // server stopping: nothing recorded
        }
        catch (OperationCanceledException)
        {
            // The deadline passed while the run was at work. The run keeps its folder entry and its slot until it has
            // quiesced.
            try
            {
                if (haveVersion && signature is not null)
                {
                    Decline(version, signature, ShellReason.TimedOut, "the deadline passed during the extraction", DeclineLifetime.Transient, sourcePath);
                }
            }
            catch (Exception)
            {
                // a handler that throws would fault the task
            }

            return folder;
        }
        catch (Exception ex)
        {
            // Commit, a sidecar write, CreateDirectory, or a bug.
            try
            {
                string reason = ClassifyFailure(ex, stage);
                if (haveVersion && signature is not null)
                {
                    if (reason == ShellReason.SourceChanged)
                    {
                        _declines.SetUnstable(id);
                        Decline(version, signature, reason, LogText.Exception(ex), DeclineLifetime.DoNotCache, sourcePath);
                    }
                    else
                    {
                        Decline(version, signature, reason, LogText.Exception(ex), DeclineLifetime.Transient, sourcePath);
                    }
                }

                if (reason == ShellReason.InternalError)
                {
                    ReportBug(ex, stage, sourcePath);
                }
            }
            catch (Exception)
            {
                // a handler that throws would fault the task
            }

            return folder;
        }
    }

    // ----------------------------------------------------------------------------------------------------------
    // helpers
    // ----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The hot path: a valid verdict answers the request with at most one GetFileInfo and one File.Exists.
    /// </summary>
    /// <param name="source">null: not known yet. The path stored in the verdict is used, if the verdict does not depend on more.</param>
    private bool HotPath(Guid id, MediaSourceInfo? source, int? streamIndex)
    {
        if (!_verdicts.TryGetValid(id, out Verdict verdict))
        {
            return false;
        }

        if (verdict is not AllFreshVerdict fresh)
        {
            // NothingToDo. It says nothing about the streams it was made from, and to look at them again costs no I/O.
            return !_rules.DependsOnStreams;
        }

        if (fresh.Streams is not null)
        {
            if (source is null)
            {
                return false;       // the caller finds the source and asks again; the verdict stays
            }

            if (!string.Equals(DescribeStreams(source), fresh.Streams, StringComparison.Ordinal))
            {
                _verdicts.Remove(id);
                return false;
            }
        }

        string? sourcePath = source?.Path;
        FileSystemMetadata stat = _fileSystem.GetFileInfo(string.IsNullOrEmpty(sourcePath) ? fresh.SourcePath : sourcePath);
        if (!stat.Exists || stat.Length != fresh.Version.Length || stat.LastWriteTimeUtc.Ticks != fresh.Version.LastWriteTimeUtcTicks)
        {
            _verdicts.Remove(id);
            return false;
        }

        (int Index, string CachePath)[] required = fresh.Required;
        string sentinel = required[0].CachePath;
        if (streamIndex is int index)
        {
            for (int i = 0; i < required.Length; i++)
            {
                if (required[i].Index == index)
                {
                    sentinel = required[i].CachePath;
                    break;
                }
            }
        }

        if (!_files.Exists(sentinel))
        {
            _verdicts.Remove(id);
            return false;
        }

        return true;
    }

    /// <summary>
    /// <see cref="CacheRules.DescribeStreams"/>. Also null if the server's own way of counting the streams fails for this list;
    /// <see cref="IsEligible"/> declines it then, for that very reason.
    /// </summary>
    private string? DescribeStreams(string sourcePath, List<StaleStream> extractable)
    {
        try
        {
            return _rules.DescribeStreams(sourcePath, extractable);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>What a verdict about this source would depend on. Null if that cannot be told; it then matches no verdict that depends on it.</summary>
    private string? DescribeStreams(MediaSourceInfo source)
    {
        try
        {
            List<StaleStream>? extractable = BuiltInRules.EnumerateExtractable(source, _paths);
            return extractable is null ? null : DescribeStreams(source.Path, extractable);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// True if twice in a row a sidecar FastSub wrote for exactly this video, path and stream list has been replaced by one
    /// that names another path, although no request was left to the built-in in between. The built-in then does not accept what
    /// FastSub writes, and without this check the two would replace each other's files for ever. No server does that today. It
    /// would happen if a later one named the video by another path (<see cref="BuiltInRules.ResolveSymlink"/>). Once can be
    /// chance: a link that was changed while the built-in was at work.
    /// </summary>
    private bool WasNotAccepted(string folder, FileVersion version, string? streams, List<StaleStream> stale, FileSystemMetadata stat)
    {
        if (streams is null || !_inFlight.WroteLast(folder, version, streams))
        {
            return false;
        }

        try
        {
            foreach (StaleStream candidate in stale)
            {
                string metaPath = BuiltInRules.GetCacheMetaPath(candidate.CachePath);
                if (!_files.Exists(candidate.CachePath) || !_files.Exists(metaPath))
                {
                    continue;
                }

                // The path, as a hash, is the last field. A sidecar that differs in another one is about another stream list.
                string found = _files.ReadAllText(metaPath);
                string expected = _rules.FormatCacheMeta(candidate, stat.Length, stat.LastWriteTimeUtc);
                if (!string.Equals(found, expected, StringComparison.Ordinal) && found.StartsWith(expected[..(expected.LastIndexOf(':') + 1)], StringComparison.Ordinal))
                {
                    if (!_inFlight.ForgetWritten(folder))
                    {
                        return false;       // another request has just seen the same
                    }

                    if (_refused.TryGet(folder, out string before) && string.Equals(before, streams, StringComparison.Ordinal))
                    {
                        return true;
                    }

                    _refused.Set(folder, streams);
                    return false;
                }
            }
        }
        catch (Exception)
        {
            // Not known. The run goes on, and its result is checked again next time.
        }

        return false;
    }

    private static FileVersion MakeVersion(Guid id, FileSystemMetadata stat)
        => stat.Exists ? new FileVersion(id, stat.Length, stat.LastWriteTimeUtc.Ticks) : new FileVersion(id, 0, 0);

    private static (int Index, string CachePath)[] Required(List<StaleStream> extractable)
    {
        var required = new (int, string)[extractable.Count];
        for (int i = 0; i < required.Length; i++)
        {
            required[i] = (extractable[i].Stream.Index, extractable[i].CachePath);
        }

        return required;
    }

    /// <summary>The streams the built-in would call stale. Lets exceptions of that check escape.</summary>
    private List<StaleStream> SelectStale(List<StaleStream> extractable)
    {
        var stale = new List<StaleStream>();
        foreach (StaleStream candidate in extractable)
        {
            if (!_rules.IsCachedSubtitleFresh(candidate, _fileSystem, _files))
            {
                stale.Add(candidate);
            }
        }

        return stale;
    }

    /// <summary>True only if every stream is fresh by the built-in's rule. An exception counts as "not fresh".</summary>
    private bool LooksFresh(List<StaleStream> extractable)
    {
        try
        {
            foreach (StaleStream candidate in extractable)
            {
                if (!_rules.IsCachedSubtitleFresh(candidate, _fileSystem, _files))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool LooksFresh(MediaSourceInfo source)
    {
        try
        {
            List<StaleStream>? extractable = BuiltInRules.EnumerateExtractable(source, _paths);
            return extractable is not null && LooksFresh(extractable);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>What a remembered decline was about: the stale streams, and whatever else the running server's rules depend on.</summary>
    private static string Signature(List<StaleStream> stale, string? streams)
    {
        var builder = new StringBuilder();
        foreach (StaleStream candidate in stale)
        {
            if (builder.Length > 0)
            {
                builder.Append(',');
            }

            builder.Append(candidate.Stream.Index.ToString(CultureInfo.InvariantCulture)).Append('.').Append(candidate.Extension);
        }

        return builder.Append(streams).ToString();
    }

    /// <summary>
    /// Can every stale stream be produced by a block-level copy of an embedded track? Pure, no I/O. All-or-nothing: one
    /// stream that cannot be produced declines the whole request, because ffmpeg will read the whole file for that
    /// stream anyway.
    /// </summary>
    private static bool IsEligible(MediaSourceInfo source, List<StaleStream> stale, FileSystemMetadata stat, out string reason, out string detail)
    {
        if (!stat.Exists)
        {
            reason = ShellReason.SourceMissing;
            detail = "the source file does not exist";
            return false;
        }

        // Every stream must be embedded in the source file and have a codec and extension the fast path can reproduce.
        StringBuilder? offenders = null;
        foreach (StaleStream candidate in stale)
        {
            MediaStream stream = candidate.Stream;
            if (!string.IsNullOrEmpty(stream.Path) || stream.IsExternal || !BuiltInRules.TryClassify(stream, out _))
            {
                offenders ??= new StringBuilder();
                if (offenders.Length < 400)
                {
                    if (offenders.Length > 0)
                    {
                        offenders.Append(' ');
                    }

                    offenders.Append(stream.Index.ToString(CultureInfo.InvariantCulture)).Append(':').Append(stream.Codec ?? string.Empty);
                }
            }
        }

        if (offenders is not null)
        {
            reason = ShellReason.UnsupportedStream;
            detail = offenders.ToString();
            return false;
        }

        if (stale.Count > 1024)
        {
            reason = ShellReason.UnsupportedStream;
            detail = "more than 1024 stale streams";
            return false;
        }

        // Two stale streams that share a cache file (the same Index twice) cannot be one request.
        var cachePaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (StaleStream candidate in stale)
        {
            if (!cachePaths.Add(candidate.CachePath))
            {
                reason = ShellReason.UnsupportedStream;
                detail = "two streams share the cache file of index " + candidate.Stream.Index.ToString(CultureInfo.InvariantCulture);
                return false;
            }
        }

        // EncodingHelper.FindIndex dereferences every entry in front of the stream.
        IReadOnlyList<MediaStream> streams = source.MediaStreams;
        for (int i = 0; i < streams.Count; i++)
        {
            if (streams[i] is null)
            {
                reason = ShellReason.StreamIndexUnmappable;
                detail = "the stream list has an empty entry";
                return false;
            }
        }

        foreach (StaleStream candidate in stale)
        {
            MediaStream stream = candidate.Stream;

            // The built-in skips a stream whose ffmpeg number is -1.
            int ffmpegIndex = BuiltInRules.GetStreamIndexForFfmpeg(source, stream);
            if (ffmpegIndex < 0)
            {
                reason = ShellReason.StreamIndexUnmappable;
                detail = "stream " + stream.Index.ToString(CultureInfo.InvariantCulture);
                return false;
            }

            // No embedded stream may be missing from the list in front of this one. The library option that excludes
            // embedded subtitles removes entries after the numbering; the ffmpeg number would then be another stream's.
            MediaStream? first = null;
            for (int i = 0; i < streams.Count; i++)
            {
                if (string.Equals(streams[i].Path, stream.Path, StringComparison.Ordinal))
                {
                    first = streams[i];
                    break;
                }
            }

            if (first is null || stream.Index - first.Index != ffmpegIndex)
            {
                reason = ShellReason.StreamIndexGap;
                detail = "stream " + stream.Index.ToString(CultureInfo.InvariantCulture) + " would be ffmpeg stream " + ffmpegIndex.ToString(CultureInfo.InvariantCulture);
                return false;
            }
        }

        reason = string.Empty;
        detail = string.Empty;
        return true;
    }

    /// <summary>Environmental failures of the extractor are retried after TransientDeclineTtl; the rest describe the file.</summary>
    private static bool IsTransient(FallbackReason reason)
    {
        switch (reason)
        {
            case FallbackReason.SourceOpenFailed:
            case FallbackReason.SourceReadFailed:
            case FallbackReason.OutputCreateFailed:
            case FallbackReason.OutputWriteFailed:
            case FallbackReason.InternalError:
            case FallbackReason.SourceStampMismatch:
                return true;
            default:
                return false;
        }
    }

    /// <summary>The shell's reason for an exception caught in the core, by the stage it came from.</summary>
    private static string ClassifyFailure(Exception exception, string stage)
    {
        bool environmental = exception is IOException || exception is UnauthorizedAccessException;
        if (environmental)
        {
            switch (stage)
            {
                case StageCacheDirectory:
                    return ShellReason.CacheDirectoryFailed;
                case StageCommit:
                    return ShellReason.CommitFailed;
                case StageSidecar:
                    return ShellReason.MetaWriteFailed;
                case StageIdentity:
                    return ShellReason.SourceChanged;
            }
        }

        return ShellReason.InternalError;
    }

    /// <summary>
    /// Remembers a decline (unless its reason is one of the moment), logs once per file version and reason, and counts
    /// InternalError.
    /// </summary>
    private void Decline(FileVersion version, string signature, string reason, string? detail, DeclineLifetime lifetime, string? sourcePath)
    {
        _declines.Set(version, signature, reason, lifetime);
        if (_declines.MarkLogged(version, reason))
        {
            _log.Fallback(sourcePath, reason, detail);
        }

        if (reason == ShellReason.InternalError && _declines.CountInternalError())
        {
            _log.BreakerTripped(_limits.InternalErrorLimit);
        }
    }

    private void FreshnessCheckFailed(bool haveVersion, FileVersion version, Exception exception, string? sourcePath)
    {
        try
        {
            if (haveVersion)
            {
                if (_declines.MarkLogged(version, ShellReason.FreshnessCheckFailed))
                {
                    _log.Fallback(sourcePath, ShellReason.FreshnessCheckFailed, LogText.Exception(exception));
                }
            }
            else
            {
                _log.Unexpected(StageFreshness, sourcePath, exception);
            }
        }
        catch (Exception)
        {
            // recording must not replace the answer
        }
    }

    private void ReportBug(Exception exception, string stage, string? sourcePath)
    {
        try
        {
            _log.Unexpected(stage, sourcePath, exception);
        }
        catch (Exception)
        {
            // never throws
        }
    }

    private static void DisposeWhenItArrives(Task<IExtractionOutcome> late)
    {
        _ = late.ContinueWith(
            static task =>
            {
                try
                {
                    if (task.Status == TaskStatus.RanToCompletion)
                    {
                        task.Result?.Dispose();
                    }
                    else
                    {
                        _ = task.Exception;     // observed: a fault, which the extractor rules out, would otherwise be reported as unobserved
                    }
                }
                catch (Exception)
                {
                    // never let anything leave a thread-pool thread
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    // Continuation on Quiesced: the run is gone, so its slot and its folder entry are free again.
    private void ReleaseRun(FolderGate.Entry entry)
    {
        try
        {
            _runSlots.Release();
        }
        catch (Exception)
        {
            // SemaphoreFullException would mean a double release; never let it leave a thread-pool thread
        }

        _gate.Exit(entry);
    }
}
