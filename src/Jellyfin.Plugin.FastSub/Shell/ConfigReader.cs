using System;
using System.Threading;
using Jellyfin.Plugin.FastSub.Configuration;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// Reads the plugin configuration on each call. Never throws. Returns Disabled, the state in which the decorator is a
/// pass-through, whenever anything is in doubt: the plugin is being uninstalled, the breaker has tripped, the plugin
/// object does not exist, the configuration cannot be read, the platform is untested and was not opted in, or the
/// program the server runs as ffmpeg is the fastsub wrapper or cannot be examined (<see cref="ServerFfmpeg"/>).
/// </summary>
internal sealed class ConfigReader
{
    private readonly Func<PluginConfiguration?> _configuration;
    private readonly Func<bool> _uninstalling;
    private readonly Func<bool> _breakerTripped;
    private readonly Action _configurationChanged;
    private readonly ShellLimits _limits;
    private readonly FallbackLog _log;
    private readonly ServerFfmpeg? _ffmpeg;
    private PluginConfiguration? _last;
    private long _holdOffUntil = long.MinValue;

    /// <param name="configuration">Returns the current configuration object, or null while the plugin object does not exist. Production: <c>Plugin.Instance?.Configuration</c>.</param>
    /// <param name="uninstalling">Production: <c>Plugin.Uninstalling</c>.</param>
    /// <param name="breakerTripped">The InternalError breaker of this decorator (<see cref="ShellLimits.InternalErrorLimit"/>).</param>
    /// <param name="configurationChanged">Called when a different configuration object is seen: clears the cached verdicts and declines.</param>
    /// <param name="ffmpeg">What the server runs as ffmpeg. null: nothing is known about it and nothing is checked (tests of other things).</param>
    public ConfigReader(Func<PluginConfiguration?> configuration, Func<bool> uninstalling, Func<bool> breakerTripped, Action configurationChanged, ShellLimits limits, FallbackLog log, ServerFfmpeg? ffmpeg = null)
    {
        _configuration = configuration;
        _uninstalling = uninstalling;
        _breakerTripped = breakerTripped;
        _configurationChanged = configurationChanged;
        _limits = limits;
        _log = log;
        _ffmpeg = ffmpeg;
    }

    /// <summary>The production source of the configuration: the plugin object, once the server has created it.</summary>
    public static PluginConfiguration? FromPlugin() => Plugin.Instance?.Configuration;

    public ShellSettings Read()
    {
        try
        {
            if (_uninstalling() || _breakerTripped())
            {
                return ShellSettings.Disabled;
            }

            // After a failed read the getter is not touched again for a while: it retries a file write each time.
            long holdOffUntil = Volatile.Read(ref _holdOffUntil);
            if (holdOffUntil != long.MinValue && _limits.Now() < holdOffUntil)
            {
                return ShellSettings.Disabled;
            }

            PluginConfiguration? config;
            try
            {
                config = _configuration();
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _holdOffUntil, _limits.Now() + ShellLimits.ToMilliseconds(_limits.ConfigRetryHoldOff));
                _log.ConfigurationUnreadable(ex);
                return ShellSettings.Disabled;
            }

            if (config is null)
            {
                return ShellSettings.Disabled;
            }

            // BasePlugin.UpdateConfiguration replaces the object, so a change is a different reference.
            if (!ReferenceEquals(config, Volatile.Read(ref _last)))
            {
                Volatile.Write(ref _last, config);
                _configurationChanged();
            }

            if (!config.Enabled)
            {
                return ShellSettings.Disabled;
            }

            if (!config.EnableOnUntestedPlatforms && !_limits.IsTestedPlatform())
            {
                _log.UntestedPlatform();
                return ShellSettings.Disabled;
            }

            // Last, so that a plugin that is switched off never looks at the program and says nothing about it.
            if (_ffmpeg is not null)
            {
                switch (_ffmpeg.Examine(out string ffmpegPath, out string ffmpegDetail))
                {
                    case ServerFfmpegKind.Wrapper:
                        _log.FfmpegIsWrapper(ffmpegPath);
                        return ShellSettings.Disabled;
                    case ServerFfmpegKind.Unknown:
                        _log.FfmpegNotExamined(ffmpegPath, ffmpegDetail);
                        return ShellSettings.Disabled;
                }
            }

            return new ShellSettings(true, config.AllowUnverified, Math.Clamp(config.MaxParallelReads, 1, 64));
        }
        catch (Exception)
        {
            return ShellSettings.Disabled;
        }
    }
}
