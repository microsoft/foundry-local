// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Daemon.Sdk;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class DownloadProgressRelayTests
{
    [Fact]
    public async Task Cancellation_UnblocksPendingDeliveryAndDownload()
    {
        using var cts = new CancellationTokenSource();
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var relay = new DownloadProgressRelay(async (_, ct) =>
        {
            sending.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        });
        var operation = relay.RunAsync(async (progress, ct) =>
        {
            progress.Report(1);
            await Task.Delay(Timeout.Infinite, ct);
        }, cts.Token);
        try
        {
            await sending.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            cts.Cancel();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task SlowDelivery_DoesNotBlockDownload_AndDrainsLatestBeforeCompletion()
    {
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var values = new List<double>();
        var relay = new DownloadProgressRelay(async (value, ct) =>
        {
            values.Add(value);
            sending.TrySetResult();
            await release.Task.WaitAsync(ct);
        });
        var operation = relay.RunAsync(async (progress, ct) =>
        {
            progress.Report(0);
            await sending.Task.WaitAsync(ct);
            for (var i = 1; i <= 100; i++)
            {
                progress.Report(i);
            }
            reported.TrySetResult();
        });
        try
        {
            await reported.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(operation.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(new double[] { 0, 100 }, values);
    }

    [Fact]
    public async Task DeliveryFailure_CancelsDownloadAndSurfacesFailure()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var relay = new DownloadProgressRelay((_, _) => Task.FromException(new IOException("transport failed")));
        var exception = await Assert.ThrowsAsync<IOException>(() => relay.RunAsync(async (progress, ct) =>
        {
            progress.Report(1);
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                if (ct.IsCancellationRequested)
                {
                    cancelled.TrySetResult();
                }
            }
        }).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("transport failed", exception.Message);
        Assert.True(cancelled.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task DownloadFailure_IsNotReplacedByProgressCompletion()
    {
        var relay = new DownloadProgressRelay((_, _) => Task.CompletedTask);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            relay.RunAsync((progress, _) =>
            {
                progress.Report(12);
                throw new InvalidOperationException("download failed");
            }));
        Assert.Equal("download failed", exception.Message);
    }
}
