// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;

namespace Foundry.Daemon.Sdk.Responses;

internal static class ResponsesCleanup
{
    private static readonly TimeSpan DeleteTimeout = TimeSpan.FromSeconds(5);

    public static async Task DeleteUndeliveredResponseAsync(
        string responseId,
        Func<string, CancellationToken, Task> deleteAsync,
        ILogger logger)
    {
        using var cleanupCts = new CancellationTokenSource(DeleteTimeout);
        try
        {
            await deleteAsync(responseId, cleanupCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (cleanupCts.IsCancellationRequested)
        {
            try
            {
                logger.LogWarning(
                    ex,
                    "Timed out deleting undelivered Responses result {ResponseId}.",
                    responseId);
            }
            catch (Exception)
            {
                // Cleanup diagnostics must not replace the primary failure.
            }
        }
        catch (Exception ex)
        {
            try
            {
                logger.LogWarning(
                    ex,
                    "Failed to delete undelivered Responses result {ResponseId}.",
                    responseId);
            }
            catch (Exception)
            {
                // Cleanup diagnostics must not replace the primary failure.
            }
        }
    }
}

internal sealed class StoredResponseOwnership(
    Func<string, CancellationToken, Task> deleteAsync,
    ILogger logger) : IAsyncDisposable
{
    private string? _responseId;
    private bool _transferred;

    public void Observe(string? responseId)
    {
        if (!string.IsNullOrEmpty(responseId))
        {
            _responseId ??= responseId;
        }
    }

    public void Transfer() => _transferred = true;

    public ValueTask DisposeAsync() =>
        !_transferred && _responseId is not null
            ? new ValueTask(ResponsesCleanup.DeleteUndeliveredResponseAsync(
                _responseId,
                deleteAsync,
                logger))
            : ValueTask.CompletedTask;
}
