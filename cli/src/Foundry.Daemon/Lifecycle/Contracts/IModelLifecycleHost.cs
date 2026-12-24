// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

/// <summary>
/// Lifecycle abstraction for loaded model cleanup.
/// </summary>

namespace Foundry.Daemon.Lifecycle.Contracts;

/// <summary>
/// Daemon-side model lifecycle host. <c>DaemonShutdown</c> calls
/// <see cref="UnloadAllAsync"/> to evict all loaded models before terminating
/// the SDK web service, and <see cref="DrainSessionsAsync"/> to ensure session
/// cleanup completes before disposing the SDK manager.
/// </summary>
internal interface IModelLifecycleHost
{
    Task DrainSessionsAsync(CancellationToken cancellationToken = default);

    Task UnloadAllAsync(CancellationToken ct);
}
