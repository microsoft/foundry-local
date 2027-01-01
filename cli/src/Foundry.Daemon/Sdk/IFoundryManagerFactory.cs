// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.AI.Foundry.Local;

namespace Foundry.Daemon.Sdk;

/// <summary>
/// Internal seam for accessing the shared Foundry Local manager.
/// </summary>
internal interface IFoundryManagerFactory : IAsyncDisposable
{
    Task<FoundryLocalManager> GetAsync(CancellationToken cancellationToken = default);
}
