using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Jellyfin.Plugin.FastSub.Extraction;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// The one function every text from outside the plugin passes through before it is logged: file names from the
/// library, details from the extractor, exception messages.
/// </summary>
internal static class LogText
{
    /// <summary>Longest text that reaches a log line from outside.</summary>
    internal const int MaxLength = 200;

    /// <summary>
    /// Every control character (below 0x20, 0x7F, the C1 range) and the two Unicode line separators become '?';
    /// the result is cut to <see cref="MaxLength"/> characters. Never throws; null becomes an empty string.
    /// </summary>
    internal static string Clean(string? text) => Clean(text, MaxLength);

    internal static string Clean(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        int length = text.Length > maxLength ? maxLength : text.Length;
        bool dirty = text.Length > maxLength;
        if (!dirty)
        {
            for (int i = 0; i < length; i++)
            {
                if (IsUnsafe(text[i]))
                {
                    dirty = true;
                    break;
                }
            }
        }

        if (!dirty)
        {
            return text;
        }

        var builder = new StringBuilder(length);
        for (int i = 0; i < length; i++)
        {
            char c = text[i];
            builder.Append(IsUnsafe(c) ? '?' : c);
        }

        return builder.ToString();
    }

    /// <summary>The file name without its directory, cleaned: the <c>{File}</c> of the log lines.</summary>
    internal static string FileName(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        string name;
        try
        {
            name = Path.GetFileName(path);
        }
        catch (Exception)
        {
            name = string.Empty;
        }

        return Clean(name);
    }

    /// <summary>Type name and cleaned message of an exception, as one piece of text.</summary>
    internal static string Exception(Exception? exception)
    {
        if (exception is null)
        {
            return string.Empty;
        }

        string message;
        try
        {
            message = exception.Message;
        }
        catch (Exception)
        {
            message = string.Empty;
        }

        return Clean(exception.GetType().Name + ": " + message);
    }

    /// <summary>The first frames of an exception's stack on one line, cleaned. For the Warning about a bug.</summary>
    internal static string Stack(Exception? exception)
    {
        string? stack;
        try
        {
            stack = exception?.StackTrace;
        }
        catch (Exception)
        {
            stack = null;
        }

        if (string.IsNullOrEmpty(stack))
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        int frames = 0;
        foreach (string line in stack.Split('\n'))
        {
            string frame = line.Trim();
            if (frame.Length == 0)
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(" <- ");
            }

            builder.Append(frame);
            if (++frames == 6)
            {
                break;
            }
        }

        return Clean(builder.ToString(), 1200);
    }

    private static bool IsUnsafe(char c) => char.IsControl(c) || c == (char)0x2028 || c == (char)0x2029;
}

/// <summary>
/// The shell's log lines. No method here throws: a logger that fails cannot affect a request.
/// </summary>
internal sealed class FallbackLog
{
    internal const string Category = "Jellyfin.Plugin.FastSub.FastSubtitleEncoder";

    private readonly ILogger _logger;
    private readonly ShellLimits _limits;
    private readonly object _sync = new object();
    private readonly Dictionary<string, long> _lastWarning = new Dictionary<string, long>(StringComparer.Ordinal);

    public FallbackLog(ILogger logger, ShellLimits limits)
    {
        _logger = logger;
        _limits = limits;
    }

    /// <summary>A fast extraction succeeded.</summary>
    public void Extracted(string? sourcePath, IExtractionOutcome outcome)
    {
        try
        {
            ExtractionStats stats = outcome.Stats;
            double readMegabytes = Math.Round(stats.BytesRead / (1024.0 * 1024.0), 1);
            _logger.LogInformation(
                "FastSub: extracted {Tracks} subtitle tracks ({Blocks} blocks, {OutBytes} bytes) from {File} in {ElapsedMs} ms; read {ReadMB:0.0} MB in {Reads} reads ({Spans} spans, {Extra} extra, {Headers} cluster headers); verified={Verified}",
                stats.Tracks,
                stats.Blocks,
                stats.BytesWritten,
                LogText.FileName(sourcePath),
                (long)stats.Elapsed.TotalMilliseconds,
                readMegabytes,
                stats.ReadCalls,
                stats.Spans,
                stats.ExtraReads,
                stats.ClusterHeaderReads,
                outcome.Verified);
        }
        catch (Exception)
        {
            // logging never affects a request
        }
    }

    /// <summary>The fast path was not taken for a local file. The caller sees to it that this is logged once per file version and reason.</summary>
    public void Fallback(string? sourcePath, string reason, string? detail)
    {
        try
        {
            // {Reason:l}: a name out of this plugin's own code; ":l" keeps Serilog from putting it in quotes.
            _logger.LogInformation(
                "FastSub: built-in extraction will be used for {File}: {Reason:l} ({Detail})",
                LogText.FileName(sourcePath),
                LogText.Clean(reason),
                LogText.Clean(detail));
        }
        catch (Exception)
        {
        }
    }

    /// <summary>A Debug line with one cleaned file name.</summary>
    public void Debug(string message, string? sourcePath)
    {
        try
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                // ":l" keeps Serilog from putting the plugin's own fixed text in quotes; it means nothing to other loggers.
                _logger.LogDebug("FastSub: {What:l} for {File}", message, LogText.FileName(sourcePath));
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// An exception caught in plugin code. At most one line per stage per WarningInterval. The exception is
    /// logged as cleaned text (type, message, first frames), never as an object: its message can contain a path
    /// taken from the library, and a file name may contain a line break.
    /// </summary>
    public void Unexpected(string stage, string? sourcePath, Exception? exception)
    {
        try
        {
            if (!ShouldWarn("stage:" + stage, _limits.WarningInterval))
            {
                return;
            }

            _logger.LogWarning(
                "FastSub: unexpected error in {Stage:l} for {File}; using built-in extraction ({Error}); stack: {Stack}",
                LogText.Clean(stage),
                LogText.FileName(sourcePath),
                LogText.Exception(exception),
                LogText.Stack(exception));
        }
        catch (Exception)
        {
        }
    }

    /// <summary>The files were written and the built-in's own rule still calls a stream stale.</summary>
    public void PostconditionFailed(string? sourcePath)
    {
        try
        {
            if (ShouldWarn("postcondition", _limits.WarningInterval))
            {
                _logger.LogWarning("FastSub: files written but not fresh for {File}; using built-in extraction", LogText.FileName(sourcePath));
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// The server replaced sidecars FastSub had written by others: it judges the cache by a rule FastSub does not know.
    /// </summary>
    public void NotAccepted(string? sourcePath)
    {
        try
        {
            if (ShouldWarn("not-accepted", _limits.WarningInterval))
            {
                _logger.LogWarning("FastSub: Jellyfin did not accept the subtitle files made for {File} and extracted them again; the file is left to the built-in extraction from now on", LogText.FileName(sourcePath));
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>The plugin configuration could not be read. At most once per ConfigRetryHoldOff.</summary>
    public void ConfigurationUnreadable(Exception? exception)
    {
        try
        {
            if (ShouldWarn("configuration", _limits.ConfigRetryHoldOff))
            {
                _logger.LogWarning(
                    "FastSub: the plugin configuration could not be read; using built-in extraction ({Error})",
                    LogText.Exception(exception));
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>The InternalError breaker tripped. The caller guarantees "once".</summary>
    public void BreakerTripped(int count)
    {
        try
        {
            _logger.LogWarning("FastSub: {Count} internal errors within an hour; fast extraction is off until the server restarts", count);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>First use on a platform other than Linux with EnableOnUntestedPlatforms off. Once.</summary>
    public void UntestedPlatform()
    {
        try
        {
            if (ShouldWarn("platform", TimeSpan.MaxValue))
            {
                _logger.LogWarning(
                    "FastSub: inactive on this platform ({OS}); it has only been tested on Linux. Turn on \"Enable on untested platforms\" in the plugin settings to use it here",
                    LogText.Clean(System.Runtime.InteropServices.RuntimeInformation.OSDescription));
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// First use while the program the server runs as ffmpeg is the fastsub wrapper (<see cref="ServerFfmpeg"/>). Once.
    /// The path is the server's own setting, which the server logs itself at start-up; it is cleaned like every text from outside.
    /// </summary>
    public void FfmpegIsWrapper(string? ffmpegPath)
    {
        try
        {
            if (ShouldWarn("ffmpeg-wrapper", TimeSpan.MaxValue))
            {
                _logger.LogWarning(
                    "FastSub: inactive while the server's ffmpeg is the fastsub wrapper ({Path}). The wrapper fills the subtitle cache itself, and the two must not run on one server: set the server's ffmpeg back to jellyfin-ffmpeg and restart it, or remove this plugin",
                    LogText.Clean(ffmpegPath));
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>The program the server runs as ffmpeg could not be found or read, so it is not known to be an ffmpeg. At most once per WarningInterval.</summary>
    public void FfmpegNotExamined(string? ffmpegPath, string? why)
    {
        try
        {
            if (ShouldWarn("ffmpeg-unknown", _limits.WarningInterval))
            {
                _logger.LogWarning(
                    "FastSub: inactive while the server's ffmpeg ({Path}) cannot be examined ({Error}); using built-in extraction",
                    LogText.Clean(ffmpegPath),
                    LogText.Clean(why));
            }
        }
        catch (Exception)
        {
        }
    }

    // True if no line with this key was logged within the interval. TimeSpan.MaxValue: once for the life of the object.
    private bool ShouldWarn(string key, TimeSpan interval)
    {
        long now = _limits.Now();
        lock (_sync)
        {
            if (_lastWarning.TryGetValue(key, out long last))
            {
                if (interval == TimeSpan.MaxValue || now - last < ShellLimits.ToMilliseconds(interval))
                {
                    return false;
                }
            }

            if (_lastWarning.Count > 256)
            {
                _lastWarning.Clear();
            }

            _lastWarning[key] = now;
            return true;
        }
    }
}
