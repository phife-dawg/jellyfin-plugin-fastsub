using System;
using System.Collections.Generic;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// From the arguments of <c>GetSubtitles</c> (an item and a media source id) to the <c>MediaSourceInfo</c> and the
/// stream, without side effects. Jellyfin's own <c>SubtitleEncoder.GetSubtitles</c> ("the built-in") resolves the same
/// pair with <c>GetPlaybackMediaSources(allowMediaProbe: true)</c>, which can start a metadata refresh and queries
/// every dynamic provider; PREPARE (<see cref="Preparer"/>) must not cause that a second time and uses
/// <c>GetStaticMediaSources</c>, as Jellyfin's <c>SubtitleController.GetGraphicalSubtitlePath</c> itself does. What the
/// built-in's way does to the path of a symbolic link is done here too (<see cref="BuiltInRules.ResolveSymlink"/>).
/// </summary>
internal static class SourceResolver
{
    /// <summary>
    /// Only library videos. A channel item's media sources come from the channel manager, which PREPARE must not
    /// trigger. Two property reads; nothing is recorded for a request that fails here.
    /// </summary>
    internal static bool IsLibraryVideo(BaseItem item)
        => item is Video && item.SourceType == SourceType.Library;

    /// <summary>
    /// Finds the source and the stream. Returns false when PREPARE has nothing to do for the request: no static source
    /// has the id, a metadata probe is pending, or the source has no subtitle stream with that index.
    /// </summary>
    /// <param name="pathMatters">
    /// Whether the source must have the path the built-in will see. Without the need it keeps the path of a symbolic link: a
    /// verdict that is looked up by that path later notices when the link points to another file.
    /// </param>
    internal static bool TryResolve(
        IMediaSourceManager mediaSources,
        BaseItem item,
        string mediaSourceId,
        int subtitleStreamIndex,
        bool pathMatters,
        out MediaSourceInfo source,
        out MediaStream stream,
        out bool probePending)
    {
        source = null!;
        stream = null!;
        probePending = false;

        IReadOnlyList<MediaSourceInfo>? sources = mediaSources.GetStaticMediaSources(item, enablePathSubstitution: false);
        if (sources is null || sources.Count == 0)
        {
            return false;
        }

        // The same comparison as in the built-in and in SubtitleController.
        MediaSourceInfo? found = null;
        for (int i = 0; i < sources.Count; i++)
        {
            MediaSourceInfo candidate = sources[i];
            if (candidate is not null && string.Equals(candidate.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase))
            {
                found = candidate;
                break;
            }
        }

        if (found is null)
        {
            return false;
        }

        if (IsProbePending(item, sources))
        {
            probePending = true;
            return false;
        }

        IReadOnlyList<MediaStream>? streams = found.MediaStreams;
        if (streams is null)
        {
            return false;
        }

        for (int i = 0; i < streams.Count; i++)
        {
            MediaStream candidate = streams[i];
            if (candidate is not null && candidate.Type == MediaStreamType.Subtitle && candidate.Index == subtitleStreamIndex)
            {
                if (pathMatters)
                {
                    BuiltInRules.ResolveSymlink(found);
                }

                source = found;
                stream = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when the built-in is about to refresh the item and will then see a different stream list: the condition in
    /// Jellyfin's <c>MediaSourceManager.GetPlaybackMediaSources</c>. True in every case in which that condition is true
    /// for a video item, and in a few more: a missing source or stream list, a null entry in the list, and any item of
    /// type Video whatever its MediaType property says. Each of them only makes PREPARE step aside.
    /// </summary>
    internal static bool IsProbePending(BaseItem item, IReadOnlyList<MediaSourceInfo> sources)
    {
        MediaSourceInfo first = sources[0];
        if (first is null || first.MediaStreams is null)
        {
            return true;
        }

        if (first.Type == MediaSourceType.Placeholder)
        {
            return false;
        }

        string? path = item.Path;
        if (path is not null && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        IReadOnlyList<MediaStream> streams = first.MediaStreams;
        for (int i = 0; i < streams.Count; i++)
        {
            MediaStream stream = streams[i];
            if (stream is null)
            {
                return true;
            }

            if (stream.Type == MediaStreamType.Video)
            {
                return false;
            }
        }

        return true;
    }
}
