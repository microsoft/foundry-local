// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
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
/// CLI-side <see cref="IChatService"/>. Streams chat-completion tokens over
/// the <c>chat.complete</c> IPC op (SDK-backed, requires Ready).
/// </summary>
/// <remarks>
/// Sessions are intentionally lightweight: <see cref="CreateSessionAsync"/>
/// captures the model alias and a reference to the gateway, then defers the
/// actual daemon round-trip until the first
/// <see cref="IChatSession.StreamCompletionAsync"/> call. This keeps the
/// session creation cost predictable and lets each completion stream cleanly
/// dispose its IPC connection on completion (or cancellation).
/// </remarks>
internal sealed class IpcChatService : IChatService
{
    private const string ReportHint =
        "Run 'foundry report' to capture diagnostics for a bug report.";

    private readonly IFoundryDaemonGateway _gateway;
    private readonly IDaemonStartupProgressReporter _startupProgress;

    public IpcChatService(
        IFoundryDaemonGateway gateway,
        IDaemonStartupProgressReporter? startupProgress = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _gateway = gateway;
        _startupProgress = startupProgress ?? new NullDaemonStartupProgressReporter();
    }

    public Task<IChatSession> CreateSessionAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        return Task.FromResult<IChatSession>(new IpcChatSession(_gateway, _startupProgress, aliasOrId));
    }

    private sealed class IpcChatSession : IChatSession
    {
        private readonly IFoundryDaemonGateway _gateway;
        private readonly string _aliasOrId;
        private readonly IDaemonStartupProgressReporter _startupProgress;
        private string _sessionId = CreateSessionId();
        private int _disposed;
        private bool _opened;
        private readonly SemaphoreSlim _operationGate = new(1, 1);
        private readonly object _disposeSync = new();
        private Task? _disposeTask;

        public IpcChatSession(
            IFoundryDaemonGateway gateway,
            IDaemonStartupProgressReporter startupProgress,
            string aliasOrId)
        {
            _gateway = gateway;
            _startupProgress = startupProgress;
            _aliasOrId = aliasOrId;
        }

        public async IAsyncEnumerable<ChatResponse> StreamCompletionAsync(
            IReadOnlyList<ChatMessage> messages,
            ChatCompletionOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(messages);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                await using var client = await DaemonReadyConnector.AttachAsync(
                    _gateway, _startupProgress, spawnOptions: null, cancellationToken).ConfigureAwait(false);
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                cancellationToken.ThrowIfCancellationRequested();

                var allowCreate = !_opened;
                _opened = true;
                var stream = client.RequestStreamAsync(
                    IpcOps.ChatComplete,
                    new ChatCompleteArgs(_aliasOrId, _sessionId, messages, options, allowCreate),
                    IpcDtosJsonContext.Default.ChatCompleteArgs,
                    cancellationToken);

                // Earlier protocol-v1 daemons streamed terminal metadata and
                // then completed with an empty response object.
                ChatResponse? previousDaemonTerminal = null;
                await foreach (var frame in stream.ConfigureAwait(false))
                {
                    switch (frame)
                    {
                        case IpcStreamEvent evt:
                            var token = JsonSerializer.Deserialize(
                                evt.Payload,
                                IpcDtosJsonContext.Default.ChatResponse);
                            if (token is not null)
                            {
                                if (previousDaemonTerminal is not null)
                                {
                                    throw new ServerException(
                                        "The generation stream produced a frame after its terminal metadata.");
                                }

                                if (!token.IsTerminal && HasTerminalMetadata(token))
                                {
                                    previousDaemonTerminal = token;
                                }
                                else
                                {
                                    yield return token;
                                }
                            }
                            break;
                        case IpcResponse final:
                            // Protocol v1 completes with an empty object after
                            // streaming metadata; protocol v2 carries the
                            // terminal ChatResponse directly.
                            if (final.Result.ValueKind != JsonValueKind.Object)
                            {
                                throw CreateTerminalProtocolException(
                                    "The local chat server returned an invalid terminal response. Expected a JSON object.");
                            }

                            ChatResponse? finalChunk;
                            try
                            {
                                finalChunk = JsonSerializer.Deserialize(
                                    final.Result,
                                    IpcDtosJsonContext.Default.ChatResponse);
                            }
                            catch (JsonException ex)
                            {
                                throw CreateTerminalProtocolException(
                                    "The local chat server returned an invalid terminal response.",
                                    ex);
                            }

                            if (finalChunk is null)
                            {
                                throw CreateTerminalProtocolException(
                                    "The local chat server returned an invalid terminal response.");
                            }

                            if (previousDaemonTerminal is not null)
                            {
                                if (final.Result.EnumerateObject().MoveNext())
                                {
                                    throw new ServerException(
                                        "The generation stream produced more than one terminal response.");
                                }

                                finalChunk = previousDaemonTerminal;
                            }

                            yield return AsTerminal(finalChunk);
                            yield break;
                        case IpcError err:
                            // Translate to a typed FoundryException so
                            // ErrorClassifier picks the correct exit code/hint
                            // (DaemonNotReady, DaemonStartupFailed, ...).
                            throw IpcErrorMapping.ToException(err);
                    }
                }

                throw CreateTerminalProtocolException(
                    "The local chat server ended the generation stream without a terminal response.");
            }
            finally
            {
                _operationGate.Release();
            }
        }

        private static bool HasTerminalMetadata(ChatResponse response) =>
            response.FinishReason is not null ||
            response.PromptTokens is not null ||
            response.CompletionTokens is not null;

        private static ChatResponse AsTerminal(ChatResponse response) => new()
        {
            ContentDelta = response.ContentDelta,
            FinishReason = response.FinishReason,
            PromptTokens = response.PromptTokens,
            CompletionTokens = response.CompletionTokens,
            IsTerminal = true,
        };

        private static ServerException CreateTerminalProtocolException(
            string message,
            Exception? innerException = null) =>
            new(message, ReportHint, innerException);

        public async Task ResetAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (_opened)
                {
                    await CloseSessionAsync(_sessionId, waitForCleanup: true, cancellationToken).ConfigureAwait(false);
                }
                _sessionId = CreateSessionId();
                _opened = false;
            }
            finally
            {
                _operationGate.Release();
            }
        }
        public ValueTask DisposeAsync()
        {
            lock (_disposeSync)
            {
                return new ValueTask(_disposeTask ??= DisposeCoreAsync());
            }
        }

        private async Task DisposeCoreAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            await _operationGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_opened)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try
                    {
                        await CloseSessionAsync(_sessionId, waitForCleanup: false, closeCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (closeCts.IsCancellationRequested)
                    {
                    }
                    _opened = false;
                }
            }
            finally
            {
                _operationGate.Release();
            }
        }

        private async Task CloseSessionAsync(
            string sessionId,
            bool waitForCleanup,
            CancellationToken cancellationToken)
        {
            try
            {
                await using var client = await _gateway.TryConnectAsync(cancellationToken).ConfigureAwait(false);
                if (client is null)
                {
                    return;
                }
                await client.RequestAsync(
                    IpcOps.ChatClose,
                    new ChatCloseArgs(sessionId, waitForCleanup),
                    IpcDtosJsonContext.Default.ChatCloseArgs,
                    IpcDtosJsonContext.Default.EmptyArgs,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (FoundryException ex) when (ex is DaemonUnreachableException
                or DaemonNotReadyException or DaemonShuttingDownException or DaemonStartupFailedException)
            {
            }
        }
        private static string CreateSessionId() => Guid.NewGuid().ToString("N");
    }
}
