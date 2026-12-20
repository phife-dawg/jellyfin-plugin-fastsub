using System;
using System.Threading;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// The constants and the clock of the shell, the part of the plugin between the server and the extractor. None of
/// them is a setting. Production code uses <see cref="CreateDefault"/>; tests build an instance with short limits and
/// an injected clock.
/// </summary>
internal sealed class ShellLimits
{
    /// <summary>The server versions whose rules <see cref="BuiltInRules"/> replicates. On any other version the plugin stays inactive.</summary>
    internal static readonly Version[] SupportedServerVersions = { new Version(12, 4, 0, 0) };

    /// <summary>The built-in encoder the registrator is willing to wrap. Compared by name: no reference to its assembly.</summary>
    internal const string BuiltInEncoderTypeName = "MediaBrowser.MediaEncoding.Subtitles.SubtitleEncoder";

    /// <summary>
    /// Suffix of every temporary file the plugin creates, for subtitle files and sidecars alike, and the only kind of
    /// file PREPARE (<see cref="Preparer"/>) deletes as a leftover of a killed process. It is the plugin's own: it must
    /// never be a name another program uses for its unfinished files in a subtitle cache folder, see
    /// <see cref="WrapperTempSuffix"/>.
    /// </summary>
    internal const string TempSuffix = ".fastsub-plugin-tmp";

    /// <summary>
    /// The suffix the fastsub wrapper appends to its own unfinished outputs. The wrapper is a separate program (not part
    /// of this repository) that can be installed in front of ffmpeg and fills the same subtitle cache. With a shared
    /// suffix the two could truncate, rename or delete each other's working files, so the plugin creates, renames and
    /// deletes no file of this name.
    /// The text is also the mark by which <see cref="ServerFfmpeg"/> recognises the wrapper's executable.
    /// </summary>
    internal const string WrapperTempSuffix = ".fastsub-tmp";

    /// <summary>Upper bound of the deadline of one request: min(this, the server's SubtitleExtractionTimeoutMinutes).</summary>
    public TimeSpan PrepareTimeoutCap { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Longest wait of a run for the heavy phase (ExtractionOptions.HeavyPhaseWaitLimit).</summary>
    public TimeSpan SlotWaitLimit { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long past its deadline a request still waits for the extractor's answer. The extractor promises to end
    /// Outcome within 2 seconds of a cancelled token; a request does not depend on that promise being kept.
    /// </summary>
    public TimeSpan OutcomeGrace { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Runs that exist at once, abandoned ones included.</summary>
    public int MaxLiveRuns { get; init; } = 4;

    /// <summary>Runs in the heavy phase at once: the size of the extractor's semaphore.</summary>
    public int MaxHeavyRuns { get; init; } = 2;

    /// <summary>After this a verdict or a skip entry is re-established by the full rule.</summary>
    public TimeSpan VerdictTtl { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Retry interval after an environmental failure.</summary>
    public TimeSpan TransientDeclineTtl { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>No run for a media source whose file changed under a run.</summary>
    public TimeSpan UnstableSourceTtl { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>This many InternalError declines within <see cref="InternalErrorWindow"/> switch PREPARE off until restart.</summary>
    public int InternalErrorLimit { get; init; } = 5;

    public TimeSpan InternalErrorWindow { get; init; } = TimeSpan.FromMinutes(60);

    /// <summary>After the plugin configuration could not be read, it is not touched again for this long.</summary>
    public TimeSpan ConfigRetryHoldOff { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>A Warning about an unexpected error is logged at most once per stage in this interval.</summary>
    public TimeSpan WarningInterval { get; init; } = TimeSpan.FromMinutes(10);

    public int VerdictCapacity { get; init; } = 512;

    public int SkipCapacity { get; init; } = 512;

    public int UnstableCapacity { get; init; } = 512;

    public int DeclineCapacity { get; init; } = 2048;

    public int LoggedReasonCapacity { get; init; } = 2048;

    /// <summary>Monotonic milliseconds. Never the wall clock, which can jump.</summary>
    public Func<long> Clock { get; init; } = static () => Environment.TickCount64;

    /// <summary>Arms the deadline of a run. Tests replace it to observe the delay without waiting for it.</summary>
    public Action<CancellationTokenSource, TimeSpan> CancelAfter { get; init; } = static (source, delay) => source.CancelAfter(delay);

    /// <summary>Linux is the only tested platform.</summary>
    public Func<bool> IsTestedPlatform { get; init; } = static () => OperatingSystem.IsLinux();

    public static ShellLimits CreateDefault() => new ShellLimits();

    public long Now() => Clock();

    public static long ToMilliseconds(TimeSpan span)
    {
        double ms = span.TotalMilliseconds;
        if (ms <= 0)
        {
            return 0;
        }

        return ms >= long.MaxValue / 4 ? long.MaxValue / 4 : (long)ms;
    }

    public static bool IsSupportedServerVersion(Version? version)
    {
        if (version is null)
        {
            return false;
        }

        foreach (Version supported in SupportedServerVersions)
        {
            if (supported.Equals(version))
            {
                return true;
            }
        }

        return false;
    }
}
