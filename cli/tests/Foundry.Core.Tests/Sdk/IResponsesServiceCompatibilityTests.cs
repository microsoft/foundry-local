// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Tests.Sdk;

public sealed class IResponsesServiceCompatibilityTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteResponseAsync_LegacyImplementation_DefaultsToNoOp()
    {
        IResponsesService service = new LegacyResponsesService();

        await service.DeleteResponseAsync("resp_owned");
        await using var session = await service.CreateSessionAsync("phi");

        Assert.NotNull(session);
    }

    private sealed class LegacyResponsesService : IResponsesService
    {
        public Task<IResponsesSession> CreateSessionAsync(
            string aliasOrId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IResponsesSession>(new LegacyResponsesSession());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteResponseAsync_WithCatalog_LegacyOverrideReceivesIdAndCancellation()
    {
        var legacy = new LegacyDeletingResponsesService();
        IResponsesService service = legacy;
        using var cancellation = new CancellationTokenSource();

        await service.DeleteResponseAsync("resp_owned", "local", cancellation.Token);

        Assert.Equal("resp_owned", legacy.DeletedResponseId);
        Assert.Equal(cancellation.Token, legacy.DeleteCancellationToken);
    }

    private sealed class LegacyDeletingResponsesService : IResponsesService
    {
        public string? DeletedResponseId { get; private set; }
        public CancellationToken DeleteCancellationToken { get; private set; }

        public Task<IResponsesSession> CreateSessionAsync(
            string aliasOrId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IResponsesSession>(new LegacyResponsesSession());

        public Task DeleteResponseAsync(string responseId, CancellationToken cancellationToken = default)
        {
            DeletedResponseId = responseId;
            DeleteCancellationToken = cancellationToken;
            return Task.CompletedTask;
        }
    }

    private sealed class LegacyResponsesSession : IResponsesSession
    {
        public async IAsyncEnumerable<ResponseChunk> StreamResponseAsync(
            IReadOnlyList<ResponseInputTurn> input,
            string? previousResponseId,
            ChatCompletionOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
