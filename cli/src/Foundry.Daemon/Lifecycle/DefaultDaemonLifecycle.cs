// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using System.Net.Http;
using Foundry.Core.Config;
using Foundry.Core.Daemon;
using Foundry.Core.Daemon.Ipc;
using Foundry.Daemon.Composition;
using Foundry.Daemon.Ipc;
using Foundry.Daemon.Lifecycle.Contracts;
using Foundry.Daemon.Lifecycle.Defaults;
using Foundry.Daemon.Logging;
using Foundry.Daemon.Sdk;
using Foundry.Daemon.Sdk.Responses;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MEL = Microsoft.Extensions.Logging;

namespace Foundry.Daemon.Lifecycle;

/// <summary>
/// Composes the production daemon lifecycle out of the state machine, file
/// logger, IPC server, discovery writer, heartbeat publisher, SDK bootstrap,
/// and model lifecycle host.
///
/// <para>
/// Sequence: build deps → register lifecycle handlers → run
/// <see cref="DaemonStartup"/> (binds IPC, runs no-op SDK init, reaches
/// Ready) → hold Ready until <paramref name="cancellationToken"/> fires
/// or the IPC or SDK HTTP endpoint requests shutdown → run
/// <see cref="DaemonShutdown"/> → return.
/// </para>
/// </summary>
internal static class DefaultDaemonLifecycle
{
    /// <summary>
    /// Production lifecycle entry point. Invoked by
    /// <see cref="DaemonHost.RunAsync(string[], CancellationToken)"/>.
    /// </summary>
    public static async Task<int> RunAsync(
        DaemonRuntimeOptions options,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(stdout);

        var level = options.Level;

        var logDir = ResolveLogDirectory();
        using var loggerProvider = new DaemonFileLoggerProvider(
            logDir,
            SystemFileSystemClock.Instance,
            ToMelLevel(level));
        var loggerFactory = new SingleProviderLoggerFactory(loggerProvider);

        var hostLogger = loggerProvider.CreateLogger("Foundry.Daemon.Host");
        if (options.PortOverride is { } port)
        {
            hostLogger.LogInformation("Daemon configured with --port {Port}.", port);
        }
        if (options.IdleTimeout is { } idle)
        {
            hostLogger.LogInformation(
                "Daemon configured with --idle-timeout {Minutes}m.",
                idle.TotalMinutes);
        }
        if (!string.IsNullOrWhiteSpace(options.CacheDirectory))
        {
            hostLogger.LogInformation("Daemon configured with --cache-directory {CacheDirectory}.", options.CacheDirectory);
        }

        var state = new DaemonStateMachine();
        using var startupEvents = new StartupEventHub(state);

        // Compose IPC server with state-gated dispatcher and lifecycle handlers
        // BEFORE invoking BindAsync — handlers must be registered before any
        // client can connect, otherwise concurrent CLI invocations during the
        // ~ms bind window would see "registered but no handler" errors.
        using var shutdownTrigger = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var stateProvider = new DaemonStateProviderAdapter(state);
        var dispatcher = new IpcDispatcher(stateProvider, loggerFactory.CreateLogger<IpcDispatcher>());

        await using var managerFactory = new FoundryManagerFactory(
            options.PortOverride ?? FoundryManagerFactory.DefaultPort,
            options.CacheDirectory,
            options.Level,
            logDir,
            loggerFactory.CreateLogger("Foundry.Core"));
        var catalogProvider = new CatalogProvider(managerFactory);
        var catalog = new ModelCatalogService(catalogProvider, loggerFactory.CreateLogger<ModelCatalogService>());
        var chat = new ChatService(catalogProvider);
        await using var embeddings = new EmbeddingService(catalog, new SdkEmbeddingBackend(catalogProvider));
        await using var predictive = new PredictiveService(catalog, new SdkPredictiveBackend(catalogProvider));
        var audioLogger = loggerProvider.CreateLogger("Foundry.Daemon.Audio");
        var audioBackend = new SdkAudioBackend(catalogProvider, audioLogger);
        await using var audio = new AudioService(audioBackend);
        var chatLogger = loggerProvider.CreateLogger("Foundry.Daemon.Chat");
        var sdk = new SdkBootstrap(
            managerFactory,
            new FoundryEpRegistrar(managerFactory),
            loggerFactory.CreateLogger<SdkBootstrap>());

        using var responsesHttpHandler = new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
        };
        using var responsesHttp = new HttpClient(responsesHttpHandler, disposeHandler: false)
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        };
        var responsesLogger = loggerProvider.CreateLogger("Foundry.Daemon.Responses");
        var responses = new ResponsesService(
            catalogProvider,
            sdk,
            new ResponsesHttpClient(responsesHttp, responsesLogger));

        LifecycleHandlerRegistration.RegisterAll(
            dispatcher,
            state,
            sdk,
            startupEvents,
            requestShutdown: () =>
            {
                try { shutdownTrigger.Cancel(); }
                catch (ObjectDisposedException) { /* shutting down already */ }
            },
            loggerFactory);
        await using var chatSessions = SdkHandlerRegistration.RegisterAll(
            dispatcher,
            catalog,
            chat,
            audio,
            responses,
            audioLogger,
            chatLogger,
            embeddings,
            predictive);

        // Fail fast at boot if any Lifecycle op lacks a handler — beats
        // surfacing a misconfiguration as a confusing client-side error.
        dispatcher.EnsureLifecycleOpsHaveHandlers();

        var address = DaemonAddress.ForCurrentUser();
        var daemonVersion = typeof(DaemonHost).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        await using var ipcServer = new IpcServer(address, dispatcher, daemonVersion, loggerFactory: loggerFactory);
        await using var ipcHost = new IpcServerHostAdapter(ipcServer);

        await using var heartbeat = new TimerHeartbeatPublisher(
            startupEvents,
            () => DaemonStateMap.ToWire(state.Current));
        var noise = new NoOpNoiseSuppressorHost();
        var discovery = new DaemonDiscoveryWriterAdapter();
        var models = new SdkModelLifecycleHost(catalog, chatSessions, audio, embeddings, predictive);

        var startupOptions = new DaemonStartupOptions
        {
            DaemonVersion = daemonVersion,
            PackageVersion = daemonVersion,
            LogFile = loggerProvider.CurrentFilePath ?? string.Empty,
            StartupEvents = startupEvents,
        };

        var startupLogger = new TypedLoggerAdapter<DaemonStartup>(loggerProvider.CreateLogger("Foundry.Daemon.Startup"));
        var shutdownLogger = new TypedLoggerAdapter<DaemonShutdown>(loggerProvider.CreateLogger("Foundry.Daemon.Shutdown"));

        var startup = new DaemonStartup(
            state, ipcHost, heartbeat, noise, sdk, discovery,
            logger: startupLogger,
            options: startupOptions);

        var shutdown = new DaemonShutdown(
            state, ipcHost, models, sdk, discovery,
            logger: shutdownLogger,
            options: new DaemonShutdownOptions
            {
                LogFlush = loggerProvider.Flush,
            });

        var startupCode = await startup.RunAsync(shutdownTrigger.Token).ConfigureAwait(false);
        if (startupCode != DaemonExitCodes.Success)
        {
            // Startup failed (or AlreadyRunning) — return immediately without
            // running shutdown; DaemonStartup did its own cleanup.
            return startupCode;
        }

        // Optional idle-timeout monitor. Activity is recorded on every
        // successful IPC dispatch via the dispatcher's activity callback;
        // when the configured quiet window elapses the monitor cancels
        // shutdownTrigger — same path as a daemon.shutdown IPC request.
        await using var idleMonitor = new IdleTimeoutMonitor(
            options.IdleTimeout,
            SystemFileSystemClock.Instance,
            onTimeout: _ =>
            {
                try { shutdownTrigger.Cancel(); }
                catch (ObjectDisposedException) { /* shutting down already */ }
                return Task.CompletedTask;
            },
            logger: loggerFactory.CreateLogger<IdleTimeoutMonitor>());

        if (idleMonitor.IsEnabled)
        {
            dispatcher.SetActivityCallback(idleMonitor.RecordIpcActivity);
            idleMonitor.Start(shutdownTrigger.Token);
        }

        // HTTP shutdown marks the SDK manager as shutting down but leaves teardown to its owner.
        int exitCode;
        try
        {
            await sdk.WaitForShutdownRequestAsync(shutdownTrigger.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (shutdownTrigger.IsCancellationRequested)
        {
            // Signal, IPC shutdown, or idle timeout.
        }
        finally
        {
            // Use a fresh token for cleanup, including when polling the SDK fails.
            using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            exitCode = await shutdown.RunAsync(shutdownCts.Token).ConfigureAwait(false);
            hostLogger.LogInformation("Shutdown sequence completed; disposing remaining daemon hosts");
        }

        return exitCode;
    }

    private static string ResolveLogDirectory()
    {
        // Mirror DefaultConfigPathProvider's logic without taking a Foundry.Core
        // dependency just for path resolution: $FOUNDRYLOCAL_HOME/logs or
        // %USERPROFILE%/.foundry/logs.
        var home = Environment.GetEnvironmentVariable(EnvironmentVariables.Home);
        if (string.IsNullOrWhiteSpace(home))
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            home = Path.Combine(userProfile, DefaultConfigPathProvider.DefaultDirectoryName);
        }
        return Path.Combine(home, "logs");
    }

    private static MEL.LogLevel ToMelLevel(LogLevel level) => level switch
    {
        LogLevel.Debug => MEL.LogLevel.Debug,
        LogLevel.Info => MEL.LogLevel.Information,
        LogLevel.Warn => MEL.LogLevel.Warning,
        LogLevel.Error => MEL.LogLevel.Error,
        _ => MEL.LogLevel.Information,
    };

    /// <summary>
    /// AOT-safe adapter that lifts a category-named <see cref="ILogger"/>
    /// returned by <see cref="DaemonFileLoggerProvider.CreateLogger"/> to the
    /// generic <see cref="ILogger{T}"/> shape expected by
    /// <see cref="DaemonStartup"/> / <see cref="DaemonShutdown"/>.
    /// No reflection — pure forwarding.
    /// </summary>
    private sealed class TypedLoggerAdapter<T> : ILogger<T>
    {
        private readonly ILogger _inner;
        public TypedLoggerAdapter(ILogger inner) => _inner = inner;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            => _inner.BeginScope(state);

        public bool IsEnabled(MEL.LogLevel logLevel) => _inner.IsEnabled(logLevel);

        public void Log<TState>(
            MEL.LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => _inner.Log(logLevel, eventId, state, exception, formatter);
    }

    /// <summary>
    /// Single-provider <see cref="ILoggerFactory"/> that lets the IPC server /
    /// dispatcher / connection handler share the file logger without paying
    /// for the Microsoft.Extensions.Logging package's default factory plumbing.
    /// </summary>
    private sealed class SingleProviderLoggerFactory : ILoggerFactory
    {
        private readonly ILoggerProvider _provider;
        public SingleProviderLoggerFactory(ILoggerProvider provider) => _provider = provider;
        public void AddProvider(ILoggerProvider provider) { /* fixed at construction */ }
        public ILogger CreateLogger(string categoryName) => _provider.CreateLogger(categoryName);
        public void Dispose() { /* provider lifetime owned by caller */ }
    }
}
