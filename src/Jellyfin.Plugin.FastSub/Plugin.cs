using System;
using System.Collections.Generic;
using System.Threading;
using Jellyfin.Plugin.FastSub.Configuration;
using Jellyfin.Plugin.FastSub.Shell;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.FastSub;

/// <summary>
/// The plugin object. It holds the configuration and the configuration page and does no work.
/// The work is done by the decorator that <see cref="ServiceRegistrator"/> puts around the server's subtitle encoder.
/// </summary>
/// <remarks>
/// Created by the server's plugin manager from the built container, after the registrator and, in practice, after the
/// decorator factory have run (<c>ApplicationHost.InitializeServices</c>). If the constructor throws, the server marks
/// the plugin Malfunctioned; the decorator, registered earlier, then stays a pass-through, because
/// <see cref="Instance"/> is never set.
/// </remarks>
public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    private static Plugin? s_instance;
    private static bool s_uninstalling;

    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">The application paths.</param>
    /// <param name="xmlSerializer">The XML serializer.</param>
    /// <param name="serviceProvider">The service provider; used only to obtain a logger for the one startup line.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer, IServiceProvider serviceProvider)
        : base(applicationPaths, xmlSerializer)
    {
        Volatile.Write(ref s_instance, this);
        try
        {
            ILogger? logger = serviceProvider?.GetService<ILoggerFactory>()?.CreateLogger(FallbackLog.Category);
            StartupFacts.LogOnce(logger);
        }
        catch (Exception)
        {
            // One log line. It must never fail the creation of the plugin.
        }
    }

    /// <summary>Gets the plugin object, or null while the server has not created it (or its constructor failed).</summary>
    public static Plugin? Instance => Volatile.Read(ref s_instance);

    /// <inheritdoc />
    public override string Name => "FastSub";

    /// <inheritdoc />
    public override Guid Id => new Guid("6205220b-24d5-4ef8-9ab6-34fb8cac75e8");

    /// <inheritdoc />
    public override string Description => "Extracts subtitles from Matroska files through the file's index instead of reading the whole file.";

    /// <summary>
    /// Gets a value indicating whether the server has announced that it is removing the plugin. The decorator stays
    /// registered until the restart the server asks for; from this moment it only passes calls through.
    /// </summary>
    internal static bool Uninstalling => Volatile.Read(ref s_uninstalling);

    /// <inheritdoc />
    public override void OnUninstalling()
    {
        Volatile.Write(ref s_uninstalling, true);
        base.OnUninstalling();
    }

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages() => new[]
    {
        new PluginPageInfo { Name = "FastSub", EmbeddedResourcePath = "Jellyfin.Plugin.FastSub.Configuration.config.html" },
    };
}
