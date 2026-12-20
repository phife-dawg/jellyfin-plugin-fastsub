using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.FastSub.Extraction;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// The decorator around the server's own subtitle encoder ("the built-in"). Every method that can extract from the
/// media file runs PREPARE, the step that fills the subtitle cache in advance (<see cref="IPreparer"/>), and then
/// ALWAYS calls the built-in, exactly once, with the arguments exactly as received, including the caller's token, and
/// hands back the built-in's result. The built-in's exceptions reach the caller as they are: there is no catch around
/// the inner call.
/// </summary>
/// <remarks>
/// <para>
/// The decorator must be held as ISubtitleEncoder: GetSubtitles of Jellyfin's SubtitleEncoder is an explicit interface
/// implementation on a sealed class, so wrapping the interface is the only way.
/// </para>
/// <para>
/// PREPARE has returned before the inner call starts. A request therefore never waits for the plugin while it holds a
/// lock of the built-in's, nor for the built-in while it holds anything of the plugin's, and the two cannot deadlock.
/// </para>
/// <para>
/// Disposal: the container captures what the factory returned, that is this object in place of the built-in.
/// It therefore owns the built-in and disposes it exactly once, on either container path (Dispose or DisposeAsync).
/// </para>
/// </remarks>
internal sealed class FastSubtitleEncoder : ISubtitleEncoder, IDisposable, IAsyncDisposable
{
    private readonly ISubtitleEncoder _inner;
    private readonly IPreparer _preparer;
    private readonly InFlightCalls _inFlight;

    // Never disposed: requests can still arrive while the host is stopping, and a disposed source throws from
    // .Token and .Cancel(). It is small and dies with the process.
    private readonly CancellationTokenSource _shutdown;
    private int _disposed;

    /// <summary>Production: stores references and creates empty caches. No I/O, no configuration read.</summary>
    /// <param name="mediaEncoder">
    /// The server's media encoder, asked for one thing only and not before the first request: the path of the program
    /// it runs as ffmpeg. That path is empty until the server has validated its ffmpeg, after the container is built
    /// (<c>ApplicationHost.RunStartupTasksAsync</c>), so it is read on each request and never here.
    /// </param>
    /// <param name="rules">The rule set of the running server.</param>
    public FastSubtitleEncoder(
        ISubtitleEncoder inner,
        IMediaSourceManager mediaSources,
        IPathManager paths,
        IFileSystem fileSystem,
        IServerConfigurationManager serverConfig,
        ILogger logger,
        ISubtitleExtractor extractor,
        ShellLimits limits,
        IMediaEncoder mediaEncoder,
        CacheRules rules)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(mediaEncoder);
        _inner = inner;
        _shutdown = new CancellationTokenSource();
        _inFlight = new InFlightCalls();
        _preparer = new Preparer(mediaSources, paths, fileSystem, serverConfig, logger, extractor, limits, _inFlight, _shutdown.Token, rules, serverFfmpegPath: () => mediaEncoder.EncoderPath);
    }

    /// <summary>Tests: any preparer, including one that throws.</summary>
    internal FastSubtitleEncoder(ISubtitleEncoder inner, IPreparer preparer, InFlightCalls inFlight, CancellationTokenSource shutdown)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _preparer = preparer;
        _inFlight = inFlight;
        _shutdown = shutdown;
    }

    /// <summary>Gets the wrapped encoder (tests).</summary>
    internal ISubtitleEncoder Inner => _inner;

    /// <summary>Gets the preparer (tests).</summary>
    internal IPreparer Preparer => _preparer;

    /// <summary>Gets the per-folder count of inner calls that may be extracting (tests).</summary>
    internal InFlightCalls InFlight => _inFlight;

    /// <inheritdoc />
    public Task<Stream> GetSubtitles(BaseItem item, string mediaSourceId, int subtitleStreamIndex, string outputFormat, long startTimeTicks, long endTimeTicks, bool preserveOriginalTimestamps, CancellationToken cancellationToken)
    {
        ValueTask<string?> prepare;
        try
        {
            prepare = _preparer.ForItem(item, mediaSourceId, subtitleStreamIndex, cancellationToken);
        }
        catch (Exception)
        {
            prepare = default;
        }

        if (prepare.IsCompletedSuccessfully)
        {
            string? staleFolder = prepare.Result;     // read exactly once
            string? folder = staleFolder ?? FolderToCount(mediaSourceId);
            return folder is null
                ? _inner.GetSubtitles(item, mediaSourceId, subtitleStreamIndex, outputFormat, startTimeTicks, endTimeTicks, preserveOriginalTimestamps, cancellationToken)
                : Counted(folder, staleFolder is not null, () => _inner.GetSubtitles(item, mediaSourceId, subtitleStreamIndex, outputFormat, startTimeTicks, endTimeTicks, preserveOriginalTimestamps, cancellationToken));
        }

        return Then(prepare, mediaSourceId, () => _inner.GetSubtitles(item, mediaSourceId, subtitleStreamIndex, outputFormat, startTimeTicks, endTimeTicks, preserveOriginalTimestamps, cancellationToken));
    }

    /// <inheritdoc />
    public Task<string> GetSubtitleFilePath(MediaStream subtitleStream, MediaSourceInfo mediaSource, CancellationToken cancellationToken)
    {
        ValueTask<string?> prepare;
        try
        {
            prepare = _preparer.ForStream(subtitleStream, mediaSource, cancellationToken);
        }
        catch (Exception)
        {
            prepare = default;
        }

        if (prepare.IsCompletedSuccessfully)
        {
            string? staleFolder = prepare.Result;
            string? folder = staleFolder ?? FolderToCount(mediaSource?.Id);
            return folder is null
                ? _inner.GetSubtitleFilePath(subtitleStream, mediaSource, cancellationToken)
                : Counted(folder, staleFolder is not null, () => _inner.GetSubtitleFilePath(subtitleStream, mediaSource, cancellationToken));
        }

        return Then(prepare, mediaSource?.Id, () => _inner.GetSubtitleFilePath(subtitleStream, mediaSource, cancellationToken));
    }

    /// <inheritdoc />
    public Task ExtractAllExtractableSubtitles(MediaSourceInfo mediaSource, CancellationToken cancellationToken)
    {
        ValueTask<string?> prepare;
        try
        {
            prepare = _preparer.ForSource(mediaSource, cancellationToken);
        }
        catch (Exception)
        {
            prepare = default;
        }

        if (prepare.IsCompletedSuccessfully)
        {
            string? staleFolder = prepare.Result;
            string? folder = staleFolder ?? FolderToCount(mediaSource?.Id);
            return folder is null
                ? _inner.ExtractAllExtractableSubtitles(mediaSource, cancellationToken)
                : Counted(folder, staleFolder is not null, () => _inner.ExtractAllExtractableSubtitles(mediaSource, cancellationToken));
        }

        return Then(prepare, mediaSource?.Id, () => _inner.ExtractAllExtractableSubtitles(mediaSource, cancellationToken));
    }

    /// <inheritdoc />
    public Task<string> GetSubtitleFileCharacterSet(MediaStream subtitleStream, string language, MediaSourceInfo mediaSource, CancellationToken cancellationToken)
    {
        // No PREPARE: the built-in never extracts from the media file here. It may extract from an external file, though.
        string? folder = FolderToCount(mediaSource?.Id);
        return folder is null
            ? _inner.GetSubtitleFileCharacterSet(subtitleStream, language, mediaSource!, cancellationToken)
            : Counted(folder, mayExtract: false, () => _inner.GetSubtitleFileCharacterSet(subtitleStream, language, mediaSource!, cancellationToken));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelRunningWork();
        if (_inner is IDisposable disposable)
        {
            disposable.Dispose();
        }
        else if (_inner is IAsyncDisposable asyncDisposable)
        {
            asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelRunningWork();
        if (_inner is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else if (_inner is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    // Running extractions stop; nothing is recorded. Cancel rethrows a callback's exception as AggregateException,
    // hence the guard.
    private void CancelRunningWork()
    {
        try
        {
            _shutdown.Cancel();
        }
        catch (Exception)
        {
            // shutting down either way
        }
    }

    // Not every call has to be counted. Null: this one need not be, or nothing is known about it.
    private string? FolderToCount(string? mediaSourceId)
    {
        try
        {
            return _preparer.FolderToCount(mediaSourceId);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<T> Then<T>(ValueTask<string?> prepare, string? mediaSourceId, Func<Task<T>> call)
    {
        string? staleFolder = null;
        try
        {
            staleFolder = await prepare.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // PREPARE failed; the built-in does what it would have done without the plugin.
        }

        string? folder = staleFolder ?? FolderToCount(mediaSourceId);
        return folder is null
            ? await call().ConfigureAwait(false)                // the built-in's exceptions pass through untouched
            : await Counted(folder, staleFolder is not null, call).ConfigureAwait(false);
    }

    private async Task Then(ValueTask<string?> prepare, string? mediaSourceId, Func<Task> call)
    {
        string? staleFolder = null;
        try
        {
            staleFolder = await prepare.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        string? folder = staleFolder ?? FolderToCount(mediaSourceId);
        if (folder is null)
        {
            await call().ConfigureAwait(false);
        }
        else
        {
            await Counted(folder, staleFolder is not null, call).ConfigureAwait(false);
        }
    }

    // The call is counted for as long as it runs. mayExtract: PREPARE saw stale streams and left them stale, so the built-in
    // is expected to start ffmpeg and to hold its per-output locks for the whole run
    // (SubtitleEncoder.ExtractAllExtractableSubtitles); meanwhile PREPARE starts no extraction for that folder.
    private async Task<T> Counted<T>(string folder, bool mayExtract, Func<Task<T>> call)
    {
        _inFlight.Enter(folder, mayExtract);                    // never throws
        try
        {
            return await call().ConfigureAwait(false);
        }
        finally
        {
            _inFlight.Exit(folder, mayExtract);                 // never throws
        }
    }

    private async Task Counted(string folder, bool mayExtract, Func<Task> call)
    {
        _inFlight.Enter(folder, mayExtract);
        try
        {
            await call().ConfigureAwait(false);
        }
        finally
        {
            _inFlight.Exit(folder, mayExtract);
        }
    }
}
