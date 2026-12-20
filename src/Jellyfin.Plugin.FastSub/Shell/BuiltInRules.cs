using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.FastSub.Extraction;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// The rules of the server's own subtitle encoder, as far as they are private. The ones that differ between server versions
/// are in <see cref="CacheRules"/>; when the server reads a video's streams again is in <see cref="SourceResolver"/>.
/// </summary>
/// <remarks>
/// <para>
/// This file contains code from Jellyfin, https://github.com/jellyfin/jellyfin, which is licensed under the GPL:
/// file <c>MediaBrowser.MediaEncoding/Subtitles/SubtitleEncoder.cs</c>, tag <c>v12.4</c>. Copied:
/// <see cref="GetExtractableSubtitleFormat"/>, <see cref="GetExtractableSubtitleFileExtension"/>,
/// <see cref="IsCodecCopyable"/>, <see cref="GetCacheMetaPath"/>, <see cref="FormatCacheMeta"/>,
/// <see cref="IsCachedSubtitleFresh"/> and the condition in <see cref="RequestTriggersExtraction"/>. Adapted:
/// <see cref="EnumerateExtractable"/>. From the same file at commit <c>805600b46a43cb14ff88b0b00a9ff8890831b08d</c>
/// ("Fix stale subtitle caches after stream indices change"): <see cref="FormatCacheMetaV2"/> and
/// <see cref="IsCachedSubtitleFreshV2"/>. From <c>Emby.Server.Implementations/Library/MediaSourceManager.cs</c>, tag
/// <c>v12.4</c>: the condition in <see cref="ResolveSymlink"/>. Changed in 2026: the methods are static, the file system is
/// passed in, and small differences in form that do not change a result.
/// </para>
/// <para>
/// They are copied because they are private in the server and FastSub must come to exactly the same answers: a cache
/// file with another name or another sidecar would not be used. The plugin never calls a private method of the
/// server, and the registrator refuses to wrap an encoder whose code it does not know (<see cref="ServerCode"/>, which also
/// says what that does not cover).
/// </para>
/// <para>
/// Where a public server API produces a value, the plugin calls that API (the stream predicates of
/// <c>MediaStream</c>, <c>IPathManager</c>, <c>IFileSystem</c>, <c>EncodingHelper</c>) and copies nothing.
/// </para>
/// </remarks>
internal static class BuiltInRules
{
    /// <summary>The suffix of the sidecar that records which version of the source a cache file was made from.</summary>
    internal const string MetaSuffix = ".meta";

    // ------------------------------------------------------------------------------------------------------------
    // Output format, file extension, and whether the built-in copies the stream or converts it
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>From Jellyfin's <c>SubtitleEncoder.GetExtractableSubtitleFormat</c>.</summary>
    internal static string GetExtractableSubtitleFormat(MediaStream subtitleStream)
    {
        if (string.Equals(subtitleStream.Codec, "ass", StringComparison.OrdinalIgnoreCase)
            || string.Equals(subtitleStream.Codec, "ssa", StringComparison.OrdinalIgnoreCase)
            || string.Equals(subtitleStream.Codec, "pgssub", StringComparison.OrdinalIgnoreCase))
        {
            return subtitleStream.Codec;
        }

        if (MediaStream.IsVobSubFormat(subtitleStream.Codec))
        {
            return "mks";
        }

        return "srt";
    }

    /// <summary>From Jellyfin's <c>SubtitleEncoder.GetExtractableSubtitleFileExtension</c>.</summary>
    internal static string GetExtractableSubtitleFileExtension(MediaStream subtitleStream)
    {
        if (string.Equals(subtitleStream.Codec, "pgssub", StringComparison.OrdinalIgnoreCase))
        {
            return "sup";
        }

        if (MediaStream.IsVobSubFormat(subtitleStream.Codec))
        {
            return "mks";
        }

        return GetExtractableSubtitleFormat(subtitleStream);
    }

    /// <summary>From Jellyfin's <c>SubtitleEncoder.IsCodecCopyable</c>.</summary>
    internal static bool IsCodecCopyable(string? codec)
    {
        if (!string.Equals(codec, "ass", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(codec, "ssa", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(codec, "srt", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(codec, "subrip", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(codec, "pgssub", StringComparison.OrdinalIgnoreCase))
        {
            return MediaStream.IsVobSubFormat(codec);
        }

        return true;
    }

    /// <summary>
    /// FastSub's own rule: which of the built-in's outputs a block-level copy can reproduce byte for byte.
    /// Only <c>-c:s copy</c> into <c>.sup</c> (codec pgssub) or <c>.srt</c> (codec subrip or srt).
    /// </summary>
    internal static bool TryClassify(MediaStream subtitleStream, out SubtitleKind kind)
    {
        string extension = GetExtractableSubtitleFileExtension(subtitleStream);
        bool copy = IsCodecCopyable(subtitleStream.Codec);
        if (copy && string.Equals(extension, "sup", StringComparison.Ordinal))
        {
            kind = SubtitleKind.Sup;
            return true;
        }

        if (copy && string.Equals(extension, "srt", StringComparison.Ordinal))
        {
            kind = SubtitleKind.Srt;
            return true;
        }

        kind = default;
        return false;
    }

    /// <summary>
    /// The conditions under which the built-in's ffmpeg input argument is <c>file:"&lt;mediaSource.Path&gt;"</c>
    /// (Jellyfin's <c>MediaEncoder.GetInputPathArgument</c> and <c>EncodingUtils.GetInputArgument</c>). No file access.
    /// </summary>
    internal static bool IsPlainLocalFile(MediaSourceInfo mediaSource)
    {
        return mediaSource.Protocol == MediaProtocol.File
            && (mediaSource.VideoType is null || mediaSource.VideoType == VideoType.VideoFile)
            && mediaSource.IsoType is null
            && !mediaSource.IsRemote
            && !string.IsNullOrEmpty(mediaSource.Path)
            && !mediaSource.Path.Contains("://", StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Which requests extract, and which streams
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// From Jellyfin's <c>SubtitleEncoder.GetReadableFile</c>: the condition under which it calls
    /// <c>ExtractAllExtractableSubtitles</c> for a requested stream. Throws NullReferenceException, as the built-in
    /// does, for an external stream without a path; callers test for that first.
    /// </summary>
    internal static bool RequestTriggersExtraction(MediaStream subtitleStream)
    {
        return !subtitleStream.IsExternal || subtitleStream.Path.EndsWith(".mks", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Adapted from the loop in Jellyfin's <c>SubtitleEncoder.ExtractAllExtractableSubtitles</c>: the streams the
    /// built-in tests for freshness and extracts, in <c>MediaStreams</c> order, each with its extension, cache path and
    /// the source path its freshness is judged against. Returns null where the built-in's loop fails with an exception
    /// that it logs and does not pass on (an external stream without a path).
    /// </summary>
    internal static List<StaleStream>? EnumerateExtractable(MediaSourceInfo mediaSource, IPathManager pathManager)
    {
        var result = new List<StaleStream>();
        IReadOnlyList<MediaStream> streams = mediaSource.MediaStreams;
        int count = streams.Count;
        for (int i = 0; i < count; i++)
        {
            MediaStream stream = streams[i];
            if (stream is null || !stream.IsExtractableSubtitleStream || !stream.SupportsExternalStream)
            {
                continue;
            }

            if (stream.IsExternal)
            {
                if (stream.Path is null)
                {
                    return null;
                }

                if (!stream.Path.EndsWith(".mks", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            string extension = GetExtractableSubtitleFileExtension(stream);
            string? outputPath = pathManager.GetSubtitlePath(mediaSource.Id, stream.Index, "." + extension);
            if (outputPath is null)
            {
                continue;
            }

            string sourcePath = string.IsNullOrEmpty(stream.Path) ? mediaSource.Path : stream.Path;
            result.Add(new StaleStream(mediaSource, stream, extension, outputPath, sourcePath));
        }

        return result;
    }

    /// <summary>
    /// The stream number the built-in gives to ffmpeg: the server's own public helper, not a copy.
    /// <paramref name="subtitleStream"/> must be the object from <c>mediaSource.MediaStreams</c>.
    /// </summary>
    internal static int GetStreamIndexForFfmpeg(MediaSourceInfo mediaSource, MediaStream subtitleStream)
        => EncodingHelper.GetSubtitleStreamIndexForFfmpeg(mediaSource, subtitleStream);

    /// <summary>
    /// From Jellyfin's <c>MediaSourceManager.ResolveSymlinkPaths</c>. <c>GetSubtitles</c> of the built-in takes its media
    /// source from <c>GetPlaybackMediaSources</c>, where the path of a file that is a symbolic link has been replaced by the
    /// path of the file it points to. <c>GetStaticMediaSources</c> leaves the link in place. Size and time are the same by either
    /// path, because <c>IFileSystem.GetFileInfo</c> follows the link, but the second rule set writes the path into the sidecar.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ResolveSymlink(MediaSourceInfo mediaSource)
    {
        if (mediaSource.Protocol == MediaProtocol.File
            && FileSystemHelper.ResolveLinkTarget(mediaSource.Path, returnFinalTarget: true) is { Exists: true } target)
        {
            mediaSource.Path = target.FullName;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Freshness of a cache file, and the sidecar that records it: tag v12.4
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>From Jellyfin's <c>SubtitleEncoder.GetCacheMetaPath</c>.</summary>
    internal static string GetCacheMetaPath(string cachePath)
    {
        return cachePath + MetaSuffix;
    }

    /// <summary>From Jellyfin's <c>SubtitleEncoder.FormatCacheMeta</c>: decimal length, a colon, decimal ticks, nothing else.</summary>
    internal static string FormatCacheMeta(long length, DateTime lastWriteUtc)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{length}:{lastWriteUtc.Ticks}");
    }

    /// <summary>
    /// From Jellyfin's <c>SubtitleEncoder.IsCachedSubtitleFresh</c>, with the same calls in the same order:
    /// File.Exists, IFileSystem.GetFileInfo, File.ReadAllText, ordinal comparison. Like the original it turns an
    /// IOException while the source and the sidecar are read into "stale" and lets every other exception escape; the
    /// caller treats an escaped exception as "do nothing".
    /// </summary>
    internal static bool IsCachedSubtitleFresh(string cachePath, string? sourcePath, IFileSystem fileSystem, ICacheFiles files)
    {
        if (!files.Exists(cachePath))
        {
            return false;
        }

        if (fileSystem.GetFileInfo(cachePath).Length == 0L)
        {
            return false;
        }

        if (string.IsNullOrEmpty(sourcePath) || !files.Exists(sourcePath))
        {
            return true;
        }

        string metaPath = GetCacheMetaPath(cachePath);
        if (!files.Exists(metaPath))
        {
            return false;
        }

        try
        {
            FileSystemMetadata sourceInfo = fileSystem.GetFileInfo(sourcePath);
            string expected = FormatCacheMeta(sourceInfo.Length, sourceInfo.LastWriteTimeUtc);
            string actual = files.ReadAllText(metaPath);
            return string.Equals(expected, actual, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // The same since commit 805600b
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// From Jellyfin's <c>SubtitleEncoder.FormatCacheMeta</c> since commit 805600b, without the look at the source file:
    /// <c>v2</c>, the number ffmpeg gives the stream, the version of the source as <see cref="FormatCacheMeta"/> writes it
    /// (empty if there is no source file), and the SHA-256 of the source's path.
    /// </summary>
    internal static string FormatCacheMetaV2(int streamIndex, string revision, string? sourcePath)
    {
        string sourceId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourcePath ?? string.Empty)));
        return string.Create(CultureInfo.InvariantCulture, $"v2:{streamIndex}:{revision}:{sourceId}");
    }

    /// <summary>
    /// From Jellyfin's <c>SubtitleEncoder.IsCachedSubtitleFresh</c> since commit 805600b, with the same calls in the same
    /// order. A cache file without a sidecar is stale even if the source is gone, and one whose sidecar names another
    /// stream or another path is stale too. As in the original, an IOException while the source and the sidecar are read
    /// means "stale", and every other exception escapes.
    /// </summary>
    internal static bool IsCachedSubtitleFreshV2(string cachePath, MediaSourceInfo mediaSource, MediaStream subtitleStream, IFileSystem fileSystem, ICacheFiles files)
    {
        if (!files.Exists(cachePath))
        {
            return false;
        }

        if (fileSystem.GetFileInfo(cachePath).Length == 0L)
        {
            return false;
        }

        string metaPath = GetCacheMetaPath(cachePath);
        if (!files.Exists(metaPath))
        {
            return false;
        }

        try
        {
            string? sourcePath = string.IsNullOrEmpty(subtitleStream.Path) ? mediaSource.Path : subtitleStream.Path;
            int streamIndex = GetStreamIndexForFfmpeg(mediaSource, subtitleStream);
            string revision = string.Empty;
            if (sourcePath is not null && files.Exists(sourcePath))
            {
                FileSystemMetadata sourceInfo = fileSystem.GetFileInfo(sourcePath);
                revision = FormatCacheMeta(sourceInfo.Length, sourceInfo.LastWriteTimeUtc);
            }

            string expected = FormatCacheMetaV2(streamIndex, revision, sourcePath);
            string actual = files.ReadAllText(metaPath);
            return string.Equals(expected, actual, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }
}
