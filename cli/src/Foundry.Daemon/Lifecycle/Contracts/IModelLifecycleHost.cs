// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

/// <summary>
/// Lifecycle abstraction for loaded model cleanup.
/// </summary>

namespace Foundry.Daemon.Lifecycle.Contracts;

/// <summary>
/// Releases daemon-owned sessions before disposing the SDK manager.
/// </summary>
internal interface IModelLifecycleHost
{
    Task DrainSessionsAsync(CancellationToken cancellationToken = default);
}
