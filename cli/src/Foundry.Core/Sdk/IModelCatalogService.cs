// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Sdk;

/// <summary>
/// Catalog and lifecycle operations on locally-available models. Wraps the
/// SDK's <c>ICatalog</c> + <c>IModel</c> behind our DTO surface so callers
/// never see <c>Microsoft.AI.Foundry.Local</c> types.
/// </summary>
public interface IModelCatalogService
{
    /// <summary>
    /// Catalog models (cached and uncached), projected using the SDK-selected variant.
    /// Entries without a compatible default remain visible for inspection.
    /// Use <see cref="ListVariantsAsync(bool, CancellationToken)"/> to inspect all catalog variants.
    /// </summary>
    Task<IReadOnlyList<ModelListItem>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// All models in the catalog flattened to one row per variant. Models
    /// that report no variants contribute a single self-row so the result is
    /// never silently smaller than <see cref="ListAsync"/>.
    /// </summary>
    Task<IReadOnlyList<ModelVariantRow>> ListVariantsAsync(
        bool includeCachePath = false,
        CancellationToken cancellationToken = default);

    /// <summary>Compatibility overload for callers passing the cancellation token positionally.</summary>
    Task<IReadOnlyList<ModelVariantRow>> ListVariantsAsync(CancellationToken cancellationToken) =>
        ListVariantsAsync(includeCachePath: false, cancellationToken);

    /// <summary>Models present in the local cache.</summary>
    Task<IReadOnlyList<ModelListItem>> ListCachedAsync(
        bool includeCachePath = false,
        CancellationToken cancellationToken = default);

    /// <summary>Compatibility overload for callers passing the cancellation token positionally.</summary>
    Task<IReadOnlyList<ModelListItem>> ListCachedAsync(CancellationToken cancellationToken) =>
        ListCachedAsync(includeCachePath: false, cancellationToken);

    /// <summary>Models currently loaded into memory in the running daemon.</summary>
    Task<IReadOnlyList<ModelListItem>> ListLoadedAsync(CancellationToken cancellationToken = default);

    /// <summary>Full record for a single model. Returns <c>null</c> when not found.</summary>
    Task<ModelDetail?> GetAsync(string aliasOrId, CancellationToken cancellationToken = default);

    /// <summary>Registers caller-owned model assets in the SDK local catalog.</summary>
    Task<ModelDetail> RegisterAsync(
        string modelPath,
        string modelId,
        ModelRegistrationMetadata metadata,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Local model registration is not supported by this catalog service.");

    /// <summary>Removes a local catalog registration without deleting its model assets.</summary>
    Task UnregisterAsync(string aliasOrId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Local model unregistration is not supported by this catalog service.");

    /// <summary>Resolves the exact operation-target model ID without requiring display metadata.</summary>
    async Task<string?> ResolveModelIdAsync(string aliasOrId, CancellationToken cancellationToken = default) =>
        (await GetAsync(aliasOrId, cancellationToken).ConfigureAwait(false))?.Id;

    /// <summary>
    /// Downloads a model into the local cache. <paramref name="progress"/>
    /// receives values in [0, 100] when supplied (percentage, matching the
    /// SDK's native <c>IModel.DownloadAsync</c> contract).
    /// When <paramref name="force"/> is <c>true</c>, an already-cached model is
    /// evicted first and then re-downloaded using the same resolved SDK object
    /// to avoid stale-catalog race conditions.
    /// </summary>
    Task DownloadAsync(string aliasOrId, IProgress<double>? progress = null, bool force = false, CancellationToken cancellationToken = default);

    /// <summary>Loads a downloaded model into memory in the daemon.</summary>
    Task LoadAsync(string aliasOrId, CancellationToken cancellationToken = default);

    /// <summary>Unloads a previously-loaded model from memory.</summary>
    Task UnloadAsync(string aliasOrId, CancellationToken cancellationToken = default);

    /// <summary>Removes a model from the local cache.</summary>
    Task RemoveFromCacheAsync(string aliasOrId, CancellationToken cancellationToken = default);
}
