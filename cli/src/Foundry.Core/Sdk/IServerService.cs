// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Sdk;

/// <summary>
/// Web-service lifecycle for the local Foundry daemon. Wraps
/// <c>FoundryLocalManager.StartWebServiceAsync</c> / <c>StopWebServiceAsync</c>.
/// </summary>
public interface IServerService
{
    /// <summary>Starts the daemon if not already running. Idempotent.</summary>
    /// <param name="spawnOptions">
    /// Optional CLI-supplied arguments forwarded to the daemon binary on a
    /// fresh spawn. Honoured only when this call actually spawns a new
    /// daemon — if a daemon is already listening, its existing configuration
    /// wins and these options are ignored.
    /// </param>
    Task<ServerStatus> StartAsync(DaemonSpawnOptions? spawnOptions = null, CancellationToken cancellationToken = default);

    /// <summary>Stops the daemon if running. Idempotent.</summary>
    Task StopAsync(CancellationToken cancellationToken = default);

    /// <summary>Stops the daemon if running, waits for it to exit, then starts a fresh daemon.</summary>
    Task<ServerStatus> RestartAsync(DaemonSpawnOptions? spawnOptions = null, CancellationToken cancellationToken = default);

    /// <summary>Reports the current daemon status without side effects.</summary>
    Task<ServerStatus> GetStatusAsync(CancellationToken cancellationToken = default);
}
