// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Progress;

namespace Foundry.DaemonClient.Sdk;

/// <summary>
/// CLI-side <see cref="IResponsesService"/>. Streams Responses-API tokens
/// over the <c>responses.complete</c> IPC op. Mirrors
/// <see cref="IpcChatService"/> but with stricter terminal-frame validation:
/// chaining via <c>previous_response_id</c> requires the terminal
/// <see cref="IpcResponse"/> to carry a non-null <see cref="ResponseChunk.ResponseId"/>.
/// </summary>
internal sealed class IpcResponsesService : IResponsesService
{
    private readonly IFoundryDaemonGateway _gateway;
    private readonly IDaemonStartupProgressReporter _startupProgress;

    public IpcResponsesService(
        IFoundryDaemonGateway gateway,
        IDaemonStartupProgressReporter? startupProgress = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _gateway = gateway;
        _startupProgress = startupProgress ?? new NullDaemonStartupProgressReporter();
    }

    public Task<IResponsesSession> CreateSessionAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        return Task.FromResult<IResponsesSession>(
            new IpcResponsesSession(this, _gateway, _startupProgress, aliasOrId));
    }

    public Task DeleteResponseAsync(
        string responseId,
        CancellationToken cancellationToken = default) =>
        DeleteResponseAsync(responseId, catalogName: null, cancellationToken);

    public async Task DeleteResponseAsync(
        string responseId,
        string? catalogName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(responseId);

        var client = await _gateway.TryConnectAsync(cancellationToken).ConfigureAwait(false);
        if (client is null)
        {
            return;
        }

        await using (client.ConfigureAwait(false))
        {
            try
            {
                await client.RequestAsync(
                    IpcOps.ResponsesDelete,
                    new ResponsesDeleteArgs(responseId, catalogName),
                    IpcDtosJsonContext.Default.ResponsesDeleteArgs,
                    IpcDtosJsonContext.Default.EmptyArgs,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (FoundryException ex) when (IsLegacyResponsesDeleteUnknownOp(ex))
            {
            }
        }
    }

    private static bool IsLegacyResponsesDeleteUnknownOp(FoundryException exception)
    {
        var unknownOpMessage = $"Unknown op '{IpcOps.ResponsesDelete}'.";
        return (exception.ErrorCode == ErrorCode.InternalError
                && string.Equals(exception.Message, unknownOpMessage, StringComparison.Ordinal))
            || (exception is ServerException
                && string.Equals(
                    exception.Message,
                    $"IPC error '{IpcErrorKinds.UnknownOp}': {unknownOpMessage}",
                    StringComparison.Ordinal));
    }

    private sealed class IpcResponsesSession : IResponsesSession
    {
        private readonly IpcResponsesService _owner;
        private readonly IFoundryDaemonGateway _gateway;
        private readonly IDaemonStartupProgressReporter _startupProgress;
        private readonly string _aliasOrId;
        private readonly SemaphoreSlim _operationGate = new(1, 1);
        private readonly Dictionary<string, string?> _ownedRootResponses = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _sessionCts = new();
        private readonly object _disposeSync = new();
        private IIpcClient? _ownerConnection;
        private string? _ownerId;
        private bool _ownerLost;
        private bool _hasCompletedTurn;
        private Task? _disposeTask;
        private int _disposed;

        public IpcResponsesSession(
            IpcResponsesService owner,
            IFoundryDaemonGateway gateway,
            IDaemonStartupProgressReporter startupProgress,
            string aliasOrId)
        {
            _owner = owner;
            _gateway = gateway;
            _startupProgress = startupProgress;
            _aliasOrId = aliasOrId;
        }

        public async IAsyncEnumerable<ResponseChunk> StreamResponseAsync(
            IReadOnlyList<ResponseInputTurn> input,
            string? previousResponseId,
            ChatCompletionOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);

            CancellationTokenSource linkedCts;
            lock (_disposeSync)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    _sessionCts.Token);
            }

            using var operationCts = linkedCts;
            await _operationGate.WaitAsync(operationCts.Token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                var client = await ConnectForTurnAsync(previousResponseId, operationCts.Token).ConfigureAwait(false);
                await using (client.ConfigureAwait(false))
                {
                    var stream = client.RequestStreamAsync(
                        IpcOps.ResponsesComplete,
                        new ResponsesCompleteArgs(_aliasOrId, input, previousResponseId, options) { OwnerId = _ownerId },
                        IpcDtosJsonContext.Default.ResponsesCompleteArgs,
                        operationCts.Token);

                    await foreach (var frame in stream.ConfigureAwait(false))
                    {
                        switch (frame)
                        {
                            case IpcStreamEvent evt:
                                var token = JsonSerializer.Deserialize(
                                    evt.Payload,
                                    IpcDtosJsonContext.Default.ResponseChunk);
                                if (token is not null)
                                {
                                    yield return token;
                                }
                                break;
                            case IpcResponse final:
                                if (final.Result.ValueKind != JsonValueKind.Object)
                                {
                                    throw new ServerException(
                                        "The local Responses server returned an empty terminal frame. Expected a response id for chaining.");
                                }
                                var finalChunk = JsonSerializer.Deserialize(
                                    final.Result,
                                    IpcDtosJsonContext.Default.ResponseChunk);
                                if (finalChunk is null || string.IsNullOrEmpty(finalChunk.ResponseId))
                                {
                                    throw new ServerException(
                                        "The local Responses server terminal frame is missing a response id required for chaining.");
                                }
                                if (_ownerConnection is null && previousResponseId is null)
                                {
                                    _ownedRootResponses.TryAdd(finalChunk.ResponseId, finalChunk.CatalogName);
                                }
                                _hasCompletedTurn = true;
                                yield return finalChunk;
                                yield break;
                            case IpcError err:
                                if (err.ErrorKind == IpcErrorKinds.ResponsesOwnerClosed)
                                {
                                    _ownerLost = true;
                                    throw OwnerLostException();
                                }
                                throw IpcErrorMapping.ToException(err);
                        }
                    }
                }
            }
            finally
            {
                _operationGate.Release();
            }
        }

        private static ServerException OwnerLostException() =>
            new("The owning Responses connection was lost.", hint: "Use /clear to start a new conversation.");

        private async Task<IIpcClient> ConnectForTurnAsync(string? previousResponseId, CancellationToken cancellationToken)
        {
            var canStartFresh = !_hasCompletedTurn && previousResponseId is null;
            if (_ownerLost)
            {
                if (!canStartFresh)
                {
                    throw OwnerLostException();
                }

                await ResetOwnerAsync().ConfigureAwait(false);
            }

            for (var attempt = 0; ; attempt++)
            {
                if (_ownerConnection is null)
                {
                    var connection = await DaemonReadyConnector.AttachAsync(
                        _gateway, _startupProgress, spawnOptions: null, cancellationToken).ConfigureAwait(false);
                    if (!connection.SupportsResponsesOwnership)
                    {
                        return connection;
                    }

                    await OpenOwnerAsync(connection, cancellationToken).ConfigureAwait(false);
                }

                var turnConnection = await _gateway.TryConnectAsync(cancellationToken).ConfigureAwait(false);
                if (turnConnection is { SupportsResponsesOwnership: true })
                {
                    return turnConnection;
                }
                if (turnConnection is not null)
                {
                    _ownerLost = true;
                    await turnConnection.DisposeAsync().ConfigureAwait(false);
                }

                if (!canStartFresh || attempt > 0)
                {
                    throw OwnerLostException();
                }

                // No turn has been sent yet, so starting over cannot replay a request.
                await ResetOwnerAsync().ConfigureAwait(false);
            }
        }

        private async Task ResetOwnerAsync()
        {
            var connection = _ownerConnection;
            _ownerConnection = null;
            _ownerId = null;
            _ownerLost = false;
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }

        private async Task OpenOwnerAsync(IIpcClient connection, CancellationToken cancellationToken)
        {
            try
            {
                var response = await connection.RequestAsync(
                    IpcOps.ResponsesOpen,
                    new EmptyArgs(),
                    IpcDtosJsonContext.Default.EmptyArgs,
                    IpcDtosJsonContext.Default.ResponsesOpenResponse,
                    cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(response.OwnerId))
                {
                    throw new ServerException("The daemon did not return a Responses owner id.");
                }

                // Per-turn cancellation closes the turn transport, not this connection.
                _ownerId = response.OwnerId;
                _ownerConnection = connection;
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            TaskCompletionSource disposeCompletion;
            Task disposeTask;
            lock (_disposeSync)
            {
                if (_disposeTask is not null)
                {
                    return new ValueTask(_disposeTask);
                }

                disposeCompletion = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                disposeTask = disposeCompletion.Task;
                _disposeTask = disposeTask;
            }

            _ = CompleteDisposeAsync(disposeCompletion);
            return new ValueTask(disposeTask);
        }

        private async Task CompleteDisposeAsync(TaskCompletionSource disposeCompletion)
        {
            try
            {
                await DisposeCoreAsync().ConfigureAwait(false);
                disposeCompletion.TrySetResult();
            }
            catch (OperationCanceledException ex)
            {
                disposeCompletion.TrySetCanceled(ex.CancellationToken);
            }
            catch (Exception ex)
            {
                disposeCompletion.TrySetException(ex);
            }
        }

        private async Task DisposeCoreAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            _sessionCts.Cancel();
            await _operationGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_ownerConnection is not null)
                {
                    await CloseOwnerConnectionAsync(_ownerConnection).ConfigureAwait(false);
                }

                var cleanupFailures = new List<Exception>();
                try
                {
                    foreach (var (rootResponseId, catalogName) in _ownedRootResponses)
                    {
                        using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        try
                        {
                            await _owner
                                .DeleteResponseAsync(rootResponseId, catalogName, cleanupCts.Token)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cleanupCts.IsCancellationRequested)
                        {
                        }
                        catch (FoundryException ex) when (ex is DaemonUnreachableException
                            or DaemonNotReadyException
                            or DaemonShuttingDownException
                            or DaemonStartupFailedException)
                        {
                            // The Responses store is daemon-local, so no resource
                            // survives when that daemon is unavailable.
                        }
                        catch (Exception ex)
                        {
                            cleanupFailures.Add(ex);
                        }
                    }
                }
                finally
                {
                    _ownedRootResponses.Clear();
                }

                if (cleanupFailures.Count == 1)
                {
                    ExceptionDispatchInfo.Capture(cleanupFailures[0]).Throw();
                }
                if (cleanupFailures.Count > 1)
                {
                    throw new AggregateException("Responses session cleanup failed.", cleanupFailures);
                }
            }
            finally
            {
                _operationGate.Release();
                _sessionCts.Dispose();
            }
        }

        private async Task CloseOwnerConnectionAsync(IIpcClient connection)
        {
            await using (connection.ConfigureAwait(false))
            {
                if (_ownerLost)
                {
                    return;
                }

                using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try
                {
                    await connection.RequestAsync(
                        IpcOps.ResponsesClose,
                        new ResponsesCloseArgs(_ownerId!),
                        IpcDtosJsonContext.Default.ResponsesCloseArgs,
                        IpcDtosJsonContext.Default.EmptyArgs,
                        cleanupCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cleanupCts.IsCancellationRequested)
                {
                    // Closing the transport still triggers server-side cleanup.
                }
                catch (FoundryException ex) when (ex is DaemonUnreachableException
                    or DaemonNotReadyException
                    or DaemonShuttingDownException
                    or DaemonStartupFailedException)
                {
                }
            }
        }
    }
}
