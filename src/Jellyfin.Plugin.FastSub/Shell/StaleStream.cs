using System;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// One subtitle stream that Jellyfin's own <c>SubtitleEncoder</c> treats as extractable: its media source, the stream
/// object from <c>MediaSourceInfo.MediaStreams</c>, the extension of its cache file, the cache path, and the source path
/// its freshness is judged against.
/// </summary>
internal sealed class StaleStream
{
    public StaleStream(MediaSourceInfo source, MediaStream stream, string extension, string cachePath, string sourcePath)
    {
        Source = source;
        Stream = stream;
        Extension = extension;
        CachePath = cachePath;
        SourcePath = sourcePath;
    }

    public MediaSourceInfo Source { get; }

    public MediaStream Stream { get; }

    public string Extension { get; }

    public string CachePath { get; }

    public string SourcePath { get; }
}

/// <summary>
/// One version of a source file: a media source id with the file's length and modification time. The path is
/// deliberately not part of it: one file can reach PREPARE (<see cref="Preparer"/>) under two spellings, because the
/// server resolves symbolic links for some requests and not for others.
/// </summary>
internal readonly record struct FileVersion(Guid SourceId, long Length, long LastWriteTimeUtcTicks);

/// <summary>The plugin configuration as read for one call. All values of one call come from one object.</summary>
internal readonly record struct ShellSettings(bool Enabled, bool AllowUnverified, int MaxParallelReads)
{
    public static ShellSettings Disabled => default;
}

/// <summary>The shell's own reasons for not taking the fast path. The extractor's are FallbackReason names.</summary>
internal static class ShellReason
{
    public const string SourceMissing = "SourceMissing";
    public const string UnsupportedStream = "UnsupportedStream";
    public const string StreamIndexUnmappable = "StreamIndexUnmappable";
    public const string StreamIndexGap = "StreamIndexGap";
    public const string FreshnessCheckFailed = "FreshnessCheckFailed";
    public const string CacheDirectoryFailed = "CacheDirectoryFailed";
    public const string SourceChanged = "SourceChanged";
    public const string TimedOut = "TimedOut";
    public const string Busy = "Busy";
    public const string CommitFailed = "CommitFailed";
    public const string MetaWriteFailed = "MetaWriteFailed";
    public const string PostconditionFailed = "PostconditionFailed";

    /// <summary>The server did not accept files written for exactly this file, path and stream list.</summary>
    public const string NotAccepted = "NotAccepted";
    public const string InternalError = "InternalError";
}
