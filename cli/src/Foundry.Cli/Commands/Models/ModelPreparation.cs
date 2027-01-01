// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Output;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Cli.Commands.Models;

internal static class ModelPreparation
{
    public static async Task EnsureCachedAndLoadedAsync(
        ServiceProvider services,
        IModelCatalogService catalog,
        ModelDetail detail,
        CancellationToken cancellationToken,
        bool showLoadingStatus = false)
    {
        if (!detail.Cached)
        {
            var totalBytes = detail.FileSizeMb is > 0
                ? (long?)detail.FileSizeMb.Value * 1024L * 1024L
                : null;
            var progressReporter = services.GetRequiredService<IModelDownloadProgressReporter>();
            await progressReporter.TrackAsync(
                detail.Id,
                totalBytes,
                progress => catalog.DownloadAsync(detail.Id, progress, force: false, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        if (showLoadingStatus)
        {
            services.GetService<IOutputRenderer>()?.RenderActionHeader("Loading", detail.Alias);
        }
        await catalog.LoadAsync(detail.Id, cancellationToken).ConfigureAwait(false);
    }
}
