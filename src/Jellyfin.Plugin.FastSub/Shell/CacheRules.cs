using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using MediaBrowser.Model.IO;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// The part of the server's rules that differs between server versions: when a cache file counts as fresh, and what its
/// sidecar says. One object per rule set. Which of them applies is decided once, at start-up, by the code of the running
/// server (<see cref="Find"/>).
/// </summary>
/// <remarks>
/// <para>
/// A file in the cache can come from a server with the other rule set, after an update of Jellyfin or a step back. The two
/// kinds of sidecar are never equal (only the second starts with <c>v2:</c>), so each rule set calls the files of the other
/// stale, as the server does, and they are made again. One exception, also as in the server: while the source file cannot be
/// found, the first rule set accepts any cache file.
/// </para>
/// </remarks>
internal abstract class CacheRules
{
    /// <summary>Jellyfin 12.0 to 12.4. The sidecar holds the size and the time of the source file.</summary>
    internal static readonly CacheRules V1 = new FirstRules();

    /// <summary>
    /// Jellyfin since commit 805600b. The sidecar also holds the number ffmpeg gives the stream and a hash of the path, so a
    /// cache file becomes stale when the stream list of a video changes, even if the video itself did not.
    /// </summary>
    internal static readonly CacheRules V2 = new SecondRules();

    /// <summary>
    /// The server code FastSub has rules for, by its fingerprint (<see cref="ServerCode"/>). Jellyfin's releases are release
    /// builds and its unstable images are debug builds, and the compiler writes different code for the two.
    /// </summary>
    /// <remarks>
    /// To add an entry: compare the covered methods of the new SubtitleEncoder.cs with the rules in this file, in
    /// <see cref="BuiltInRules"/> and in <see cref="Preparer"/>, look at what <see cref="ServerCode.Covered"/> leaves out, and
    /// only then add the fingerprint. FastSub writes the one it does not know into the server's log.
    /// </remarks>
    private static readonly (string Fingerprint, CacheRules Rules)[] s_known =
    {
        ("8e24d80d4e5a49091f2af896d3bbd7e7", V1),   // 12.0, 12.1, 12.2, 12.3, 12.4
        ("9e180f43ddfa4c092fe609bbfafe6e66", V1),   // the same source as a debug build: unstable images before commit 805600b
        ("f16a86aa029de360f0ac44e1d276aa89", V2),   // branches release-12.z (e60484a) and master (6d6fd2e), release build
        ("e26352eacc4d57bcfd0f3f2c234b58f7", V2),   // the same source as a debug build: unstable images since commit 805600b
    };

    /// <summary>Gets the short name used in the start-up line.</summary>
    internal abstract string Name { get; }

    /// <summary>
    /// Gets a value indicating whether freshness depends on the source's path and on the stream list, and not only on the
    /// source file. An earlier "everything is fresh" may then only be used again for the same path and the same streams, and
    /// an earlier "nothing to do" not at all.
    /// </summary>
    internal abstract bool DependsOnStreams { get; }

    /// <summary>The rules for server code with this fingerprint, or null if the code is unknown.</summary>
    internal static CacheRules? Find(string fingerprint)
    {
        foreach ((string known, CacheRules rules) in s_known)
        {
            if (string.Equals(known, fingerprint, StringComparison.Ordinal))
            {
                return rules;
            }
        }

        return null;
    }

    /// <summary>What the built-in would write into the sidecar of a stream made from this version of the source file.</summary>
    internal abstract string FormatCacheMeta(StaleStream stream, long length, DateTime lastWriteUtc);

    /// <summary>Whether the built-in would use the cache file of a stream as it is. Exceptions of its check escape, as there.</summary>
    internal abstract bool IsCachedSubtitleFresh(StaleStream stream, IFileSystem fileSystem, ICacheFiles files);

    /// <summary>
    /// Everything freshness depends on besides the files themselves, as text to compare. Null if there is nothing
    /// (<see cref="DependsOnStreams"/>).
    /// </summary>
    internal abstract string? DescribeStreams(string sourcePath, List<StaleStream> extractable);

    private sealed class FirstRules : CacheRules
    {
        internal override string Name => "v1";

        internal override bool DependsOnStreams => false;

        internal override string FormatCacheMeta(StaleStream stream, long length, DateTime lastWriteUtc)
            => BuiltInRules.FormatCacheMeta(length, lastWriteUtc);

        internal override bool IsCachedSubtitleFresh(StaleStream stream, IFileSystem fileSystem, ICacheFiles files)
            => BuiltInRules.IsCachedSubtitleFresh(stream.CachePath, stream.SourcePath, fileSystem, files);

        internal override string? DescribeStreams(string sourcePath, List<StaleStream> extractable) => null;
    }

    private sealed class SecondRules : CacheRules
    {
        internal override string Name => "v2";

        internal override bool DependsOnStreams => true;

        internal override string FormatCacheMeta(StaleStream stream, long length, DateTime lastWriteUtc)
            => BuiltInRules.FormatCacheMetaV2(
                BuiltInRules.GetStreamIndexForFfmpeg(stream.Source, stream.Stream),
                BuiltInRules.FormatCacheMeta(length, lastWriteUtc),
                stream.SourcePath);

        internal override bool IsCachedSubtitleFresh(StaleStream stream, IFileSystem fileSystem, ICacheFiles files)
            => BuiltInRules.IsCachedSubtitleFreshV2(stream.CachePath, stream.Source, stream.Stream, fileSystem, files);

        internal override string? DescribeStreams(string sourcePath, List<StaleStream> extractable)
        {
            var text = new StringBuilder();
            foreach (StaleStream candidate in extractable)
            {
                text.Append(candidate.Stream.Index.ToString(CultureInfo.InvariantCulture)).Append('.').Append(candidate.Extension).Append('=')
                    .Append(BuiltInRules.GetStreamIndexForFfmpeg(candidate.Source, candidate.Stream).ToString(CultureInfo.InvariantCulture)).Append(' ')
                    .Append(candidate.Stream.Path).Append('\n');
            }

            return text.Append(sourcePath).ToString();
        }
    }
}
