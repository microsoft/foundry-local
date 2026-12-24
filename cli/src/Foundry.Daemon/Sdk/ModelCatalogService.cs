// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.AI.Foundry.Local;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundry.Daemon.Sdk;

internal sealed class ModelCatalogService : IModelCatalogService
{
    private readonly ICatalogProvider _catalogProvider;
    private readonly ILogger<ModelCatalogService> _logger;

    public ModelCatalogService(ICatalogProvider catalogProvider, ILogger<ModelCatalogService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(catalogProvider);
        _catalogProvider = catalogProvider;
        _logger = logger ?? NullLogger<ModelCatalogService>.Instance;
    }

    public async Task<IReadOnlyList<ModelListItem>> ListAsync(CancellationToken cancellationToken = default)
    {
        var catalogs = await GetCatalogsAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<ModelListItem>();
        foreach (var (catalog, catalogType) in catalogs)
        {
            var models = await catalog.ListModelsAsync(cancellationToken).ConfigureAwait(false) ?? [];
            var cachedIds = await GetCachedIdSetAsync(catalog, cancellationToken).ConfigureAwait(false);
            foreach (var model in models)
            {
                result.Add(await ToListItemAsync(model, cachedIds, catalogType, catalogType == CatalogType.Local, cancellationToken).ConfigureAwait(false));
            }
        }
        return result;
    }

    public async Task<IReadOnlyList<ModelVariantRow>> ListVariantsAsync(
        bool includeCachePath = false,
        CancellationToken cancellationToken = default)
    {
        var catalogs = await GetCatalogsAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<ModelVariantRow>();
        foreach (var (catalog, catalogType) in catalogs)
        {
            var models = await catalog.ListModelsAsync(cancellationToken).ConfigureAwait(false) ?? [];
            var cachedIds = await GetCachedIdSetAsync(catalog, cancellationToken).ConfigureAwait(false);
            foreach (var model in models)
            {
                var rows = await ModelMapper.ToVariantRowsAsync(
                    model,
                    includeCachePath,
                    cancellationToken,
                    cachedIds,
                    _logger).ConfigureAwait(false);
                result.AddRange(catalogType == CatalogType.Local ? rows.Select(ToLocalVariantRow) : rows);
            }
        }
        return result;
    }

    public async Task<IReadOnlyList<ModelListItem>> ListCachedAsync(
        bool includeCachePath = false,
        CancellationToken cancellationToken = default)
    {
        var catalogs = await GetCatalogsAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<ModelListItem>();
        foreach (var (catalog, catalogType) in catalogs)
        {
            // Reuse each catalog's authoritative response for cache membership.
            var models = await catalog.GetCachedModelsAsync(cancellationToken).ConfigureAwait(false) ?? [];
            var cachedIds = BuildCachedIdSet(models);
            foreach (var model in models)
            {
                result.Add(await ToListItemAsync(
                    model, cachedIds, catalogType, includeCachePath, cancellationToken).ConfigureAwait(false));
            }
        }
        return result;
    }

    public async Task<IReadOnlyList<ModelListItem>> ListLoadedAsync(CancellationToken cancellationToken = default)
    {
        var catalogs = await GetCatalogsAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<ModelListItem>();
        foreach (var (catalog, catalogType) in catalogs)
        {
            var models = await catalog.GetLoadedModelsAsync(cancellationToken).ConfigureAwait(false) ?? [];
            var cachedIds = await GetCachedIdSetAsync(catalog, cancellationToken).ConfigureAwait(false);
            foreach (var model in models)
            {
                result.Add(await ToListItemAsync(model, cachedIds, catalogType, catalogType == CatalogType.Local, cancellationToken).ConfigureAwait(false));
            }
        }
        return result;
    }

    public async Task<ModelDetail?> GetAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        var (catalog, model, catalogType) = await ResolveModelWithSourceAsync(_catalogProvider, aliasOrId, cancellationToken).ConfigureAwait(false);
        if (model is null)
        {
            return null;
        }
        var cachedIds = await GetCachedIdSetAsync(catalog!, cancellationToken).ConfigureAwait(false);
        var detail = ModelMapper.ToDetail(model, cachedIds);
        return catalogType == CatalogType.Local
            ? ToLocalDetail(detail, await ModelMapper.TryGetPathAsync(model, _logger, cancellationToken).ConfigureAwait(false))
            : detail;
    }

    public async Task<ModelDetail> RegisterAsync(
        string modelPath,
        string modelId,
        ModelRegistrationMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrWhiteSpace(metadata.Task);

        var publicCatalog = await _catalogProvider
            .GetCatalogAsync(CatalogType.Public, cancellationToken)
            .ConfigureAwait(false);
        var alias = DeriveLocalAlias(modelId);
        foreach (var lookup in new[] { alias, modelId })
        {
            if (await ResolveModelAsync(publicCatalog, lookup, cancellationToken).ConfigureAwait(false) is not null)
            {
                throw new FoundryException(
                    ErrorCode.InvalidArgument,
                    $"Cannot register local model '{modelId}': '{lookup}' conflicts with the Public Catalog.",
                    "Register the model with a distinct local model name that does not match the Public Catalog.");
            }
        }

        var sdkMetadata = new ModelInfoBuilder()
            .SetStringProperty(ModelInfoPropertyKeys.Task, metadata.Task);
        if (!string.IsNullOrWhiteSpace(metadata.DisplayName))
        {
            sdkMetadata.SetStringProperty(ModelInfoPropertyKeys.DisplayName, metadata.DisplayName);
        }
        if (!string.IsNullOrWhiteSpace(metadata.DeviceType))
        {
            sdkMetadata.SetStringProperty(ModelInfoPropertyKeys.DeviceType, metadata.DeviceType);
        }
        if (!string.IsNullOrWhiteSpace(metadata.ExecutionProvider))
        {
            sdkMetadata.SetStringProperty(ModelInfoPropertyKeys.ExecutionProvider, metadata.ExecutionProvider);
        }
        if (metadata.ContextLength is not null)
        {
            sdkMetadata.SetIntProperty(ModelInfoPropertyKeys.ContextLength, metadata.ContextLength.Value);
        }
        if (metadata.SupportsToolCalling is { } supportsToolCalling)
        {
            sdkMetadata.SetIntProperty(ModelInfoPropertyKeys.SupportsToolCalling, supportsToolCalling ? 1 : 0);
        }
        if (metadata.SupportsReasoning is { } supportsReasoning)
        {
            sdkMetadata.SetIntProperty(ModelInfoPropertyKeys.SupportsReasoning, supportsReasoning ? 1 : 0);
        }

        var catalog = await _catalogProvider
            .GetCatalogAsync(CatalogType.Local, cancellationToken)
            .ConfigureAwait(false);
        var model = await catalog
            .RegisterModelAsync(modelPath, modelId, sdkMetadata, cancellationToken)
            .ConfigureAwait(false);
        var cachedIds = await GetCachedIdSetAsync(catalog, cancellationToken).ConfigureAwait(false);
        return ToLocalDetail(ModelMapper.ToDetail(model, cachedIds), modelPath);
    }

    public async Task UnregisterAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        var catalog = await _catalogProvider
            .GetCatalogAsync(CatalogType.Local, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await catalog.UnregisterModelAsync(aliasOrId, cancellationToken).ConfigureAwait(false);
        }
        catch (FoundryLocalException exception) when (
            exception.ErrorCode is FoundryLocalErrorCode.InvalidArgument or FoundryLocalErrorCode.InvalidUsage)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Cannot unregister local model '{aliasOrId}': {exception.Message}",
                $"If the local model is loaded, run foundry server stop (this interrupts other active sessions), " +
                $"then foundry model unregister \"{aliasOrId}\" using the exact local model ID, not its alias. " +
                "Then re-register the same folder with a distinct local model name if it conflicts with the Public Catalog.",
                exception);
        }
    }

    public async Task<string?> ResolveModelIdAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        var (_, model) = await ResolveModelAsync(_catalogProvider, aliasOrId, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(model?.Id) ? null : model.Id;
    }

    public async Task DownloadAsync(
        string aliasOrId,
        IProgress<double>? progress = null,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        var model = await ResolvePublicCacheModelAsync(aliasOrId, cancellationToken).ConfigureAwait(false);

        // Use the authoritative IsCachedAsync check (hits daemon) rather than
        // the stale Info.Cached snapshot — otherwise `--force` may decline to
        // evict a model that was downloaded since the catalog snapshot.
        if (force && await model.IsCachedAsync(cancellationToken).ConfigureAwait(false))
        {
            await model.RemoveFromCacheAsync(cancellationToken).ConfigureAwait(false);
        }

        Action<float>? sdkProgress = progress is null ? null : p => progress.Report(p);
        await model.DownloadAsync(sdkProgress, cancellationToken).ConfigureAwait(false);
    }

    public async Task LoadAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        var model = await ResolveAsync(aliasOrId, cancellationToken).ConfigureAwait(false);
        await model.LoadAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UnloadAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        var model = await ResolveAsync(aliasOrId, cancellationToken).ConfigureAwait(false);
        await model.UnloadAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveFromCacheAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        var model = await ResolvePublicCacheModelAsync(aliasOrId, cancellationToken).ConfigureAwait(false);
        await model.RemoveFromCacheAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<IModel> ResolvePublicCacheModelAsync(string aliasOrId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        var (_, model, catalogType) = await ResolveModelWithSourceAsync(_catalogProvider, aliasOrId, cancellationToken).ConfigureAwait(false);
        if (model is null)
        {
            throw new Foundry.Core.Errors.ModelNotFoundException(aliasOrId);
        }
        if (catalogType == CatalogType.Local)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Local model '{model.Id}' is registered from a local folder and cannot be downloaded or removed from the cache.",
                $"Use foundry model unregister \"{model.Id}\" to remove the local registration; this does not delete the model folder.");
        }
        return model;
    }

    private static async Task<HashSet<string>> GetCachedIdSetAsync(
        ICatalog catalog,
        CancellationToken cancellationToken)
    {
        var cached = await catalog.GetCachedModelsAsync(cancellationToken).ConfigureAwait(false) ?? [];
        return BuildCachedIdSet(cached);
    }

    private static HashSet<string> BuildCachedIdSet(IReadOnlyList<IModel> cachedModels)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in cachedModels)
        {
            set.Add(model.Id);
        }
        return set;
    }

    private async Task<IModel> ResolveAsync(string aliasOrId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        var (_, model) = await ResolveModelAsync(_catalogProvider, aliasOrId, cancellationToken).ConfigureAwait(false);
        return model
            ?? throw new Foundry.Core.Errors.ModelNotFoundException(aliasOrId);
    }

    internal static async Task<(ICatalog? Catalog, IModel? Model)> ResolveModelAsync(
        ICatalogProvider catalogProvider,
        string aliasOrId,
        CancellationToken cancellationToken)
    {
        var (catalog, model, _) = await ResolveModelWithSourceAsync(catalogProvider, aliasOrId, cancellationToken).ConfigureAwait(false);
        return (catalog, model);
    }

    private static async Task<(ICatalog? Catalog, IModel? Model, CatalogType CatalogType)> ResolveModelWithSourceAsync(
        ICatalogProvider catalogProvider,
        string aliasOrId,
        CancellationToken cancellationToken)
    {
        (ICatalog? Catalog, IModel? Model, CatalogType CatalogType) resolution = (null, null, CatalogType.Public);
        foreach (var catalogType in new[] { CatalogType.Public, CatalogType.Local })
        {
            var catalog = await catalogProvider.GetCatalogAsync(catalogType, cancellationToken).ConfigureAwait(false);
            var model = await ResolveModelAsync(catalog, aliasOrId, cancellationToken).ConfigureAwait(false);
            if (model is not null)
            {
                if (resolution.Model is not null)
                {
                    throw new FoundryException(
                        ErrorCode.InvalidArgument,
                        $"Model lookup '{aliasOrId}' is ambiguous: it matches both the Public Catalog and Local Catalog.",
                        $"Run foundry server stop (this interrupts other active sessions), then foundry model unregister \"{model.Id}\", " +
                        "then re-register the same folder with a distinct local model name that does not match the Public Catalog. " +
                        "Use the exact local model ID shown here, not its alias, to preserve sibling registrations.");
                }
                resolution = (catalog, model, catalogType);
            }
        }
        return resolution;
    }

    internal static async Task<IModel?> ResolveModelAsync(
        ICatalog catalog,
        string aliasOrId,
        CancellationToken cancellationToken)
    {
        var model = await catalog.GetModelAsync(aliasOrId, cancellationToken).ConfigureAwait(false);
        if (model is not null)
        {
            return model;
        }

        var variant = await catalog.GetModelVariantAsync(aliasOrId, cancellationToken).ConfigureAwait(false);
        if (variant is not null)
        {
            return variant;
        }

        if (HasNumericVersionSuffix(aliasOrId))
        {
            return null;
        }

        var all = await catalog.ListModelsAsync(cancellationToken).ConfigureAwait(false);
        if (all is null)
        {
            return null;
        }
        IModel? best = null;
        var bestVersion = -1;
        foreach (var parent in all)
        {
            if (parent.Variants is not { Count: > 0 } variants)
            {
                continue;
            }
            foreach (var v in variants)
            {
                if (!TryStripVersionSuffix(v.Id, out var bareId, out var version))
                {
                    continue;
                }
                if (!string.Equals(bareId, aliasOrId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (version > bestVersion)
                {
                    best = v;
                    bestVersion = version;
                }
            }
        }
        return best;
    }

    private static string DeriveLocalAlias(string modelId)
    {
        TryStripVersionSuffix(modelId, out var name, out _);
        foreach (var suffix in new[] { "-generic-cpu", "-generic-gpu", "-generic-npu" })
        {
            if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal))
            {
                return name[..^suffix.Length];
            }
        }
        return name;
    }

    internal static bool TryStripVersionSuffix(string id, out string bareId, out int version)
    {
        var idx = id.LastIndexOf(':');
        if (idx < 0)
        {
            bareId = id;
            version = 0;
            return true;
        }
        var suffix = id.AsSpan(idx + 1);
        if (!int.TryParse(suffix, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out version))
        {
            bareId = id;
            version = 0;
            return true;
        }
        bareId = id.Substring(0, idx);
        return true;
    }

    private static bool HasNumericVersionSuffix(string id)
    {
        var idx = id.LastIndexOf(':');
        return idx >= 0 && int.TryParse(
            id.AsSpan(idx + 1),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out _);
    }

    private async Task<ModelListItem> ToListItemAsync(
        IModel model,
        IReadOnlySet<string> cachedIds,
        CatalogType catalogType,
        bool includeCachePath,
        CancellationToken cancellationToken)
    {
        if (catalogType != CatalogType.Local)
        {
            return await ModelMapper.ToListItemAsync(
                model, includeCachePath, cancellationToken, cachedIds, _logger).ConfigureAwait(false);
        }
        var item = ModelMapper.ToListItem(model, cachedIds);
        return new ModelListItem
        {
            Alias = item.Alias,
            Id = item.Id,
            DisplayName = item.DisplayName,
            Type = item.Type,
            Device = item.Device,
            ExecutionProvider = item.ExecutionProvider,
            FileSizeMb = item.FileSizeMb,
            Cached = item.Cached,
            Loaded = item.Loaded,
            CachePath = includeCachePath
                ? await ModelMapper.TryGetPathAsync(model, _logger, cancellationToken).ConfigureAwait(false)
                : null,
            License = item.License,
            SupportsToolCalling = item.SupportsToolCalling,
            Source = "Local",
        };
    }

    private static ModelVariantRow ToLocalVariantRow(ModelVariantRow row) => new()
    {
        Alias = row.Alias,
        VariantName = row.VariantName,
        VariantId = row.VariantId,
        Type = row.Type,
        Device = row.Device,
        ExecutionProvider = row.ExecutionProvider,
        FileSizeMb = row.FileSizeMb,
        Cached = row.Cached,
        Loaded = row.Loaded,
        CachePath = row.CachePath,
        License = row.License,
        Source = "Local",
    };

    private static ModelDetail ToLocalDetail(ModelDetail detail, string? modelPath) => new()
    {
        Alias = detail.Alias,
        Id = detail.Id,
        DisplayName = detail.DisplayName,
        Type = detail.Type,
        Device = detail.Device,
        Publisher = detail.Publisher,
        License = detail.License,
        Capabilities = detail.Capabilities,
        FileSizeMb = detail.FileSizeMb,
        ContextLength = detail.ContextLength,
        SupportsToolCalling = detail.SupportsToolCalling,
        Cached = detail.Cached,
        Variants = detail.Variants,
        Source = "Local",
        ModelPath = modelPath,
    };

    private async Task<IReadOnlyList<(ICatalog Catalog, CatalogType CatalogType)>> GetCatalogsAsync(CancellationToken cancellationToken) =>
    [
        (await _catalogProvider.GetCatalogAsync(CatalogType.Public, cancellationToken).ConfigureAwait(false), CatalogType.Public),
        (await _catalogProvider.GetCatalogAsync(CatalogType.Local, cancellationToken).ConfigureAwait(false), CatalogType.Local),
    ];
}
