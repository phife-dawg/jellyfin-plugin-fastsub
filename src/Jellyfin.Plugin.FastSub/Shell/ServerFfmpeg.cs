using System;
using System.IO;
using System.Text;
using System.Threading;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>What is known about the program the server runs as ffmpeg (<c>IMediaEncoder.EncoderPath</c>).</summary>
internal enum ServerFfmpegKind
{
    /// <summary>The server names no program. It cannot start one for a subtitle extraction either, so nothing can clash.</summary>
    None,

    /// <summary>A program without the wrapper's mark: an ffmpeg, which creates its outputs under their final names.</summary>
    Plain,

    /// <summary>The fastsub wrapper: a second fast path into the same cache folders.</summary>
    Wrapper,

    /// <summary>The program could not be found or read. Nothing is known about it.</summary>
    Unknown,
}

/// <summary>
/// Says whether the program the server runs as ffmpeg is the fastsub wrapper, a separate program (not part of this
/// repository) that can be installed in front of ffmpeg and fills the same subtitle cache. While it is, PREPARE
/// (<see cref="Preparer"/>) is inactive (<see cref="ConfigReader"/>), because the two must not fill the same cache at
/// the same time.
/// </summary>
/// <remarks>
/// <para>
/// Why: a built-in extraction the decorator did not count, for example one that started while the plugin was switched
/// off, can overlap a run of the plugin. With an ffmpeg that is safe: it creates its outputs under their final names
/// when it starts, so a later rename by the plugin replaces those files, and ffmpeg goes on writing into the replaced
/// ones (on Windows the rename fails and the plugin gives up). The wrapper does not: it writes
/// <c>&lt;output&gt;.fastsub-tmp</c>, renames at the end, and on any failure, a failed rename included, starts the real
/// ffmpeg with the same arguments, which then rewrites in place files the plugin may already have committed with
/// valid sidecars. The plugin's own temporary files have a suffix of their own (<see cref="ShellLimits.TempSuffix"/>),
/// so the two share no temporary name, but that does not prevent the late start of the real ffmpeg. So the plugin
/// steps aside, as it does wherever it is in doubt.
/// </para>
/// <para>
/// How the wrapper is recognised: its executable holds the ASCII text of its temporary suffix
/// (<see cref="ShellLimits.WrapperTempSuffix"/>); an ffmpeg does not. At most <see cref="MaxBytesExamined"/> bytes are
/// read (the wrapper is under 2 MB; a statically linked ffmpeg can exceed 100 MB and is not read to its end). A
/// wrapper hidden behind a script that does not hold that text is not recognised, so this check does not make it safe
/// to install both.
/// </para>
/// <para>
/// Cost: the file is read once per path. The answer for a path is kept for the life of the decorator, as the server
/// keeps what it found out about its ffmpeg at start-up; a cached answer costs one property read and one string
/// comparison and no system call. A program that could not be read is looked at again after
/// <see cref="ShellLimits.ConfigRetryHoldOff"/>. Nothing here throws, and no lock is held during the read: two
/// requests that arrive together may both read the file, with the same result.
/// </para>
/// </remarks>
internal sealed class ServerFfmpeg
{
    /// <summary>The wrapper's mark is looked for in this many bytes from the start of the program file.</summary>
    internal const int MaxBytesExamined = 16 * 1024 * 1024;

    private const int ChunkBytes = 64 * 1024;

    private static readonly byte[] s_mark = Encoding.ASCII.GetBytes(ShellLimits.WrapperTempSuffix);

    private readonly Func<string?> _path;
    private readonly ShellLimits _limits;
    private readonly Func<string, Stream> _open;
    private Answer? _last;

    /// <param name="path">Production: <c>() => mediaEncoder.EncoderPath</c>. Empty until the server has validated its ffmpeg (<c>ApplicationHost.RunStartupTasksAsync</c>).</param>
    /// <param name="open">Opens the program file for reading. null: the real file system.</param>
    public ServerFfmpeg(Func<string?> path, ShellLimits limits, Func<string, Stream>? open = null)
    {
        _path = path;
        _limits = limits;
        _open = open ?? OpenShared;
    }

    /// <summary>The kind of the server's ffmpeg, the path it was asked for by, and for <see cref="ServerFfmpegKind.Unknown"/> why nothing is known.</summary>
    public ServerFfmpegKind Examine(out string path, out string detail)
    {
        string? current;
        try
        {
            current = _path();
        }
        catch (Exception ex)
        {
            path = string.Empty;
            detail = "the server did not name its ffmpeg: " + ex.GetType().Name;
            return ServerFfmpegKind.Unknown;
        }

        if (string.IsNullOrWhiteSpace(current))
        {
            // Not validated yet, or validation is switched off (FFmpeg:novalidation). The built-in starts
            // Process { FileName = EncoderPath } and fails with that: no program, wrapper or not, can be at work.
            path = string.Empty;
            detail = string.Empty;
            return ServerFfmpegKind.None;
        }

        path = current;
        Answer? last = Volatile.Read(ref _last);
        if (last is not null
            && string.Equals(last.Path, current, StringComparison.Ordinal)
            && (last.Kind != ServerFfmpegKind.Unknown || _limits.Now() < last.RetryAt))
        {
            detail = last.Detail;
            return last.Kind;
        }

        ServerFfmpegKind kind;
        try
        {
            string? file = Resolve(current, Environment.ProcessPath, Directory.GetCurrentDirectory(), Environment.GetEnvironmentVariable("PATH"));
            if (file is null)
            {
                kind = ServerFfmpegKind.Unknown;
                detail = "no such program was found";
            }
            else
            {
                using Stream stream = _open(file);
                kind = HoldsMark(stream) ? ServerFfmpegKind.Wrapper : ServerFfmpegKind.Plain;
                detail = string.Empty;
            }
        }
        catch (Exception ex)
        {
            kind = ServerFfmpegKind.Unknown;
            detail = LogText.Exception(ex);
        }

        long retryAt = kind == ServerFfmpegKind.Unknown ? _limits.Now() + ShellLimits.ToMilliseconds(_limits.ConfigRetryHoldOff) : long.MaxValue;
        Volatile.Write(ref _last, new Answer(current, kind, detail, retryAt));
        return kind;
    }

    /// <summary>
    /// The file a path names for <c>Process.Start</c> with <c>UseShellExecute = false</c>, which is how the built-in
    /// starts ffmpeg (<c>SubtitleEncoder.RunSubtitleExtractionProcess</c>): a rooted path as it is; any other first
    /// beside the server's executable, then in the current directory, then in each directory of PATH. null: nothing
    /// found.
    /// </summary>
    internal static string? Resolve(string path, string? processPath, string? currentDirectory, string? searchPath)
    {
        if (Path.IsPathRooted(path))
        {
            return path;
        }

        string? beside = string.IsNullOrEmpty(processPath) ? null : Path.GetDirectoryName(processPath);
        if (!string.IsNullOrEmpty(beside) && Candidate(beside, path, mustBeExecutable: false) is string first)
        {
            return first;
        }

        if (!string.IsNullOrEmpty(currentDirectory) && Candidate(currentDirectory, path, mustBeExecutable: false) is string second)
        {
            return second;
        }

        if (!string.IsNullOrEmpty(searchPath))
        {
            foreach (string directory in searchPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (Candidate(directory, path, mustBeExecutable: true) is string found)
                {
                    return found;
                }
            }
        }

        return null;
    }

    /// <summary>True if the first <see cref="MaxBytesExamined"/> bytes of the stream hold the wrapper's mark.</summary>
    internal static bool HoldsMark(Stream stream)
    {
        ReadOnlySpan<byte> mark = s_mark;
        byte[] buffer = new byte[ChunkBytes + mark.Length - 1];
        int carried = 0;
        long examined = 0;
        while (examined < MaxBytesExamined)
        {
            int wanted = (int)Math.Min(ChunkBytes, MaxBytesExamined - examined);
            int read = stream.Read(buffer, carried, wanted);
            if (read <= 0)
            {
                break;
            }

            examined += read;
            int filled = carried + read;
            if (buffer.AsSpan(0, filled).IndexOf(mark) >= 0)
            {
                return true;
            }

            // A mark that straddles two reads: keep the last mark.Length - 1 bytes in front of the next read.
            carried = Math.Min(mark.Length - 1, filled);
            buffer.AsSpan(filled - carried, carried).CopyTo(buffer);
        }

        return false;
    }

    private static string? Candidate(string directory, string name, bool mustBeExecutable)
    {
        string candidate = Path.Combine(directory, name);
        if (IsProgram(candidate, mustBeExecutable))
        {
            return candidate;
        }

        if (OperatingSystem.IsWindows() && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && IsProgram(candidate + ".exe", mustBeExecutable))
        {
            return candidate + ".exe";
        }

        return null;
    }

    private static bool IsProgram(string file, bool mustBeExecutable)
    {
        if (!File.Exists(file))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        if (!mustBeExecutable)
        {
            return true;
        }

        const UnixFileMode AnyExecute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        return (File.GetUnixFileMode(file) & AnyExecute) != 0;
    }

    // Read-only and shared, like the media files: nothing that runs or replaces the program is blocked by the look at it.
    private static Stream OpenShared(string file)
        => new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);

    private sealed record Answer(string Path, ServerFfmpegKind Kind, string Detail, long RetryAt);
}
