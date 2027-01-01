// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Daemon.Sdk;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class ModelOperationRegistryTests
{
    [Fact]
    public async Task CloseModelAsync_DrainsOnlyMatchingFileOperationBeforeUnload()
    {
        await using var registry = new ModelOperationRegistry();
        var matching = await registry.RegisterAsync("whisper-id", CancellationToken.None);
        await using var unrelated = await registry.RegisterAsync("other-id", CancellationToken.None);
        var unloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var close = registry.CloseModelAsync(
            "whisper-id",
            _ =>
            {
                unloadStarted.TrySetResult();
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.False(unloadStarted.Task.IsCompleted);

        await matching.DisposeAsync();
        await close.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(unloadStarted.Task.IsCompleted);
    }

    [Fact]
    public async Task ConcurrentModelAndGlobalDrain_InvokeLiveCloseOnce()
    {
        await using var registry = new ModelOperationRegistry();
        ModelOperationRegistry.Registration? registration = null;
        var closeCalls = 0;
        registration = await registry.RegisterLiveAsync(
            "whisper-id",
            async _ =>
            {
                Interlocked.Increment(ref closeCalls);
                await registration!.DisposeAsync();
            },
            CancellationToken.None);

        var closeModel = registry.CloseModelAsync(
            "whisper-id",
            _ => Task.CompletedTask,
            CancellationToken.None);
        var drainAll = registry.DrainAllAsync(CancellationToken.None);

        await Task.WhenAll(closeModel, drainAll);

        Assert.Equal(1, closeCalls);
    }
}
