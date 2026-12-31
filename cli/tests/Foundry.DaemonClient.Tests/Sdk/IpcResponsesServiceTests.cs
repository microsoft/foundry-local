// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Sdk;
using Foundry.DaemonClient.Tests.TestDoubles;

namespace Foundry.DaemonClient.Tests.Sdk;

public class IpcResponsesServiceTests
{
    private static readonly IReadOnlyList<ResponseInputTurn> SampleInput = new[]
    {
        new ResponseInputTurn
        {
            Role = ChatRole.User,
            Items = new[] { new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "describe" } },
        },
    };

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateSessionAsync_ReturnsSession_WithoutContactingDaemon()
    {
        var client = new FakeIpcClient();
        var gateway = new FakeFoundryDaemonGateway(client);
        var sut = new IpcResponsesService(gateway);

        await using var session = await sut.CreateSessionAsync("phi-vision");

        Assert.NotNull(session);
        Assert.Equal(0, gateway.ConnectCount);
        Assert.Equal(0, gateway.EnsureReadyCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Owned_conversation_keeps_its_connection_across_turns_and_cancellation()
    {
        var first = new FakeIpcClient { SupportsResponsesOwnership = true };
        var second = new FakeIpcClient { SupportsResponsesOwnership = true };
        var third = new FakeIpcClient { SupportsResponsesOwnership = true };
        var owner = new FakeIpcClient { SupportsResponsesOwnership = true };
        owner.EnqueueResponse<EmptyArgs, ResponsesOpenResponse>((op, _) =>
        {
            Assert.Equal(IpcOps.ResponsesOpen, op);
            return new ResponsesOpenResponse("owner");
        });
        var closeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgeClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.EnqueueResponse<ResponsesCloseArgs, EmptyArgs>(async (op, args, ct) =>
        {
            Assert.Equal(IpcOps.ResponsesClose, op);
            Assert.Equal("owner", args.OwnerId);
            closeStarted.TrySetResult();
            await acknowledgeClose.Task.WaitAsync(ct);
            return new EmptyArgs();
        });
        first.EnqueueStream<ResponsesCompleteArgs>((op, _, token) => Terminal(op, "root", token));
        second.EnqueueStream<ResponsesCompleteArgs>((op, _, token) => BlockAfterFirstToken(op, token));
        third.EnqueueStream<ResponsesCompleteArgs>((op, _, token) => Terminal(op, "child", token));

        var gateway = new FakeFoundryDaemonGateway(first);
        foreach (var client in new[] { owner, first, second, third })
        {
            gateway.TryConnectClients.Enqueue(client);
        }
        var service = new IpcResponsesService(gateway);
        await using var session = await service.CreateSessionAsync("vision");
        await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null)) { }
        using (var cancellation = new CancellationTokenSource())
        {
            await using var turn = session.StreamResponseAsync(SampleInput, "root", cancellationToken: cancellation.Token)
                .GetAsyncEnumerator();
            Assert.True(await turn.MoveNextAsync());
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await turn.MoveNextAsync());
        }
        await foreach (var _ in session.StreamResponseAsync(SampleInput, "root")) { }

        Assert.All(new[] { first, second, third }, client =>
        {
            var call = Assert.Single(client.Calls);
            Assert.Equal(IpcOps.ResponsesComplete, call.OpId);
            Assert.Equal("owner", Assert.IsType<ResponsesCompleteArgs>(call.Args).OwnerId);
            Assert.True(client.Disposed);
        });
        Assert.False(owner.Disposed);
        var disposal = session.DisposeAsync().AsTask();
        try
        {
            await closeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(disposal.IsCompleted);
            Assert.False(owner.Disposed);
        }
        finally
        {
            acknowledgeClose.TrySetResult();
            await disposal;
        }
        Assert.True(owner.Disposed);
        Assert.Equal(2, owner.Calls.Count);
        Assert.Equal(4, gateway.TryConnectCount);

        static IAsyncEnumerable<IpcMessage> Terminal(string op, string id, CancellationToken ct) =>
            FakeIpcClient.AsStream([
                FakeIpcClient.Response(op, new ResponseChunk { ResponseId = id }, IpcDtosJsonContext.Default.ResponseChunk),
            ], ct);

        static async IAsyncEnumerable<IpcMessage> BlockAfterFirstToken(
            string op, [EnumeratorCancellation] CancellationToken ct)
        {
            yield return FakeIpcClient.StreamEvent(
                op, new ResponseChunk { ContentDelta = "working" }, IpcDtosJsonContext.Default.ResponseChunk, "token");
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Owner_limit_rejection_closes_the_connection_without_opening_a_turn()
    {
        var client = new FakeIpcClient { SupportsResponsesOwnership = true };
        client.EnqueueException(IpcErrorMapping.ToException(FakeIpcClient.Error(
            IpcOps.ResponsesOpen, IpcErrorKinds.ResponsesOwnerLimit, "Owner limit reached.")));
        var gateway = new FakeFoundryDaemonGateway(client);
        var service = new IpcResponsesService(gateway);
        await using var session = await service.CreateSessionAsync("vision");

        var error = await Assert.ThrowsAsync<ServerException>(async () =>
        {
            await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null)) { }
        });

        Assert.Contains("Close or clear", error.Hint, StringComparison.Ordinal);
        Assert.True(client.Disposed);
        Assert.Equal(IpcOps.ResponsesOpen, Assert.Single(client.Calls).OpId);
        Assert.Equal(1, gateway.TryConnectCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Unit")]
    public async Task Lost_owner_requires_a_new_conversation_instead_of_retrying_the_stale_id(bool canReconnect)
    {
        var turn = new FakeIpcClient { SupportsResponsesOwnership = true };
        var owner = new FakeIpcClient { SupportsResponsesOwnership = true };
        owner.EnqueueResponse<EmptyArgs, ResponsesOpenResponse>((_, _) => new ResponsesOpenResponse("stale"));
        owner.EnqueueResponse<ResponsesCloseArgs, EmptyArgs>((_, _) => new EmptyArgs());
        turn.EnqueueStream<ResponsesCompleteArgs>((op, args, ct) =>
        {
            Assert.Equal("stale", args.OwnerId);
            return FakeIpcClient.AsStream([
                FakeIpcClient.Error(op, IpcErrorKinds.ResponsesOwnerClosed, "Owner not found."),
            ], ct);
        });
        var gateway = new FakeFoundryDaemonGateway(turn);
        gateway.TryConnectClients.Enqueue(owner);
        gateway.TryConnectClients.Enqueue(turn);
        gateway.DaemonAvailable = canReconnect;
        gateway.DaemonAvailabilitySequence.Enqueue(true);
        gateway.DaemonAvailabilitySequence.Enqueue(canReconnect);
        var service = new IpcResponsesService(gateway);
        await using var session = await service.CreateSessionAsync("vision");

        var first = await Assert.ThrowsAsync<ServerException>(ReadTurnAsync);
        Assert.Contains("/clear", first.Hint, StringComparison.Ordinal);
        Assert.False(first.IsDaemonHealthFailure);
        await Assert.ThrowsAsync<ServerException>(ReadTurnAsync);
        Assert.Equal(canReconnect ? 2 : 3, gateway.TryConnectCount);
        Assert.Equal(0, gateway.ConnectCount);

        await session.DisposeAsync();
        Assert.True(owner.Disposed);
        Assert.Equal(canReconnect ? 1 : 2, owner.Calls.Count);

        async Task ReadTurnAsync()
        {
            await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: "root")) { }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RetryBeforeFirstAnswer_RestartsWithANewOwnerWhenDaemonDisappears()
    {
        var oldOwner = new FakeIpcClient { SupportsResponsesOwnership = true };
        oldOwner.EnqueueResponse<EmptyArgs, ResponsesOpenResponse>((_, _) => new ResponsesOpenResponse("old"));
        var oldTurn = new FakeIpcClient { SupportsResponsesOwnership = true };
        oldTurn.EnqueueStream<ResponsesCompleteArgs>((_, _, _) => throw new DaemonUnreachableException("Daemon exited."));
        var newOwner = new FakeIpcClient { SupportsResponsesOwnership = true };
        newOwner.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>((_, _) => new DaemonWebUrlsResponse([]));
        newOwner.EnqueueResponse<EmptyArgs, ResponsesOpenResponse>((_, _) => new ResponsesOpenResponse("new"));
        newOwner.EnqueueResponse<ResponsesCloseArgs, EmptyArgs>((_, _) => new EmptyArgs());
        var newTurn = new FakeIpcClient { SupportsResponsesOwnership = true };
        newTurn.EnqueueStream<ResponsesCompleteArgs>((op, args, ct) =>
        {
            Assert.Equal("new", args.OwnerId);
            return FakeIpcClient.AsStream([
                FakeIpcClient.Response(op, new ResponseChunk { ResponseId = "root" },
                    IpcDtosJsonContext.Default.ResponseChunk),
            ], ct);
        });

        var gateway = new FakeFoundryDaemonGateway(newOwner);
        foreach (var client in new[] { oldOwner, oldTurn, newTurn })
        {
            gateway.TryConnectClients.Enqueue(client);
        }
        foreach (var available in new[] { true, true, false, false, true })
        {
            gateway.DaemonAvailabilitySequence.Enqueue(available);
        }
        await using var session = await new IpcResponsesService(gateway).CreateSessionAsync("vision");

        await Assert.ThrowsAsync<DaemonUnreachableException>(ReadTurnAsync);
        Assert.Equal(0, gateway.ConnectCount);
        Assert.Equal("root", await ReadTurnAsync());
        Assert.Equal(1, gateway.ConnectCount);
        Assert.True(oldOwner.Disposed);

        async Task<string?> ReadTurnAsync()
        {
            string? id = null;
            await foreach (var chunk in session.StreamResponseAsync(SampleInput, previousResponseId: null))
            {
                id = chunk.ResponseId;
            }
            return id;
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamResponseAsync_DispatchesResponsesComplete_StreamsTokens_ThenTerminalChunk()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ResponsesCompleteArgs>((opId, args, ct) =>
        {
            Assert.Equal("phi-vision", args.AliasOrId);
            Assert.Null(args.PreviousResponseId);
            Assert.Single(args.Input);
            return FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.StreamEvent(opId, new ResponseChunk { ContentDelta = "a " }, IpcDtosJsonContext.Default.ResponseChunk, "token"),
                FakeIpcClient.StreamEvent(opId, new ResponseChunk { ContentDelta = "cat" }, IpcDtosJsonContext.Default.ResponseChunk, "token"),
                FakeIpcClient.Response(
                    opId,
                    new ResponseChunk
                    {
                        ResponseId = "resp_123",
                        FinishReason = "stop",
                        InputTokens = 5,
                        OutputTokens = 3,
                        TotalTokens = 8,
                    },
                    IpcDtosJsonContext.Default.ResponseChunk),
            }, ct);
        });
        client.EnqueueResponse<ResponsesDeleteArgs, EmptyArgs>((_, _) => new EmptyArgs());
        var gateway = new FakeFoundryDaemonGateway(client);
        var sut = new IpcResponsesService(gateway);

        await using var session = await sut.CreateSessionAsync("phi-vision");
        var chunks = new List<ResponseChunk>();
        await foreach (var chunk in session.StreamResponseAsync(SampleInput, previousResponseId: null))
        {
            chunks.Add(chunk);
        }

        Assert.Equal(3, chunks.Count);
        Assert.Equal("a ", chunks[0].ContentDelta);
        Assert.Equal("cat", chunks[1].ContentDelta);
        Assert.Equal("resp_123", chunks[2].ResponseId);
        Assert.Equal("stop", chunks[2].FinishReason);
        Assert.Equal(5, chunks[2].InputTokens);
        Assert.Equal(3, chunks[2].OutputTokens);
        Assert.Equal(8, chunks[2].TotalTokens);
        Assert.Equal(1, gateway.EnsureReadyCount);
        Assert.Equal("responses.complete", client.Calls[0].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamResponseAsync_ForwardsPreviousResponseId_AndOptions()
    {
        ResponsesCompleteArgs? captured = null;
        var client = new FakeIpcClient();
        client.EnqueueStream<ResponsesCompleteArgs>((opId, args, ct) =>
        {
            captured = args;
            return FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Response(opId, new ResponseChunk { ResponseId = "resp_42", FinishReason = "stop" }, IpcDtosJsonContext.Default.ResponseChunk),
            }, ct);
        });
        var sut = new IpcResponsesService(new FakeFoundryDaemonGateway(client));

        await using var session = await sut.CreateSessionAsync("phi-vision");
        var options = new ChatCompletionOptions { MaxTokens = 256, Temperature = 0.4 };
        await foreach (var _ in session.StreamResponseAsync(SampleInput, "resp_prev", options))
        {
        }

        Assert.NotNull(captured);
        Assert.Equal("resp_prev", captured!.PreviousResponseId);
        Assert.NotNull(captured.Options);
        Assert.Equal(256, captured.Options!.MaxTokens);
        Assert.Equal(0.4, captured.Options.Temperature);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisposeAsync_AfterSingleResponse_DeletesOwnedRootWithoutSpawningDaemon()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ResponsesCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Response(
                    opId,
                    new ResponseChunk { ResponseId = "resp_root", FinishReason = "stop" },
                    IpcDtosJsonContext.Default.ResponseChunk),
            }, ct));
        client.EnqueueResponse<ResponsesDeleteArgs, EmptyArgs>((opId, args) =>
        {
            Assert.Equal("responses.delete", opId);
            Assert.Equal("resp_root", args.ResponseId);
            return new EmptyArgs();
        });
        var gateway = new FakeFoundryDaemonGateway(client);
        var sut = new IpcResponsesService(gateway);
        var session = await sut.CreateSessionAsync("phi-vision");

        await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null))
        {
        }
        await session.DisposeAsync();

        Assert.Equal(2, client.Calls.Count);
        Assert.Equal("responses.complete", client.Calls[0].OpId);
        Assert.Equal("responses.delete", client.Calls[1].OpId);
        Assert.Equal(0, gateway.ConnectCount);
        Assert.Equal(1, gateway.EnsureReadyCount);
        Assert.Equal(2, gateway.TryConnectCount);
    }

    [Theory]
    [InlineData("public")]
    [InlineData("local")]
    [Trait("Category", "Unit")]
    public async Task DisposeAsync_AfterChainedResponses_DeletesRootOnceFromOwningCatalog(string catalogName)
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ResponsesCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Response(
                    opId,
                    new ResponseChunk { ResponseId = "resp_root", FinishReason = "stop", CatalogName = catalogName },
                    IpcDtosJsonContext.Default.ResponseChunk),
            }, ct));
        client.EnqueueStream<ResponsesCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Response(
                    opId,
                    new ResponseChunk { ResponseId = "resp_child", FinishReason = "stop", CatalogName = catalogName },
                    IpcDtosJsonContext.Default.ResponseChunk),
            }, ct));
        client.EnqueueResponse<ResponsesDeleteArgs, EmptyArgs>((opId, args) =>
        {
            Assert.Equal("responses.delete", opId);
            Assert.Equal("resp_root", args.ResponseId);
            Assert.Equal(catalogName, args.CatalogName);
            return new EmptyArgs();
        });
        var sut = new IpcResponsesService(new FakeFoundryDaemonGateway(client));
        var session = await sut.CreateSessionAsync("phi-vision");

        await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null))
        {
        }
        await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: "resp_root"))
        {
        }
        await session.DisposeAsync();

        Assert.Equal(3, client.Calls.Count);
        Assert.Equal(2, client.Calls.Count(call => call.OpId == "responses.complete"));
        var delete = Assert.Single(client.Calls, call => call.OpId == "responses.delete");
        Assert.Equal("resp_root", Assert.IsType<ResponsesDeleteArgs>(delete.Args).ResponseId);
        Assert.Equal(catalogName, Assert.IsType<ResponsesDeleteArgs>(delete.Args).CatalogName);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisposeAsync_BlockedGeneration_CancelsOwnedGenerationBeforeDrainingGate()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAfterCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeIpcClient();
        client.EnqueueStream<ResponsesCompleteArgs>((opId, _, cancellationToken) =>
            BlockedStream(opId, cancellationToken));
        var session = await new IpcResponsesService(new FakeFoundryDaemonGateway(client))
            .CreateSessionAsync("phi-vision");
        var generation = DrainResponseAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var dispose = session.DisposeAsync().AsTask();

        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(dispose.IsCompleted);
        releaseAfterCancellation.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => generation.WaitAsync(TimeSpan.FromSeconds(5)));
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(client.Calls, call => call.OpId == IpcOps.ResponsesComplete);

        async Task DrainResponseAsync()
        {
            await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null))
            {
            }
        }

        async IAsyncEnumerable<IpcMessage> BlockedStream(
            string opId,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancellationObserved.TrySetResult();
                await releaseAfterCancellation.Task;
                throw;
            }

            yield return FakeIpcClient.EmptyResponse(opId);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisposeAsync_ConcurrentCallers_AwaitSameCleanupTask()
    {
        var deleteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeIpcClient();
        QueueStoredRoot(client, "resp_root");
        client.EnqueueResponse<ResponsesDeleteArgs, EmptyArgs>(async (_, _, cancellationToken) =>
        {
            deleteStarted.TrySetResult();
            await releaseDelete.Task.WaitAsync(cancellationToken);
            return new EmptyArgs();
        });
        var session = await new IpcResponsesService(new FakeFoundryDaemonGateway(client))
            .CreateSessionAsync("phi-vision");

        await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null))
        {
        }
        var firstDispose = session.DisposeAsync().AsTask();
        await deleteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var concurrentDispose = session.DisposeAsync().AsTask();

        Assert.Same(firstDispose, concurrentDispose);
        Assert.False(firstDispose.IsCompleted);
        Assert.False(concurrentDispose.IsCompleted);
        releaseDelete.SetResult();
        await Task.WhenAll(firstDispose, concurrentDispose).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(client.Calls, call => call.OpId == IpcOps.ResponsesDelete);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisposeAsync_ReentrantCancellationCallback_AwaitsSameCleanupTaskAndFailure()
    {
        var generationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reentrantDisposeCaptured = new TaskCompletionSource<Task>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeIpcClient();
        IResponsesSession? session = null;
        QueueStoredRoot(client, "resp_root");
        client.EnqueueStream<ResponsesCompleteArgs>((opId, _, cancellationToken) =>
            BlockedStream(opId, cancellationToken));
        var cleanupFailure = IpcErrorMapping.ToException(FakeIpcClient.Error(
            IpcOps.ResponsesDelete,
            IpcErrorKinds.OpHandlerFailed,
            "delete failed"));
        client.EnqueueException(cleanupFailure);
        var gateway = new FakeFoundryDaemonGateway(client);
        session = await new IpcResponsesService(gateway).CreateSessionAsync("phi-vision");

        await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null))
        {
        }
        var generation = DrainResponseAsync();
        await generationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var firstDispose = session.DisposeAsync().AsTask();

        Assert.True(reentrantDisposeCaptured.Task.IsCompletedSuccessfully);
        var reentrantDispose = await reentrantDisposeCaptured.Task;
        var failures = await Task.WhenAll(
            ObserveFailureAsync(firstDispose),
            ObserveFailureAsync(reentrantDispose)).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => generation.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Same(firstDispose, reentrantDispose);
        Assert.Same(cleanupFailure, Assert.IsType<ServerException>(failures[0]));
        Assert.Same(cleanupFailure, Assert.IsType<ServerException>(failures[1]));
        Assert.Contains(nameof(FakeIpcClient.RequestAsync), cleanupFailure.StackTrace);
        Assert.Single(client.Calls, call => call.OpId == IpcOps.ResponsesDelete);

        async Task DrainResponseAsync()
        {
            await foreach (var _ in session.StreamResponseAsync(
                SampleInput,
                previousResponseId: "resp_root"))
            {
            }
        }

        async IAsyncEnumerable<IpcMessage> BlockedStream(
            string opId,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var cancellationCallbackCompleted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.Register(() =>
            {
                reentrantDisposeCaptured.TrySetResult(session!.DisposeAsync().AsTask());
                cancellationCallbackCompleted.TrySetResult();
            });
            generationStarted.TrySetResult();
            await cancellationCallbackCompleted.Task;
            cancellationToken.ThrowIfCancellationRequested();
            yield return FakeIpcClient.EmptyResponse(opId);
        }

        static async Task<Exception?> ObserveFailureAsync(Task task)
        {
            try
            {
                await task;
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisposeAsync_LegacyResponsesDeleteUnknownOpShapes_AreNarrowlySuppressed()
    {
        var mappedUnknownOp = IpcErrorMapping.ToException(FakeIpcClient.Error(
            IpcOps.ResponsesDelete,
            IpcErrorKinds.UnknownOp,
            $"Unknown op '{IpcOps.ResponsesDelete}'."));
        var mapped = await CreatePopulatedSessionAsync(mappedUnknownOp);

        await mapped.Session.DisposeAsync();

        Assert.Equal(2, mapped.Client.Calls.Count);
        Assert.Equal(IpcOps.ResponsesDelete, mapped.Client.Calls[1].OpId);

        var legacyUnknownOp = new ServerException(
            $"IPC error '{IpcErrorKinds.UnknownOp}': Unknown op '{IpcOps.ResponsesDelete}'.");
        var legacy = await CreatePopulatedSessionAsync(legacyUnknownOp);

        await legacy.Session.DisposeAsync();

        Assert.Equal(2, legacy.Client.Calls.Count);
        Assert.Equal(IpcOps.ResponsesDelete, legacy.Client.Calls[1].OpId);

        var nearbyFailure = new FoundryException(
            ErrorCode.InternalError,
            $"Unknown op '{IpcOps.ResponsesComplete}'.");
        var nearby = await CreatePopulatedSessionAsync(nearbyFailure);

        var ex = await Assert.ThrowsAsync<FoundryException>(
            () => nearby.Session.DisposeAsync().AsTask());

        Assert.Same(nearbyFailure, ex);

        static async Task<(FakeIpcClient Client, IResponsesSession Session)> CreatePopulatedSessionAsync(
            Exception deleteFailure)
        {
            var client = new FakeIpcClient();
            QueueStoredRoot(client, "resp_root");
            client.EnqueueException(deleteFailure);
            var session = await new IpcResponsesService(new FakeFoundryDaemonGateway(client))
                .CreateSessionAsync("phi-vision");

            await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null))
            {
            }

            return (client, session);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisposeAsync_DeleteServerFailure_ContinuesRemainingRootsThenRethrowsFirstFailureOnce()
    {
        var client = new FakeIpcClient();
        QueueStoredRoot(client, "resp_first");
        QueueStoredRoot(client, "resp_second");
        var firstDeleteFailure = IpcErrorMapping.ToException(FakeIpcClient.Error(
            IpcOps.ResponsesDelete,
            IpcErrorKinds.OpHandlerFailed,
            "first delete failed"));
        client.EnqueueException(firstDeleteFailure);
        client.EnqueueResponse<ResponsesDeleteArgs, EmptyArgs>((_, _) => new EmptyArgs());
        var session = await new IpcResponsesService(new FakeFoundryDaemonGateway(client))
            .CreateSessionAsync("phi-vision");

        await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null))
        {
        }
        await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null))
        {
        }
        var dispose = session.DisposeAsync().AsTask();
        var repeatedDispose = session.DisposeAsync().AsTask();
        Assert.Same(dispose, repeatedDispose);
        var ex = await Assert.ThrowsAsync<ServerException>(() => dispose);
        var repeatedEx = await Assert.ThrowsAsync<ServerException>(() => repeatedDispose);

        Assert.Same(firstDeleteFailure, ex);
        Assert.Same(firstDeleteFailure, repeatedEx);
        Assert.Equal(ErrorCode.ServerError, ex.ErrorCode);
        Assert.Equal("first delete failed", ex.Message);
        Assert.Contains(nameof(FakeIpcClient.RequestAsync), ex.StackTrace);
        var deletedIds = client.Calls
            .Where(call => call.OpId == IpcOps.ResponsesDelete)
            .Select(call => Assert.IsType<ResponsesDeleteArgs>(call.Args).ResponseId)
            .ToArray();
        Assert.Equal(2, deletedIds.Length);
        Assert.Contains("resp_first", deletedIds);
        Assert.Contains("resp_second", deletedIds);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisposeAsync_MultipleDeleteFailures_AttemptsAllAndAggregatesEveryFailure()
    {
        var client = new FakeIpcClient();
        QueueStoredRoot(client, "resp_first");
        QueueStoredRoot(client, "resp_second");
        QueueStoredRoot(client, "resp_third");
        var firstDeleteFailure = IpcErrorMapping.ToException(FakeIpcClient.Error(
            IpcOps.ResponsesDelete,
            IpcErrorKinds.OpHandlerFailed,
            "first delete failed"));
        var secondDeleteFailure = IpcErrorMapping.ToException(FakeIpcClient.Error(
            IpcOps.ResponsesDelete,
            IpcErrorKinds.OpHandlerFailed,
            "second delete failed"));
        client.EnqueueException(firstDeleteFailure);
        client.EnqueueException(secondDeleteFailure);
        client.EnqueueResponse<ResponsesDeleteArgs, EmptyArgs>((_, _) => new EmptyArgs());
        var session = await new IpcResponsesService(new FakeFoundryDaemonGateway(client))
            .CreateSessionAsync("phi-vision");

        await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null))
        {
        }
        await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null))
        {
        }
        await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null))
        {
        }

        var ex = await Assert.ThrowsAsync<AggregateException>(
            () => session.DisposeAsync().AsTask());

        Assert.Collection(
            ex.InnerExceptions,
            exception => Assert.Same(firstDeleteFailure, exception),
            exception => Assert.Same(secondDeleteFailure, exception));
        var deletedIds = client.Calls
            .Where(call => call.OpId == IpcOps.ResponsesDelete)
            .Select(call => Assert.IsType<ResponsesDeleteArgs>(call.Args).ResponseId)
            .ToArray();
        Assert.Equal(3, deletedIds.Length);
        Assert.Contains("resp_first", deletedIds);
        Assert.Contains("resp_second", deletedIds);
        Assert.Contains("resp_third", deletedIds);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisposeAsync_CleanupTimeout_DoesNotFailAndContinuesRemainingRoots()
    {
        var client = new FakeIpcClient();
        QueueStoredRoot(client, "resp_first");
        QueueStoredRoot(client, "resp_second");
        client.EnqueueResponse<ResponsesDeleteArgs, EmptyArgs>(async (_, _, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new EmptyArgs();
        });
        client.EnqueueResponse<ResponsesDeleteArgs, EmptyArgs>((_, _) => new EmptyArgs());
        var session = await new IpcResponsesService(new FakeFoundryDaemonGateway(client))
            .CreateSessionAsync("phi-vision");

        await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null))
        {
        }
        await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null))
        {
        }
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        var deletedIds = client.Calls
            .Where(call => call.OpId == IpcOps.ResponsesDelete)
            .Select(call => Assert.IsType<ResponsesDeleteArgs>(call.Args).ResponseId)
            .ToArray();
        Assert.Equal(2, deletedIds.Length);
        Assert.Contains("resp_first", deletedIds);
        Assert.Contains("resp_second", deletedIds);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisposeAsync_UnrelatedCancellation_StillThrows()
    {
        var client = new FakeIpcClient();
        QueueStoredRoot(client, "resp_root");
        using var unrelatedCancellation = new CancellationTokenSource();
        unrelatedCancellation.Cancel();
        client.EnqueueException(new OperationCanceledException(unrelatedCancellation.Token));
        var session = await new IpcResponsesService(new FakeFoundryDaemonGateway(client))
            .CreateSessionAsync("phi-vision");

        await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null))
        {
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => session.DisposeAsync().AsTask());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisposeAsync_AfterFailedResponse_DoesNotDeleteUnknownRoot()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ResponsesCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Error(opId, "OP_HANDLER_FAILED", "boom"),
            }, ct));
        var sut = new IpcResponsesService(new FakeFoundryDaemonGateway(client));
        var session = await sut.CreateSessionAsync("phi-vision");

        var ex = await Assert.ThrowsAsync<ServerException>(async () =>
        {
            await foreach (var _ in session.StreamResponseAsync(SampleInput, previousResponseId: null))
            {
            }
        });
        await session.DisposeAsync();

        Assert.Contains("boom", ex.Message);
        Assert.Single(client.Calls);
        Assert.Equal("responses.complete", client.Calls[0].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamResponseAsync_TerminalWithoutResponseId_ThrowsServerException()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ResponsesCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Response(opId, new ResponseChunk { ContentDelta = string.Empty, FinishReason = "stop" }, IpcDtosJsonContext.Default.ResponseChunk),
            }, ct));
        var sut = new IpcResponsesService(new FakeFoundryDaemonGateway(client));

        await using var session = await sut.CreateSessionAsync("phi-vision");
        var enumerator = session.StreamResponseAsync(SampleInput, previousResponseId: null).GetAsyncEnumerator();

        var ex = await Assert.ThrowsAsync<ServerException>(async () =>
        {
            while (await enumerator.MoveNextAsync()) { }
        });
        Assert.Contains("response id", ex.Message, StringComparison.OrdinalIgnoreCase);
        await enumerator.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamResponseAsync_TerminalWithEmptyBody_ThrowsServerException()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ResponsesCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.EmptyResponse(opId),
            }, ct));
        var sut = new IpcResponsesService(new FakeFoundryDaemonGateway(client));

        await using var session = await sut.CreateSessionAsync("phi-vision");
        var enumerator = session.StreamResponseAsync(SampleInput, previousResponseId: null).GetAsyncEnumerator();

        await Assert.ThrowsAsync<ServerException>(async () =>
        {
            while (await enumerator.MoveNextAsync()) { }
        });
        await enumerator.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamResponseAsync_LengthTerminal_PreservesPartialOutput()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ResponsesCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.StreamEvent(
                    opId,
                    new ResponseChunk { ContentDelta = "partial" },
                    IpcDtosJsonContext.Default.ResponseChunk,
                    "token"),
                FakeIpcClient.Response(
                    opId,
                    new ResponseChunk { ResponseId = "resp_limit", FinishReason = "length" },
                    IpcDtosJsonContext.Default.ResponseChunk),
            }, ct));
        client.EnqueueResponse<ResponsesDeleteArgs, EmptyArgs>((opId, args) =>
        {
            Assert.Equal(IpcOps.ResponsesDelete, opId);
            Assert.Equal("resp_limit", args.ResponseId);
            return new EmptyArgs();
        });
        var sut = new IpcResponsesService(new FakeFoundryDaemonGateway(client));

        await using (var session = await sut.CreateSessionAsync("phi-vision"))
        {
            var chunks = new List<ResponseChunk>();
            await foreach (var chunk in session.StreamResponseAsync(SampleInput, previousResponseId: null))
            {
                chunks.Add(chunk);
            }

            Assert.Equal(2, chunks.Count);
            Assert.Equal("partial", chunks[0].ContentDelta);
            Assert.Equal("resp_limit", chunks[1].ResponseId);
            Assert.Equal("length", chunks[1].FinishReason);
        }

        var delete = Assert.Single(client.Calls, call => call.OpId == IpcOps.ResponsesDelete);
        Assert.Equal("resp_limit", Assert.IsType<ResponsesDeleteArgs>(delete.Args).ResponseId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamResponseAsync_GenerationLimitFrame_ThrowsStableMappedError()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ResponsesCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Error(
                    opId,
                    IpcErrorKinds.GenerationLimit,
                    "The model reached the output-token limit before producing visible assistant text."),
            }, ct));
        var sut = new IpcResponsesService(new FakeFoundryDaemonGateway(client));

        await using var session = await sut.CreateSessionAsync("phi-vision");
        var enumerator = session.StreamResponseAsync(SampleInput, previousResponseId: null).GetAsyncEnumerator();

        var ex = await Assert.ThrowsAsync<FoundryException>(async () => await enumerator.MoveNextAsync());
        Assert.Equal(ErrorCode.GenerationLimit, ex.ErrorCode);
        Assert.Equal(7, ex.ExitCode);
        Assert.Equal("Increase --max-tokens and try again.", ex.Hint);
        Assert.DoesNotContain("foundry server", ex.Hint, StringComparison.OrdinalIgnoreCase);
        await enumerator.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamResponseAsync_InternalFrame_UsesReportGuidanceWithoutRestart()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ResponsesCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Error(
                    opId,
                    IpcErrorKinds.InternalError,
                    "The model response ended incomplete before a complete result was available."),
            }, ct));
        var sut = new IpcResponsesService(new FakeFoundryDaemonGateway(client));

        await using var session = await sut.CreateSessionAsync("phi-vision");
        var enumerator = session.StreamResponseAsync(SampleInput, previousResponseId: null).GetAsyncEnumerator();

        var ex = await Assert.ThrowsAsync<FoundryException>(async () => await enumerator.MoveNextAsync());
        Assert.Equal(ErrorCode.InternalError, ex.ErrorCode);
        Assert.Equal(1, ex.ExitCode);
        Assert.Contains("foundry report", ex.Hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server", ex.Hint, StringComparison.OrdinalIgnoreCase);
        await enumerator.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamResponseAsync_ErrorFrame_ThrowsMappedException()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ResponsesCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Error(opId, "OP_HANDLER_FAILED", "boom"),
            }, ct));
        var sut = new IpcResponsesService(new FakeFoundryDaemonGateway(client));

        await using var session = await sut.CreateSessionAsync("phi-vision");
        var enumerator = session.StreamResponseAsync(SampleInput, previousResponseId: null).GetAsyncEnumerator();

        var ex = await Assert.ThrowsAsync<ServerException>(async () => await enumerator.MoveNextAsync());
        Assert.Contains("boom", ex.Message);
        await enumerator.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamResponseAsync_DaemonNotReadyError_ThrowsDaemonNotReady()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ResponsesCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Error(
                    opId,
                    IpcErrorKinds.DaemonNotReady,
                    "Daemon is initializing.",
                    JsonDocument.Parse("{\"state\":\"initializing\"}").RootElement),
            }, ct));
        var sut = new IpcResponsesService(new FakeFoundryDaemonGateway(client));

        await using var session = await sut.CreateSessionAsync("phi-vision");
        var enumerator = session.StreamResponseAsync(SampleInput, previousResponseId: null).GetAsyncEnumerator();

        var ex = await Assert.ThrowsAsync<DaemonNotReadyException>(async () => await enumerator.MoveNextAsync());
        Assert.Equal(DaemonState.Initializing, ex.State);
        await enumerator.DisposeAsync();
    }

    private static void QueueStoredRoot(FakeIpcClient client, string responseId)
    {
        client.EnqueueStream<ResponsesCompleteArgs>((opId, _, cancellationToken) =>
            FakeIpcClient.AsStream(
            [
                FakeIpcClient.Response(
                    opId,
                    new ResponseChunk { ResponseId = responseId, FinishReason = "stop" },
                    IpcDtosJsonContext.Default.ResponseChunk),
            ],
            cancellationToken));
    }
}
