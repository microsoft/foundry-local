// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon;
using Foundry.Core.Sdk;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Process;
using Foundry.DaemonClient.Progress;
using Foundry.DaemonClient.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Foundry.DaemonClient;

/// <summary>
/// DI extension for the CLI-side daemon client. Production CLI wiring calls
/// this method to register the gateway, the process launcher, and the
/// <c>Ipc*</c> service implementations.
/// </summary>
/// <remarks>
/// every registration here must be side-effect free —
/// resolving any of these services from the container does NOT spawn the
/// daemon. The first daemon round-trip happens lazily inside a service
/// method when a command handler invokes it.
/// </remarks>
public static class DaemonClientServiceCollectionExtensions
{
    /// <summary>
    /// Registers the daemon-client tier on <paramref name="services"/>.
    /// Transport, gateway, and process-launch services use
    /// <see cref="ServiceCollectionDescriptorExtensions.TryAddSingleton{TService}(IServiceCollection)"/>
    /// so earlier test overrides retain priority. SDK-facing abstractions use
    /// <see cref="ServiceCollectionDescriptorExtensions.Replace(IServiceCollection, ServiceDescriptor)"/>
    /// so production composition always routes catalog, chat, and server
    /// operations through the daemon client.
    /// </summary>
    public static IServiceCollection AddFoundryDaemonClient(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // ---- Transport -----------------------------------------------------
        // Production connector lives in Foundry.DaemonClient.Gateway and
        // opens the named-pipe / UDS, performs the handshake, and returns
        // null for "not listening" so the gateway drives the spawn flow.
        services.TryAddSingleton<IIpcClientConnector, IpcClientConnector>();

        // ---- Address / lock providers -----------------------------------
        services.TryAddSingleton<IDaemonAddressProvider, DefaultDaemonAddressProvider>();
        services.TryAddSingleton<IDaemonSpawnLock, DaemonSpawnLock>();

        // ---- Process launcher --------------------------------------------
        services.TryAddSingleton<IProcessLauncher, SystemProcessLauncher>();
        services.TryAddSingleton(sp => new DaemonProcessLauncher(sp.GetRequiredService<IProcessLauncher>()));
        services.TryAddSingleton<IDaemonProcessMonitor, SystemDaemonProcessMonitor>();

        // ---- Gateway options + gateway -----------------------------------
        services.TryAddSingleton(_ => new DaemonGatewayOptions());
        services.TryAddSingleton<IFoundryDaemonGateway, DaemonGateway>();
        services.TryAddSingleton<IDaemonStartupProgressReporter, NullDaemonStartupProgressReporter>();

        // ---- IPC service implementations. Use Replace so test overrides or
        //      transitional in-process registrations cannot shadow the
        //      daemon-client services in production composition.
        services.Replace(ServiceDescriptor.Singleton<IModelCatalogService, IpcModelCatalogService>());
        services.Replace(ServiceDescriptor.Singleton<IChatService, IpcChatService>());
        services.Replace(ServiceDescriptor.Singleton<IEmbeddingService, IpcEmbeddingService>());
        services.Replace(ServiceDescriptor.Singleton<IPredictiveService, IpcPredictiveService>());
        services.Replace(ServiceDescriptor.Singleton<IResponsesService, IpcResponsesService>());
        services.Replace(ServiceDescriptor.Singleton<IServerService, IpcServerService>());
        services.Replace(ServiceDescriptor.Singleton<IAudioService, IpcAudioService>());

        return services;
    }
}
