using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.FastSub.Configuration;

/// <summary>
/// The plugin's four settings. Stored by the server as XML in
/// <c>plugins/configurations/Jellyfin.Plugin.FastSub.xml</c>. The limits in <c>Shell/ShellLimits.cs</c> are not
/// settings.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether fast extraction is on. false: every call goes straight to the
    /// built-in encoder.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether tracks that have no statistics tags to verify against are extracted
    /// too. Off by default: such files are left to the built-in ffmpeg method.
    /// </summary>
    public bool AllowUnverified { get; set; } = false;

    /// <summary>
    /// Gets or sets the number of concurrent reads per extraction. Values outside 1..64 are clamped when read.
    /// </summary>
    public int MaxParallelReads { get; set; } = 16;

    /// <summary>
    /// Gets or sets a value indicating whether fast extraction may run on a platform it was never tested on.
    /// Linux is the only tested platform. Off by default: on any other platform the plugin does nothing.
    /// </summary>
    public bool EnableOnUntestedPlatforms { get; set; } = false;
}
