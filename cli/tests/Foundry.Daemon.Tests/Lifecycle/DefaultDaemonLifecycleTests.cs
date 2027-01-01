// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Daemon.Tests.Lifecycle;

[Trait("Category", "Unit")]
public sealed class DefaultDaemonLifecycleTests
{
    [Fact]
    public async Task LexicalAwaitUsing_AudioFailureStillDisposesOuterSdkManager()
    {
        var order = new List<string>();
        var manager = new RecordingDisposable("manager", order);
        var audio = new RecordingDisposable("audio", order, throwOnDispose: true);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => DisposeLikeDefaultLifecycleAsync(manager, audio));

        Assert.Equal(["audio", "manager"], order);
    }

    private static async Task DisposeLikeDefaultLifecycleAsync(
        IAsyncDisposable manager,
        IAsyncDisposable audio)
    {
        await using var managerFactory = manager;
        await using var audioService = audio;
    }

    private sealed class RecordingDisposable(
        string name,
        List<string> order,
        bool throwOnDispose = false) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            order.Add(name);
            if (throwOnDispose)
            {
                throw new InvalidOperationException($"{name} disposal failed");
            }

            return ValueTask.CompletedTask;
        }
    }
}
