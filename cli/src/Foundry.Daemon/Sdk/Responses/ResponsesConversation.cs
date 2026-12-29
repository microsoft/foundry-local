// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;
using Foundry.Core.Sdk;
using Microsoft.Extensions.Logging;

namespace Foundry.Daemon.Sdk.Responses;

[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The gate and unlinked cancellation source never allocate wait handles and can outlive a timed-out drain.")]
internal sealed class ResponsesConversation(
    IResponsesService responses,
    ILogger logger,
    TimeSpan drainTimeout)
{
    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private readonly object _rootsSync = new();
    private readonly HashSet<(string ResponseId, string? CatalogName)> _roots = new();

    public async Task<bool> RunTurnAsync(Func<CancellationToken, Task> turn, CancellationToken turnToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token, turnToken);
        try
        {
            await _turnGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                if (_closing.IsCancellationRequested)
                {
                    return false;
                }
                await turn(linked.Token).ConfigureAwait(false);
                return true;
            }
            finally
            {
                _turnGate.Release();
            }
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested && !turnToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public bool TryTrackRoot(string responseId, string? catalogName)
    {
        lock (_rootsSync)
        {
            if (_closing.IsCancellationRequested)
            {
                return false;
            }
            _roots.Add((responseId, catalogName));
            return true;
        }
    }

    public async Task CleanupAsync()
    {
        _ = CancelTurnsAsync();
        if (await _turnGate.WaitAsync(drainTimeout).ConfigureAwait(false))
        {
            _turnGate.Release();
        }
        else
        {
            LogCleanupWarning(null, "Timed out draining the closing Responses conversation.");
        }

        (string ResponseId, string? CatalogName)[] roots;
        lock (_rootsSync)
        {
            roots = _roots.ToArray();
            _roots.Clear();
        }
        foreach (var (responseId, catalogName) in roots)
        {
            await ResponsesCleanup.DeleteBestEffortAsync(
                responseId,
                (id, ct) => responses.DeleteResponseAsync(id, catalogName, ct),
                logger).ConfigureAwait(false);
        }
    }

    private async Task CancelTurnsAsync()
    {
        try { await _closing.CancelAsync().ConfigureAwait(false); }
        catch (Exception ex) { LogCleanupWarning(ex, "Failed to cancel a closing Responses conversation."); }
    }

    private void LogCleanupWarning(Exception? exception, string message)
    {
        try { logger.LogWarning(exception, "{Message}", message); }
        catch (Exception) { /* A logging failure must not stop resource cleanup. */ }
    }
}
