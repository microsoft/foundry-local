// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Config;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Progress;

namespace Foundry.DaemonClient.Sdk;

/// <summary>
/// CLI-side <see cref="IModelCatalogService"/> backed by the daemon over IPC.
/// Each call connects via <see cref="IFoundryDaemonGateway"/>, ensures the
/// daemon is in the Ready state (every catalog/model op is SDK-backed per
///), then dispatches the appropriate op.
/// </summary>
/// <remarks>
/// <para>
/// Op id mapping:
/// <list type="bullet">
/// <item><c>catalog.list</c> — <see cref="ListAsync"/></item>
/// <item><c>catalog.list-variants</c> — <see cref="ListVariantsAsync"/></item>
/// <item><c>catalog.list-cached</c> — <see cref="ListCachedAsync"/></item>
/// <item><c>model.list-loaded</c> — <see cref="ListLoadedAsync"/></item>
/// <item><c>model.info</c> — <see cref="GetAsync"/></item>
/// <item><c>model.download</c> (streaming) — <see cref="DownloadAsync"/></item>
/// <item><c>model.load</c>, <c>model.unload</c>, <c>cache.remove</c></item>
/// </list>
/// The op ids beyond the spec list (<c>catalog.list-variants</c>,
/// <c>catalog.list-cached</c>, <c>model.list-loaded</c>, <c>cache.remove</c>)
/// are required by the existing <see cref="IModelCatalogService"/> contract
/// and are included in the daemon-side op registry.
/// </para>
/// </remarks>
internal sealed class IpcModelCatalogService : IModelCatalogService
{
    private readonly IFoundryDaemonGateway _gateway;
    private readonly IDaemonStartupProgressReporter _startupProgress;
    private readonly IConfigResolver? _config;

    public IpcModelCatalogService(
        IFoundryDaemonGateway gateway,
        IDaemonStartupProgressReporter? startupProgress = null,
        IConfigResolver? config = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _gateway = gateway;
        _startupProgress = startupProgress ?? new NullDaemonStartupProgressReporter();
        _config = config;
    }

    public async Task<IReadOnlyList<ModelListItem>> ListAsync(CancellationToken cancellationToken = default)
    {
        var client = await ConnectReadyAsync(cancellationToken).ConfigureAwait(false);
        await using (client.ConfigureAwait(false))
        {
            return await client.RequestAsync(
                IpcOps.CatalogList,
                new EmptyArgs(),
                IpcDtosJsonContext.Default.EmptyArgs,
                IpcDtosJsonContext.Default.IReadOnlyListModelListItem,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<ModelVariantRow>> ListVariantsAsync(
        bool includeCachePath = false,
        CancellationToken cancellationToken = default)
    {
        var client = await ConnectReadyAsync(cancellationToken).ConfigureAwait(false);
        await using (client.ConfigureAwait(false))
        {
            return await client.RequestAsync(
                IpcOps.CatalogListVariants,
                new CatalogListArgs(includeCachePath),
                IpcDtosJsonContext.Default.CatalogListArgs,
                IpcDtosJsonContext.Default.IReadOnlyListModelVariantRow,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<ModelListItem>> ListCachedAsync(
        bool includeCachePath = false,
        CancellationToken cancellationToken = default)
    {
        var client = await ConnectReadyAsync(cancellationToken).ConfigureAwait(false);
        await using (client.ConfigureAwait(false))
        {
            return await client.RequestAsync(
                IpcOps.CatalogListCached,
                new CatalogListArgs(includeCachePath),
                IpcDtosJsonContext.Default.CatalogListArgs,
                IpcDtosJsonContext.Default.IReadOnlyListModelListItem,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<ModelListItem>> ListLoadedAsync(CancellationToken cancellationToken = default)
    {
        var client = await ConnectReadyAsync(cancellationToken).ConfigureAwait(false);
        await using (client.ConfigureAwait(false))
        {
            return await client.RequestAsync(
                IpcOps.ModelListLoaded,
                new EmptyArgs(),
                IpcDtosJsonContext.Default.EmptyArgs,
                IpcDtosJsonContext.Default.IReadOnlyListModelListItem,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<ModelDetail?> GetAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        var client = await ConnectReadyAsync(cancellationToken).ConfigureAwait(false);
        await using (client.ConfigureAwait(false))
        {
            return await client.RequestAsync(
                IpcOps.ModelInfo,
                new ModelLookupArgs(aliasOrId),
                IpcDtosJsonContext.Default.ModelLookupArgs,
                IpcDtosJsonContext.Default.ModelDetail,
                cancellationToken).ConfigureAwait(false);
        }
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
        var client = await ConnectReadyAsync(cancellationToken).ConfigureAwait(false);
        await using (client.ConfigureAwait(false))
        {
            return await client.RequestAsync(
                IpcOps.ModelRegister,
                new ModelRegisterArgs(modelPath, modelId, metadata),
                IpcDtosJsonContext.Default.ModelRegisterArgs,
                IpcDtosJsonContext.Default.ModelDetail,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task UnregisterAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        var client = await ConnectReadyAsync(cancellationToken).ConfigureAwait(false);
        await using (client.ConfigureAwait(false))
        {
            await client.RequestAsync(
                IpcOps.ModelUnregister,
                new ModelLookupArgs(aliasOrId),
                IpcDtosJsonContext.Default.ModelLookupArgs,
                IpcDtosJsonContext.Default.EmptyArgs,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task DownloadAsync(
        string aliasOrId,
        IProgress<double>? progress = null,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        var client = await ConnectReadyAsync(cancellationToken).ConfigureAwait(false);
        await using (client.ConfigureAwait(false))
        {
            // Streaming op — daemon emits IpcProgress frames during the
            // download and a terminal IpcResponse when complete.
            var stream = client.RequestStreamAsync(
                IpcOps.ModelDownload,
                new ModelDownloadArgs(aliasOrId, force),
                IpcDtosJsonContext.Default.ModelDownloadArgs,
                cancellationToken);

            await foreach (var frame in stream.ConfigureAwait(false))
            {
                switch (frame)
                {
                    case IpcProgress p when p.Percent is double pct:
                        progress?.Report(pct);
                        break;
                    case IpcError err:
                        // Translate to a typed FoundryException so
                        // ErrorClassifier picks the correct exit code/hint
                        // (DaemonNotReady, DaemonStartupFailed, ...).
                        throw IpcErrorMapping.ToException(err);
                    case IpcResponse:
                        return;
                }
            }
        }
    }

    public async Task LoadAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        var client = await ConnectReadyAsync(cancellationToken).ConfigureAwait(false);
        await using (client.ConfigureAwait(false))
        {
            await client.RequestAsync(
                IpcOps.ModelLoad,
                new ModelLookupArgs(aliasOrId),
                IpcDtosJsonContext.Default.ModelLookupArgs,
                IpcDtosJsonContext.Default.EmptyArgs,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task UnloadAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        var client = await ConnectReadyAsync(cancellationToken).ConfigureAwait(false);
        await using (client.ConfigureAwait(false))
        {
            await client.RequestAsync(
                IpcOps.ModelUnload,
                new ModelLookupArgs(aliasOrId),
                IpcDtosJsonContext.Default.ModelLookupArgs,
                IpcDtosJsonContext.Default.EmptyArgs,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RemoveFromCacheAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        var client = await ConnectReadyAsync(cancellationToken).ConfigureAwait(false);
        await using (client.ConfigureAwait(false))
        {
            await client.RequestAsync(
                IpcOps.CacheRemove,
                new ModelLookupArgs(aliasOrId),
                IpcDtosJsonContext.Default.ModelLookupArgs,
                IpcDtosJsonContext.Default.EmptyArgs,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<IIpcClient> ConnectReadyAsync(CancellationToken ct)
        => DaemonReadyConnector.AttachAsync(
            _gateway, _startupProgress, DaemonReadyConnector.BuildSpawnOptions(_config), ct);
}
