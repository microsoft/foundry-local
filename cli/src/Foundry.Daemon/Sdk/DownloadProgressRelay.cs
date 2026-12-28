// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Threading.Channels;

namespace Foundry.Daemon.Sdk;

internal sealed class DownloadProgressRelay(Func<double, CancellationToken, Task> send) : IProgress<double>
{
    private readonly Channel<double> _updates = Channel.CreateBounded<double>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });

    public void Report(double value)
    {
        if (!_updates.Writer.TryWrite(value))
        {
            throw new InvalidOperationException("Download progress was reported after completion.");
        }
    }

    public async Task RunAsync(
        Func<IProgress<double>, CancellationToken, Task> download,
        CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pump = PumpAsync(linked, linked.Token);
        var downloading = DownloadAsync(download, linked.Token);
        await Task.WhenAll(pump, downloading).ConfigureAwait(false);
    }

    private async Task DownloadAsync(
        Func<IProgress<double>, CancellationToken, Task> download,
        CancellationToken cancellationToken)
    {
        try
        {
            await download(this, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _updates.Writer.TryComplete();
        }
    }

    private async Task PumpAsync(CancellationTokenSource cancellation, CancellationToken cancellationToken = default)
    {
        try
        {
            await foreach (var value in _updates.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await send(value, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            cancellation.Cancel();
            throw;
        }
    }
}
