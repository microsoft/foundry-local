// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk;
using Foundry.Daemon.Lifecycle.Contracts;

namespace Foundry.Daemon.Sdk;

internal sealed class SdkModelLifecycleHost : IModelLifecycleHost
{
    private readonly IModelCatalogService _catalog;
    private readonly ChatSessionRegistry _chatSessions;
    private readonly AudioService _audio;
    private readonly EmbeddingService? _embeddings;
    private readonly PredictiveService? _predictive;

    public SdkModelLifecycleHost(
        IModelCatalogService catalog,
        ChatSessionRegistry chatSessions,
        AudioService audio,
        EmbeddingService? embeddings = null,
        PredictiveService? predictive = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(chatSessions);
        ArgumentNullException.ThrowIfNull(audio);
        _catalog = catalog;
        _chatSessions = chatSessions;
        _audio = audio;
        _embeddings = embeddings;
        _predictive = predictive;
    }

    public Task DrainSessionsAsync(CancellationToken cancellationToken = default) =>
        Task.WhenAll(
            _chatSessions.CloseAllAsync(cancellationToken),
            _audio.CloseAllAsync(cancellationToken),
            _embeddings?.CloseAllAsync(cancellationToken) ?? Task.CompletedTask,
            _predictive?.CloseAllAsync(cancellationToken) ?? Task.CompletedTask);

    public async Task UnloadAllAsync(CancellationToken cancellationToken)
    {
        await DrainSessionsAsync(cancellationToken).ConfigureAwait(false);
        var loaded = await _catalog.ListLoadedAsync(cancellationToken).ConfigureAwait(false);
        foreach (var model in loaded)
        {
            var id = string.IsNullOrWhiteSpace(model.Id) ? model.Alias : model.Id;
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            await _catalog.UnloadAsync(id, cancellationToken).ConfigureAwait(false);
        }
    }
}
