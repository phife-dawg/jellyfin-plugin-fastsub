using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Jellyfin.Plugin.FastSub.Extraction;
using Jellyfin.Plugin.FastSub.Shell;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.FastSub;

/// <summary>
/// Replaces the server's <c>ISubtitleEncoder</c> registration with a decorator around the original one
/// (<see cref="FastSubtitleEncoder"/>).
/// </summary>
/// <remarks>
/// How the host uses this type: it is found by reflection over the plugin assembly's exported
/// concrete types and created with <c>Activator.CreateInstance</c> (<c>PluginManager.RegisterServices</c>), so it must
/// be public with a public parameterless constructor. It is called right after the host's own registrations, on the
/// same collection, before the container is built (<c>ApplicationHost.Init</c>).
///
/// Rules:
/// - it never throws (the server marks a plugin whose registrator throws as Malfunctioned);
/// - it fails open: unless every precondition holds, the collection is left untouched and the plugin is inert until
///   the next start;
/// - the only change it ever makes is one in-place assignment of the descriptor at its existing index, so
///   ISubtitleEncoder is never missing from the collection and no un-decorated descriptor is left behind;
/// - no hosted service and nothing else is registered.
/// </remarks>
public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ServiceRegistrator"/> class.
    /// </summary>
    public ServiceRegistrator()
    {
    }

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        try
        {
            // Recorded here, not inside Apply: if Apply cannot even be compiled (a server type or member it names is
            // missing), the start-up line must still say that the registrator was called and why it did nothing.
            StartupFacts.RegistratorRan();
            Apply(serviceCollection, applicationHost);
        }
        catch (Exception ex)
        {
            try
            {
                StartupFacts.RegistratorDeclined("the registrator failed (" + ex.GetType().Name + ")");
            }
            catch (Exception)
            {
                // Nothing left to do. A registrator never throws.
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Apply(IServiceCollection? services, IServerApplicationHost? applicationHost)
    {
        if (services is null)
        {
            StartupFacts.RegistratorDeclined("the service collection is missing");
            return;
        }

        StartupFacts.SetServerVersion(applicationHost?.ApplicationVersion);      // for the start-up line only

        // ---- 1. observe the collection (read-only) ----
        Type serviceType = typeof(ISubtitleEncoder);
        int plain = 0;
        int last = -1;
        int total = services.Count;
        for (int i = 0; i < total; i++)
        {
            ServiceDescriptor? descriptor = services[i];
            if (descriptor is null || descriptor.ServiceType != serviceType || descriptor.IsKeyedService)
            {
                continue;
            }

            plain++;
            last = i;
        }

        if (plain != 1)
        {
            StartupFacts.RegistratorDeclined(plain == 0
                ? "no subtitle encoder is registered"
                : "more than one subtitle encoder is registered (" + plain.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
            return;
        }

        ServiceDescriptor original = services[last];
        Type? implementationType = original.ImplementationType;
        if (original.Lifetime != ServiceLifetime.Singleton
            || implementationType is null
            || original.ImplementationFactory is not null
            || original.ImplementationInstance is not null)
        {
            StartupFacts.RegistratorDeclined("the subtitle encoder registration does not have the expected shape (another plugin may have replaced it)");
            return;
        }

        if (!string.Equals(implementationType.FullName, ShellLimits.BuiltInEncoderTypeName, StringComparison.Ordinal))
        {
            StartupFacts.RegistratorDeclined("the registered subtitle encoder is not the server's own (another plugin may have replaced it)");
            return;
        }

        if (!serviceType.IsAssignableFrom(implementationType)
            || implementationType.IsAbstract
            || implementationType.IsInterface
            || implementationType.ContainsGenericParameters)
        {
            StartupFacts.RegistratorDeclined("the registered subtitle encoder cannot be constructed as expected");
            return;
        }

        if (services.IsReadOnly)
        {
            StartupFacts.RegistratorDeclined("the service collection is read-only");
            return;
        }

        // ---- 2. the server's code (BuiltInRules replicates private rules, so the code must be one they were taken from) ----
        CacheRules? rules = Recognise(implementationType);
        if (rules is null)
        {
            return;
        }

        // ---- 3. everything FastSub uses of the server is still there ----
        if (!HasServerMembers())
        {
            return;
        }

        // ---- 4. build the replacement (nothing is modified yet) ----
        var factory = new DecoratorFactory(implementationType, rules);
        var replacement = new ServiceDescriptor(serviceType, factory.Create, ServiceLifetime.Singleton);

        // ---- 5. the one mutation: same index, same service type, same lifetime ----
        services[last] = replacement;
        StartupFacts.Replaced(rules.Name);
    }

    /// <summary>The rules for the code of the running server, or null, with the reason recorded, if there are none.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static CacheRules? Recognise(Type encoderType)
    {
        string fingerprint;
        try
        {
            fingerprint = ServerCode.Fingerprint(encoderType);
        }
        catch (Exception ex)
        {
            StartupFacts.RegistratorDeclined("the server's subtitle code could not be examined (" + ex.GetType().Name + ")");
            return null;
        }

        CacheRules? rules = CacheRules.Find(fingerprint);
        if (rules is null)
        {
            StartupFacts.RegistratorDeclined("this version of FastSub does not know the subtitle code of this Jellyfin (server "
                + (StartupFacts.ServerVersion ?? "unknown") + ", code " + fingerprint + "); a newer FastSub may");
        }

        return rules;
    }

    /// <summary>False, with the reason recorded, if a public part of the server FastSub uses is no longer as it was when FastSub was compiled.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool HasServerMembers()
    {
        try
        {
            ServerMembers.Require();
            return true;
        }
        catch (Exception ex)
        {
            StartupFacts.RegistratorDeclined("this version of FastSub does not fit this Jellyfin (server " + (StartupFacts.ServerVersion ?? "unknown") + ", " + LogText.Exception(ex) + "); a newer FastSub may");
            return false;
        }
    }
}

/// <summary>
/// The factory behind the replacement descriptor. Builds the original implementation the way the container would
/// have, then wraps it.
/// </summary>
/// <remarks>
/// <para>
/// Singleton semantics: for a Singleton descriptor the container calls a factory at most once per container, under
/// a lock, captures the result for disposal and returns the same object to every consumer. So exactly one built-in
/// encoder, with its one private lock pool, exists per container, and the decorator, which the container now captures
/// in its place, disposes it exactly once.
/// </para>
/// <para>
/// Failure handling: this factory runs at resolve time, outside the plugin manager's try/catch, during server
/// start-up. An exception that escapes it stops the server from starting. Creating the original can throw only what
/// the container would have thrown without the plugin, and that is not caught. Everything the plugin adds is in
/// <see cref="Wrap"/>, which is never inlined: if a server type or member it needs is missing, the failure is raised
/// where <see cref="Create"/> calls it, inside the try block, and the bare built-in is returned.
/// <see cref="Create"/> itself therefore refers to nothing but the framework, the dependency-injection helper it
/// needs for the original, and members of this class.
/// </para>
/// </remarks>
internal sealed class DecoratorFactory
{
    private static string? s_wrapFailure;
    private readonly Type _originalImplementationType;
    private readonly object _rules;     // a CacheRules; not typed as one, for the reason given above

    public DecoratorFactory(Type originalImplementationType, CacheRules rules)
    {
        _originalImplementationType = originalImplementationType;
        _rules = rules;
    }

    /// <summary>The type name of the exception that made the factory return the bare built-in, or null.</summary>
    internal static string? WrapFailure => Volatile.Read(ref s_wrapFailure);

    public object Create(IServiceProvider serviceProvider)
    {
        // An exception here is what the container would have thrown without the plugin. It is not caught.
        object inner = ActivatorUtilities.CreateInstance(serviceProvider, _originalImplementationType);
        try
        {
            return Wrap(inner, serviceProvider, _rules);
        }
        catch (Exception ex)
        {
            // The bare built-in; the container disposes it as before.
            s_wrapFailure = ex.GetType().Name;
            return inner;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object Wrap(object inner, IServiceProvider serviceProvider, object rules)
    {
        // The five services are constructor parameters of the built-in SubtitleEncoder itself, so they exist once the
        // inner has been built and asking for them cannot introduce a dependency cycle.
        IMediaSourceManager mediaSources = serviceProvider.GetService<IMediaSourceManager>() ?? throw new InvalidOperationException("IMediaSourceManager is not registered");
        IPathManager paths = serviceProvider.GetService<IPathManager>() ?? throw new InvalidOperationException("IPathManager is not registered");
        IFileSystem fileSystem = serviceProvider.GetService<IFileSystem>() ?? throw new InvalidOperationException("IFileSystem is not registered");
        IServerConfigurationManager serverConfig = serviceProvider.GetService<IServerConfigurationManager>() ?? throw new InvalidOperationException("IServerConfigurationManager is not registered");

        // The media encoder is the same object the built-in takes the path of its ffmpeg from. The decorator only ever
        // reads its EncoderPath, and not here: at this point the server has not validated its ffmpeg yet.
        IMediaEncoder mediaEncoder = serviceProvider.GetService<IMediaEncoder>() ?? throw new InvalidOperationException("IMediaEncoder is not registered");

        ILogger logger = NullLogger.Instance;
        try
        {
            logger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger(FallbackLog.Category) ?? NullLogger.Instance;
        }
        catch (Exception)
        {
            // No logger is no reason not to work.
        }

        ShellLimits limits = ShellLimits.CreateDefault();
        var extractor = new MatroskaSubtitleExtractor(new SemaphoreSlim(limits.MaxHeavyRuns, limits.MaxHeavyRuns));
        var decorator = new FastSubtitleEncoder((ISubtitleEncoder)inner, mediaSources, paths, fileSystem, serverConfig, logger, extractor, limits, mediaEncoder, (CacheRules)rules);
        StartupFacts.Wrapped();
        return decorator;
    }
}

/// <summary>
/// What the registrator and the factory did, for the one line the <see cref="Plugin"/> constructor logs: neither of
/// the two has a logger. Static: one set of facts per plugin load context.
/// </summary>
internal static class StartupFacts
{
    private static int s_registratorRan;
    private static int s_replaced;
    private static int s_wrapped;
    private static int s_logged;
    private static string? s_declined;
    private static string? s_serverVersion;
    private static string? s_rules;

    internal static bool HasRegistratorRun => Volatile.Read(ref s_registratorRan) != 0;

    internal static bool IsReplaced => Volatile.Read(ref s_replaced) != 0;

    internal static bool IsWrapped => Volatile.Read(ref s_wrapped) != 0;

    internal static string? DeclinedReason => Volatile.Read(ref s_declined);

    internal static string? ServerVersion => Volatile.Read(ref s_serverVersion);

    internal static void RegistratorRan() => Volatile.Write(ref s_registratorRan, 1);

    internal static void Replaced(string rules)
    {
        Volatile.Write(ref s_rules, rules);
        Volatile.Write(ref s_replaced, 1);
    }

    internal static void Wrapped() => Volatile.Write(ref s_wrapped, 1);

    internal static void RegistratorDeclined(string reason) => Volatile.Write(ref s_declined, reason);

    internal static void SetServerVersion(Version? version) => Volatile.Write(ref s_serverVersion, version?.ToString());

    /// <summary>The startup line: whether it is a Warning, and its text.</summary>
    internal static (bool Warning, string Message) Describe(bool testedPlatform)
    {
        string server = (ServerVersion ?? "unknown") + ", subtitle rules " + (Volatile.Read(ref s_rules) ?? "unknown");
        string? wrapFailure = DecoratorFactory.WrapFailure;
        if (wrapFailure is not null)
        {
            return (true, "FastSub inactive: wrapping failed (" + wrapFailure + ")");
        }

        if (!HasRegistratorRun)
        {
            return (true, "FastSub inactive: the service registrator was not called");
        }

        if (!IsReplaced)
        {
            return (true, "FastSub inactive: " + (DeclinedReason ?? "the subtitle encoder registration was left untouched"));
        }

        if (!IsWrapped)
        {
            // Replaced, but nobody has resolved the encoder yet. Cannot happen on the server: its
            // ApplicationHost.InitializeServices resolves the encoder before it creates the plugins.
            return (true, "FastSub registered (server " + server + "), but the subtitle encoder has not been created yet");
        }

        if (!testedPlatform)
        {
            return (true, "FastSub active (server " + server + ") on an untested platform (" + LogText.Clean(RuntimeInformation.OSDescription)
                + "); it stays off there unless \"Enable on untested platforms\" is turned on, and failures there fall back to the built-in extraction");
        }

        return (false, "FastSub active (server " + server + ")");
    }

    /// <summary>Logs the startup line, once per load context. Never throws.</summary>
    internal static void LogOnce(ILogger? logger)
    {
        try
        {
            if (logger is null || Interlocked.Exchange(ref s_logged, 1) != 0)
            {
                return;
            }

            (bool warning, string message) = Describe(OperatingSystem.IsLinux());
            // The whole line is the plugin's own text; the only outside parts are version numbers, exception type names, one
            // exception message and the OS description (the last two cleaned). ":l" keeps Serilog from putting it in quotes; it means nothing to other loggers.
            if (warning)
            {
                logger.LogWarning("{Message:l}", message);
            }
            else
            {
                logger.LogInformation("{Message:l}", message);
            }
        }
        catch (Exception)
        {
            // one log line; never worth an exception
        }
    }
}
