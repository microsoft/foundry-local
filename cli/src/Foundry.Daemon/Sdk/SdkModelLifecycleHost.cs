// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Daemon.Lifecycle.Contracts;

namespace Foundry.Daemon.Sdk;

internal sealed class SdkModelLifecycleHost : IModelLifecycleHost
{
    private readonly ChatSessionRegistry _chatSessions;
    private readonly AudioService _audio;
    private readonly EmbeddingService? _embeddings;
    private readonly PredictiveService? _predictive;

    public SdkModelLifecycleHost(
        ChatSessionRegistry chatSessions,
        AudioService audio,
        EmbeddingService? embeddings = null,
        PredictiveService? predictive = null)
    {
        ArgumentNullException.ThrowIfNull(chatSessions);
        ArgumentNullException.ThrowIfNull(audio);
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
}
