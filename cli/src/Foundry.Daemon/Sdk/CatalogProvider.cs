// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.AI.Foundry.Local;

namespace Foundry.Daemon.Sdk;

internal interface ICatalogProvider
{
    Task<ICatalog> GetCatalogAsync(CancellationToken cancellationToken = default);
    Task<ICatalog> GetCatalogAsync(CatalogType catalogType, CancellationToken cancellationToken = default);
}

internal sealed class CatalogProvider : ICatalogProvider
{
    private readonly IFoundryManagerFactory _managerFactory;

    public CatalogProvider(IFoundryManagerFactory managerFactory)
    {
        ArgumentNullException.ThrowIfNull(managerFactory);
        _managerFactory = managerFactory;
    }

    public async Task<ICatalog> GetCatalogAsync(CancellationToken cancellationToken = default)
        => await GetCatalogAsync(CatalogType.Public, cancellationToken).ConfigureAwait(false);

    public async Task<ICatalog> GetCatalogAsync(
        CatalogType catalogType,
        CancellationToken cancellationToken = default)
    {
        var manager = await _managerFactory.GetAsync(cancellationToken).ConfigureAwait(false);
        return await manager.GetCatalogAsync(catalogType, cancellationToken).ConfigureAwait(false);
    }
}
