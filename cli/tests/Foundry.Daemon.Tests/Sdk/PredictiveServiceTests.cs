// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Sdk;
using NSubstitute;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class PredictiveServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActiveRequestDrainsBeforeUnloadOrShutdown(bool shutdown)
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ResolveModelIdAsync("clm", Arg.Any<CancellationToken>()).Returns("clm-cpu:1");
        var backend = Substitute.For<IPredictiveService>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<RankingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.RankAsync("clm-cpu:1", Arg.Any<RankingRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                started.TrySetResult();
                return release.Task;
            });
        await using var service = new PredictiveService(catalog, backend);
        var rank = service.RankAsync("clm", new RankingRequest(null, null, ["a"]));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var unloaded = false;
        var close = shutdown
            ? service.CloseAllAsync(CancellationToken.None)
            : service.CloseModelAsync(
                "clm-cpu:1",
                _ =>
                {
                    unloaded = true;
                    return Task.CompletedTask;
                },
                CancellationToken.None);
        try
        {
            Assert.False(close.IsCompleted);
            Assert.False(unloaded);
        }
        finally
        {
            release.TrySetResult(new RankingResult(
                "clm-cpu:1", [new RankingCandidate(1, "0", 0, "a", 1)]));
        }
        await Task.WhenAll(rank, close).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(!shutdown, unloaded);
        if (shutdown)
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                service.RankAsync("clm", new RankingRequest(null, null, ["a"])));
        }
    }
}
