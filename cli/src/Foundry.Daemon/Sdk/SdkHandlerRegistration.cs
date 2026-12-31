// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Ipc;
using Foundry.Daemon.Sdk.Responses;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundry.Daemon.Sdk;

internal static class SdkHandlerRegistration
{
    public static ChatSessionRegistry RegisterAll(
        IpcDispatcher dispatcher,
        IModelCatalogService catalog,
        IChatService chat,
        AudioService audio,
        IResponsesService? responses = null,
        ILogger? audioLogger = null,
        ILogger? chatLogger = null,
        EmbeddingService? embeddings = null,
        PredictiveService? predictive = null)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(audio);
        var log = audioLogger ?? NullLogger.Instance;
        var chatLog = chatLogger ?? NullLogger.Instance;
        var chatSessions = new ChatSessionRegistry(chat, logger: chatLog);

        RegisterRequestWithArgs(dispatcher, IpcOps.EmbeddingGenerate,
            SdkHandlersJsonContext.Default.EmbeddingGenerateArgs,
            SdkHandlersJsonContext.Default.EmbeddingResult,
            (args, ct) =>
            {
                EmbeddingValidation.ValidateInput(args.AliasOrId, args.Input);
                if (embeddings is null)
                {
                    throw new FoundryException(ErrorCode.InternalError, "The embedding service is not configured.");
                }
                return embeddings.GenerateAsync(args.AliasOrId, args.Input, ct);
            });

        RegisterRequest(dispatcher, IpcOps.PredictiveSupport,
            _ => Task.FromResult(new EmptyArgs()),
            SdkHandlersJsonContext.Default.EmptyArgs);

        RegisterRequestWithArgs(dispatcher, IpcOps.RankingRank,
            SdkHandlersJsonContext.Default.RankingRankArgs,
            SdkHandlersJsonContext.Default.RankingResult,
            (args, ct) =>
            {
                return predictive is null
                    ? throw new FoundryException(ErrorCode.InternalError, "The predictive service is not configured.")
                    : predictive.RankAsync(args.AliasOrId, args.Request, ct);
            });

        RegisterRequestWithArgs(dispatcher, IpcOps.DecisionDecide,
            SdkHandlersJsonContext.Default.DecisionDecideArgs,
            SdkHandlersJsonContext.Default.DecisionResult,
            (args, ct) =>
            {
                return predictive is null
                    ? throw new FoundryException(ErrorCode.InternalError, "The predictive service is not configured.")
                    : predictive.DecideAsync(args.AliasOrId, args.Request, ct);
            });

        RegisterRequest(dispatcher, IpcOps.CatalogList,
            async ct => await catalog.ListAsync(ct).ConfigureAwait(false),
            SdkHandlersJsonContext.Default.IReadOnlyListModelListItem);
        RegisterRequestWithArgs(dispatcher, IpcOps.CatalogListVariants,
            SdkHandlersJsonContext.Default.CatalogListArgs,
            SdkHandlersJsonContext.Default.IReadOnlyListModelVariantRow,
            (args, ct) => catalog.ListVariantsAsync(args.IncludeCachePath, ct));
        RegisterRequestWithArgs(dispatcher, IpcOps.CatalogListCached,
            SdkHandlersJsonContext.Default.CatalogListArgs,
            SdkHandlersJsonContext.Default.IReadOnlyListModelListItem,
            (args, ct) => catalog.ListCachedAsync(args.IncludeCachePath, ct));
        RegisterRequest(dispatcher, IpcOps.ModelListLoaded,
            async ct => await catalog.ListLoadedAsync(ct).ConfigureAwait(false),
            SdkHandlersJsonContext.Default.IReadOnlyListModelListItem);

        RegisterRequestWithArgs(dispatcher, IpcOps.ModelInfo,
            SdkHandlersJsonContext.Default.ModelLookupArgs,
            SdkHandlersJsonContext.Default.ModelDetail,
            (args, ct) => catalog.GetAsync(args.AliasOrId, ct));

        RegisterRequestWithArgs(dispatcher, IpcOps.CatalogGet,
            SdkHandlersJsonContext.Default.ModelLookupArgs,
            SdkHandlersJsonContext.Default.ModelDetail,
            (args, ct) => catalog.GetAsync(args.AliasOrId, ct));

        RegisterRequestWithArgs(dispatcher, IpcOps.ModelRegister,
            SdkHandlersJsonContext.Default.ModelRegisterArgs,
            SdkHandlersJsonContext.Default.ModelDetail,
            (args, ct) => catalog.RegisterAsync(args.ModelPath, args.ModelId, args.Metadata, ct));

        RegisterCommand(dispatcher, IpcOps.ModelUnregister,
            SdkHandlersJsonContext.Default.ModelLookupArgs,
            (args, ct) => catalog.UnregisterAsync(args.AliasOrId, ct));

        dispatcher.RegisterHandler(IpcOps.ModelDownload, async (req, channel, ct) =>
        {
            var args = DeserializeArgs(req, SdkHandlersJsonContext.Default.ModelDownloadArgs);
            var progress = new DownloadProgressRelay((pct, progressCt) =>
                channel.SendProgressAsync(
                        req.CorrelationId,
                        req.OpId,
                        "downloading",
                        pct,
                        null,
                        JsonElementHelpers.NullElement,
                        progressCt));
            await progress.RunAsync(
                (reporter, downloadCt) => catalog.DownloadAsync(args.AliasOrId, reporter, args.Force, downloadCt),
                ct).ConfigureAwait(false);
            await channel.SendResponseAsync(req.CorrelationId, req.OpId, JsonElementHelpers.EmptyObjectElement, ct).ConfigureAwait(false);
        });

        RegisterCommand(dispatcher, IpcOps.ModelLoad,
            SdkHandlersJsonContext.Default.ModelLookupArgs,
            (args, ct) => catalog.LoadAsync(args.AliasOrId, ct));

        RegisterCommand(dispatcher, IpcOps.ModelUnload,
            SdkHandlersJsonContext.Default.ModelLookupArgs,
            async (args, ct) =>
            {
                var modelId = await ResolveCanonicalModelIdAsync(catalog, args.AliasOrId, ct).ConfigureAwait(false);
                await chatSessions.CloseModelAsync(
                    modelId,
                    unloadCt => audio.CloseModelAsync(
                        modelId,
                        audioCt => embeddings is not null
                            ? embeddings.CloseModelAsync(
                                modelId,
                                embedCt => predictive is null
                                    ? catalog.UnloadAsync(args.AliasOrId, embedCt)
                                    : predictive.CloseModelAsync(
                                        modelId,
                                        predictiveCt => catalog.UnloadAsync(args.AliasOrId, predictiveCt),
                                        embedCt),
                                audioCt)
                            : predictive is not null
                                ? predictive.CloseModelAsync(
                                    modelId,
                                    predictiveCt => catalog.UnloadAsync(args.AliasOrId, predictiveCt),
                                    audioCt)
                                : catalog.UnloadAsync(args.AliasOrId, audioCt),
                        unloadCt),
                    ct).ConfigureAwait(false);
            });

        RegisterCommand(dispatcher, IpcOps.CacheRemove,
            SdkHandlersJsonContext.Default.ModelLookupArgs,
            (args, ct) => catalog.RemoveFromCacheAsync(args.AliasOrId, ct));

        dispatcher.RegisterHandler(IpcOps.ChatComplete, async (req, channel, ct) =>
        {
            var args = DeserializeArgs(req, SdkHandlersJsonContext.Default.ChatCompleteArgs);
            // Diagnostic: the wall time between this log and the
            // "first token sent" log below is the SDK's first-token
            // latency. The wall time between the CLI submitting the
            // request and "first token sent" is the IPC overhead.
            // Both are surfaced at Debug so production logs aren't
            // noisy; enable Foundry.Daemon.Chat=Debug to measure.
            chatLog.LogDebug(
                "Chat completion request received, alias={AliasOrId} session={SessionId} corr={CorrelationId}",
                args.AliasOrId,
                args.SessionId,
                req.CorrelationId);
            if (string.IsNullOrWhiteSpace(args.SessionId))
            {
                await SendInvalidArgsAsync(req, channel,
                    "chat.complete requires a non-empty session_id.", ct).ConfigureAwait(false);
                return;
            }

            string modelId;
            Func<CancellationToken, Task<IChatSession>> createSessionAsync;
            if (chat is ChatService sdkChat)
            {
                var model = await sdkChat.ResolveModelAsync(args.AliasOrId, ct).ConfigureAwait(false);
                modelId = model.Id;
                createSessionAsync = createCt => ChatService.CreateSessionAsync(model, createCt);
            }
            else
            {
                modelId = await ResolveCanonicalModelIdAsync(catalog, args.AliasOrId, ct).ConfigureAwait(false);
                createSessionAsync = createCt => chat.CreateSessionAsync(args.AliasOrId, createCt);
            }
            await using var operation = await chatSessions.AcquireAsync(
                args.SessionId, args.AliasOrId, modelId, args.AllowCreate, createSessionAsync, ct).ConfigureAwait(false);
            var firstTokenSent = false;
            ChatResponse? terminal = null;
            await foreach (var chunk in operation.Session.StreamCompletionAsync(args.Messages, args.Options, ct).ConfigureAwait(false))
            {
                if (chunk.IsTerminal)
                {
                    if (terminal is not null)
                    {
                        throw new Foundry.Core.Errors.ServerException(
                            "The chat stream produced more than one terminal response.");
                    }

                    terminal = chunk;
                    continue;
                }

                if (terminal is not null)
                {
                    throw new Foundry.Core.Errors.ServerException(
                        "The chat stream produced content after its terminal response.");
                }

                var payload = JsonSerializer.SerializeToElement(chunk, SdkHandlersJsonContext.Default.ChatResponse);
                await channel.SendStreamEventAsync(req.CorrelationId, req.OpId, "token", payload, ct).ConfigureAwait(false);
                if (!firstTokenSent)
                {
                    firstTokenSent = true;
                    chatLog.LogDebug(
                        "Chat first token sent, alias={AliasOrId} corr={CorrelationId}",
                        args.AliasOrId,
                        req.CorrelationId);
                }
            }

            if (terminal is null)
            {
                throw new Foundry.Core.Errors.ServerException(
                    "The chat stream ended without a terminal response.");
            }

            var terminalPayload = JsonSerializer.SerializeToElement(
                terminal!,
                SdkHandlersJsonContext.Default.ChatResponse);
            await channel.SendResponseAsync(
                req.CorrelationId,
                req.OpId,
                terminalPayload,
                ct).ConfigureAwait(false);
        });

        dispatcher.RegisterHandler(IpcOps.ChatClose, async (req, channel, ct) =>
        {
            var args = DeserializeArgs(req, SdkHandlersJsonContext.Default.ChatCloseArgs);
            if (string.IsNullOrWhiteSpace(args.SessionId))
            {
                await SendInvalidArgsAsync(req, channel,
                    "chat.close requires a non-empty session_id.", ct).ConfigureAwait(false);
                return;
            }

            await chatSessions.CloseAsync(args.SessionId, args.WaitForCleanup, ct).ConfigureAwait(false);
            await channel.SendResponseAsync(req.CorrelationId, req.OpId,
                JsonElementHelpers.EmptyObjectElement, ct).ConfigureAwait(false);
        });

        if (responses is not null)
        {
            var conversations = new ConcurrentDictionary<string, (IpcResponseChannel Owner,
                ResponsesConversation Conversation, Action Unregister)>(StringComparer.Ordinal);

            async ValueTask CloseResponsesAsync(string ownerId)
            {
                if (conversations.TryRemove(ownerId, out var entry))
                {
                    entry.Unregister();
                    await entry.Conversation.CleanupAsync().ConfigureAwait(false);
                }
            }

            dispatcher.RegisterHandler(IpcOps.ResponsesOpen, async (req, channel, ct) =>
            {
                if (channel is not IpcResponseChannel connection)
                {
                    throw new InvalidOperationException("Responses ownership requires an IPC connection.");
                }

                if (connection.IsResponsesOwner)
                {
                    await SendInvalidArgsAsync(req, channel, "This IPC connection already has a Responses owner slot.", ct)
                        .ConfigureAwait(false);
                    return;
                }
                if (!connection.TryReserveResponsesOwnerSlot())
                {
                    await channel.SendErrorAsync(req.CorrelationId, req.OpId, IpcErrorKinds.ResponsesOwnerLimit,
                        "The daemon has reached its limit of open image-chat conversations.",
                        JsonElementHelpers.NullElement, ct).ConfigureAwait(false);
                    return;
                }

                var ownerId = Guid.NewGuid().ToString("N");
                var conversation = new ResponsesConversation(responses, chatLog, TimeSpan.FromSeconds(5));
                var unregister = connection.RegisterDisconnectCleanup(() => CloseResponsesAsync(ownerId));
                conversations[ownerId] = (connection, conversation, unregister);
                try
                {
                    var payload = JsonSerializer.SerializeToElement(
                        new ResponsesOpenResponse(ownerId), SdkHandlersJsonContext.Default.ResponsesOpenResponse);
                    await channel.SendResponseAsync(req.CorrelationId, req.OpId, payload, ct).ConfigureAwait(false);
                }
                catch
                {
                    try
                    {
                        await CloseResponsesAsync(ownerId).ConfigureAwait(false);
                    }
                    finally
                    {
                        connection.ReleaseResponsesOwnerSlot();
                    }
                    throw;
                }
            });

            dispatcher.RegisterHandler(IpcOps.ResponsesClose, async (req, channel, ct) =>
            {
                var args = DeserializeArgs(req, SdkHandlersJsonContext.Default.ResponsesCloseArgs);
                if (args.OwnerId is null || !conversations.TryGetValue(args.OwnerId, out var entry)
                    || !ReferenceEquals(entry.Owner, channel))
                {
                    await SendOwnerClosedAsync(req, channel, ct).ConfigureAwait(false);
                    return;
                }
                await CloseResponsesAsync(args.OwnerId).ConfigureAwait(false);
                await channel.SendResponseAsync(req.CorrelationId, req.OpId, JsonElementHelpers.EmptyObjectElement, ct)
                    .ConfigureAwait(false);
            });

            static Task SendOwnerClosedAsync(IpcRequest req, IIpcResponseChannel channel, CancellationToken ct) =>
                channel.SendErrorAsync(req.CorrelationId, req.OpId, IpcErrorKinds.ResponsesOwnerClosed,
                    "The owning Responses connection is no longer available.", JsonElementHelpers.NullElement, ct);

            dispatcher.RegisterHandler(IpcOps.ResponsesComplete, async (req, channel, ct) =>
            {
                var args = DeserializeArgs(req, SdkHandlersJsonContext.Default.ResponsesCompleteArgs);
                if (args.OwnerId is null)
                {
                    await CompleteResponsesAsync(req, channel, args, conversation: null, ct).ConfigureAwait(false);
                    return;
                }
                if (!conversations.TryGetValue(args.OwnerId, out var entry)
                    || !await entry.Conversation.RunTurnAsync(
                        turnToken => CompleteResponsesAsync(req, channel, args, entry.Conversation, turnToken), ct)
                        .ConfigureAwait(false))
                {
                    await SendOwnerClosedAsync(req, channel, ct).ConfigureAwait(false);
                }
            });

            async Task CompleteResponsesAsync(
                IpcRequest req,
                IIpcResponseChannel channel,
                ResponsesCompleteArgs args,
                ResponsesConversation? conversation,
                CancellationToken ct)
            {
                chatLog.LogDebug(
                    "Responses completion request received, alias={AliasOrId} corr={CorrelationId} prev={Previous}",
                    args.AliasOrId,
                    req.CorrelationId,
                    args.PreviousResponseId is null ? "none" : "yes");
                await using var session = await responses.CreateSessionAsync(args.AliasOrId, ct).ConfigureAwait(false);
                JsonElement? terminal = null;
                string? terminalResponseId = null;
                string? terminalCatalogName = null;
                var firstTokenSent = false;
                await foreach (var chunk in session.StreamResponseAsync(args.Input, args.PreviousResponseId, args.Options, ct).ConfigureAwait(false))
                {
                    var payload = JsonSerializer.SerializeToElement(chunk, SdkHandlersJsonContext.Default.ResponseChunk);
                    if (chunk.ResponseId is not null)
                    {
                        if (terminal is not null)
                        {
                            throw new Foundry.Core.Errors.ServerException(
                                "The local Responses server stream produced more than one terminal response.");
                        }

                        terminal = payload;
                        terminalResponseId = chunk.ResponseId;
                        terminalCatalogName = chunk.CatalogName;
                        continue;
                    }
                    if (terminal is not null)
                    {
                        throw new Foundry.Core.Errors.ServerException(
                            "The local Responses server stream produced content after its terminal response.");
                    }
                    await channel.SendStreamEventAsync(req.CorrelationId, req.OpId, "token", payload, ct).ConfigureAwait(false);
                    if (!firstTokenSent)
                    {
                        firstTokenSent = true;
                        chatLog.LogDebug(
                            "Responses first token sent, alias={AliasOrId} corr={CorrelationId}",
                            args.AliasOrId,
                            req.CorrelationId);
                    }
                }

                if (terminal is null)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new Foundry.Core.Errors.ServerException(
                        "The local Responses server stream ended without a terminal 'response.completed' event.");
                }

                try
                {
                    await channel.SendResponseAsync(
                        req.CorrelationId,
                        req.OpId,
                        terminal.Value,
                        ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
                {
                    await DeleteTerminalAsync().ConfigureAwait(false);
                    throw;
                }
                if (args.PreviousResponseId is null && conversation is not null
                    && !conversation.TryTrackRoot(terminalResponseId!, terminalCatalogName))
                {
                    // A turn that outlasts the drain is responsible for a root it creates late.
                    await DeleteTerminalAsync().ConfigureAwait(false);
                }

                Task DeleteTerminalAsync() => ResponsesCleanup.DeleteBestEffortAsync(
                    terminalResponseId!,
                    (responseId, cleanupToken) => responses.DeleteResponseAsync(responseId, terminalCatalogName, cleanupToken),
                    chatLog);
            }

            dispatcher.RegisterHandler(IpcOps.ResponsesDelete, async (req, channel, ct) =>
            {
                var args = DeserializeArgs(req, SdkHandlersJsonContext.Default.ResponsesDeleteArgs);
                if (string.IsNullOrWhiteSpace(args.ResponseId))
                {
                    await SendInvalidArgsAsync(
                        req,
                        channel,
                        "responses.delete requires a non-empty response_id.",
                        ct).ConfigureAwait(false);
                    return;
                }

                if (args.CatalogName is not null &&
                    !string.Equals(args.CatalogName, "public", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(args.CatalogName, "local", StringComparison.OrdinalIgnoreCase))
                {
                    await SendInvalidArgsAsync(
                        req, channel, "responses.delete catalog_name must be 'public' or 'local'.", ct).ConfigureAwait(false);
                    return;
                }

                await responses.DeleteResponseAsync(args.ResponseId, args.CatalogName, ct).ConfigureAwait(false);
                await channel.SendResponseAsync(
                    req.CorrelationId,
                    req.OpId,
                    JsonElementHelpers.EmptyObjectElement,
                    ct).ConfigureAwait(false);
            });
        }

        // ---- audio ops ----------------------------------------------------

        dispatcher.RegisterHandler(IpcOps.AudioTranscribeFile, async (req, channel, ct) =>
        {
            var args = DeserializeArgs(req, SdkHandlersJsonContext.Default.AudioTranscribeFileArgs);
            var modelId = await ResolveCanonicalModelIdAsync(catalog, args.AliasOrId, ct).ConfigureAwait(false);
            await foreach (var evt in audio.StreamFileAsync(
                args.AliasOrId,
                modelId,
                args.FilePath,
                args.Language,
                ct).ConfigureAwait(false))
            {
                var payload = JsonSerializer.SerializeToElement(evt, SdkHandlersJsonContext.Default.TranscriptionEvent);
                await channel.SendStreamEventAsync(req.CorrelationId, req.OpId, "transcript", payload, ct).ConfigureAwait(false);
            }
            await channel.SendResponseAsync(req.CorrelationId, req.OpId, JsonElementHelpers.EmptyObjectElement, ct).ConfigureAwait(false);
        });

        dispatcher.RegisterHandler(IpcOps.AudioLiveOpen, async (req, channel, ct) =>
        {
            var args = DeserializeArgs(req, SdkHandlersJsonContext.Default.AudioLiveOpenArgs);
            // Diagnostic: live session open is on the critical path for
            // press-to-first-event latency; the wall time between this
            // log and the first audio.live.events stream event is the
            // SDK's first-segment latency for streaming speech models.
            log.LogDebug(
                "Audio live.open received, alias={AliasOrId} corr={CorrelationId}",
                args.AliasOrId,
                req.CorrelationId);
            var modelId = await ResolveCanonicalModelIdAsync(catalog, args.AliasOrId, ct).ConfigureAwait(false);
            var session = (AudioService.LiveSession)await audio.OpenLiveSessionAsync(
                args.AliasOrId,
                modelId,
                args.Language,
                ct).ConfigureAwait(false);
            try
            {
                if (channel is IpcResponseChannel connection)
                {
                    session.SetDisconnectCleanupRegistration(connection.RegisterDisconnectCleanup(session.DisposeAsync));
                }
                var resp = new AudioLiveOpenResponse(session.SessionId);
                var payload = JsonSerializer.SerializeToElement(resp, SdkHandlersJsonContext.Default.AudioLiveOpenResponse);
                await channel.SendResponseAsync(req.CorrelationId, req.OpId, payload, ct).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    // The client cannot close a session whose id was not delivered.
                    using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await session.CloseAsync(cleanupCts.Token).ConfigureAwait(false);
                }
                catch (Exception cleanupEx)
                {
                    log.LogWarning(cleanupEx,
                        "Could not clean up undelivered audio session {SessionId}.", session.SessionId);
                }
                throw;
            }
            log.LogDebug(
                "Audio live.open ready, session={SessionId} corr={CorrelationId}",
                session.SessionId,
                req.CorrelationId);
        });

        dispatcher.RegisterHandler(IpcOps.AudioLiveAppend, async (req, channel, ct) =>
        {
            var args = DeserializeArgs(req, SdkHandlersJsonContext.Default.AudioLiveAppendArgs);
            if (string.IsNullOrWhiteSpace(args.SessionId))
            {
                await SendInvalidArgsAsync(req, channel, "audio.live.append requires a non-empty session_id.", ct).ConfigureAwait(false);
                return;
            }
            if (args.Pcm is null || args.Pcm.Length == 0)
            {
                await SendInvalidArgsAsync(req, channel, "audio.live.append requires a non-empty pcm payload.", ct).ConfigureAwait(false);
                return;
            }
            log.LogDebug(
                "Audio append received: session={SessionId} bytes={Bytes}",
                args.SessionId,
                args.Pcm.Length);
            var session = audio.GetLiveSession(args.SessionId);
            if (session is null)
            {
                await SendInvalidArgsAsync(req, channel, $"Audio live session '{args.SessionId}' was not found.", ct).ConfigureAwait(false);
                return;
            }
            await session.AppendAsync(args.Pcm, ct).ConfigureAwait(false);
            await channel.SendResponseAsync(req.CorrelationId, req.OpId, JsonElementHelpers.EmptyObjectElement, ct).ConfigureAwait(false);
        });

        dispatcher.RegisterHandler(IpcOps.AudioLiveStop, async (req, channel, ct) =>
        {
            var args = DeserializeArgs(req, SdkHandlersJsonContext.Default.AudioLiveStopArgs);
            if (string.IsNullOrWhiteSpace(args.SessionId))
            {
                await SendInvalidArgsAsync(req, channel, "audio.live.stop requires a non-empty session_id.", ct).ConfigureAwait(false);
                return;
            }
            log.LogDebug("Audio live.stop received for session={SessionId}", args.SessionId);
            var session = audio.GetLiveSession(args.SessionId);
            if (session is not null)
            {
                var stopped = false;
                try
                {
                    await session.StopAsync(ct).ConfigureAwait(false);
                    stopped = true;
                }
                finally
                {
                    // Preserve a stop failure, but never hide a sole cleanup failure.
                    try { await session.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception disposeEx) when (!stopped)
                    {
                        log.LogWarning(disposeEx, "Audio live session dispose threw during failed stop for session={SessionId}", args.SessionId);
                    }
                }
            }
            else
            {
                log.LogDebug("Audio live.stop session={SessionId} not found; treating stop as idempotent.", args.SessionId);
            }
            await channel.SendResponseAsync(req.CorrelationId, req.OpId, JsonElementHelpers.EmptyObjectElement, ct).ConfigureAwait(false);
        });

        dispatcher.RegisterHandler(IpcOps.AudioLiveEvents, async (req, channel, ct) =>
        {
            var args = DeserializeArgs(req, SdkHandlersJsonContext.Default.AudioLiveEventsArgs);
            if (string.IsNullOrWhiteSpace(args.SessionId))
            {
                await SendInvalidArgsAsync(req, channel, "audio.live.events requires a non-empty session_id.", ct).ConfigureAwait(false);
                return;
            }
            var session = audio.GetLiveSession(args.SessionId);
            if (session is null)
            {
                await SendInvalidArgsAsync(req, channel, $"Audio live session '{args.SessionId}' was not found.", ct).ConfigureAwait(false);
                return;
            }
            log.LogDebug("Audio events subscription opened for session={SessionId}", args.SessionId);
            try
            {
                await foreach (var evt in session.ReadEventsAsync(ct).ConfigureAwait(false))
                {
                    var payload = JsonSerializer.SerializeToElement(evt, SdkHandlersJsonContext.Default.TranscriptionEvent);
                    await channel.SendStreamEventAsync(req.CorrelationId, req.OpId, "transcript", payload, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                log.LogDebug("Audio events subscription closed for session={SessionId}", args.SessionId);
            }
            await channel.SendResponseAsync(req.CorrelationId, req.OpId, JsonElementHelpers.EmptyObjectElement, ct).ConfigureAwait(false);
            log.LogDebug("Audio events handler completed for session={SessionId}", args.SessionId);
        });

        RegisterRequestWithArgs(dispatcher, IpcOps.AudioLiveSupported,
            SdkHandlersJsonContext.Default.AudioLiveSupportedArgs,
            SdkHandlersJsonContext.Default.AudioLiveSupportedResponse,
            async (args, ct) =>
            {
                var modelId = await ResolveCanonicalModelIdAsync(catalog, args.AliasOrId, ct).ConfigureAwait(false);
                return new AudioLiveSupportedResponse(
                    await audio.IsLiveSupportedAsync(args.AliasOrId, modelId, ct).ConfigureAwait(false));
            });

        return chatSessions;
    }

    private static async Task<string> ResolveCanonicalModelIdAsync(
        IModelCatalogService catalog,
        string aliasOrId,
        CancellationToken cancellationToken)
    {
        var modelId = await catalog.ResolveModelIdAsync(aliasOrId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw new ModelNotFoundException(aliasOrId);
        }
        return modelId;
    }

    private static Task SendInvalidArgsAsync(
        IpcRequest req,
        IIpcResponseChannel channel,
        string message,
        CancellationToken cancellationToken)
        => channel.SendErrorAsync(
            req.CorrelationId,
            req.OpId,
            IpcErrorKinds.InvalidArgs,
            message,
            JsonElementHelpers.NullElement,
            cancellationToken);

    private static void RegisterRequest<T>(
        IpcDispatcher dispatcher,
        string op,
        Func<CancellationToken, Task<T>> handler,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> jsonTypeInfo)
    {
        dispatcher.RegisterHandler(op, async (req, channel, ct) =>
        {
            var result = await handler(ct).ConfigureAwait(false);
            var payload = JsonSerializer.SerializeToElement(result, jsonTypeInfo);
            await channel.SendResponseAsync(req.CorrelationId, req.OpId, payload, ct).ConfigureAwait(false);
        });
    }

    private static void RegisterRequestWithArgs<TArgs, TResult>(
        IpcDispatcher dispatcher,
        string op,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> argsType,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> resultType,
        Func<TArgs, CancellationToken, Task<TResult>> handler)
    {
        dispatcher.RegisterHandler(op, async (req, channel, ct) =>
        {
            var args = DeserializeArgs(req, argsType);
            var result = await handler(args, ct).ConfigureAwait(false);
            var payload = JsonSerializer.SerializeToElement(result, resultType);
            await channel.SendResponseAsync(req.CorrelationId, req.OpId, payload, ct).ConfigureAwait(false);
        });
    }

    private static void RegisterCommand<TArgs>(
        IpcDispatcher dispatcher,
        string op,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> argsType,
        Func<TArgs, CancellationToken, Task> handler)
    {
        dispatcher.RegisterHandler(op, async (req, channel, ct) =>
        {
            var args = DeserializeArgs(req, argsType);
            await handler(args, ct).ConfigureAwait(false);
            await channel.SendResponseAsync(req.CorrelationId, req.OpId, JsonElementHelpers.EmptyObjectElement, ct).ConfigureAwait(false);
        });
    }

    private static T DeserializeArgs<T>(IpcRequest req, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> jsonTypeInfo)
    {
        var value = JsonSerializer.Deserialize(req.Args, jsonTypeInfo);
        return value ?? throw new ArgumentException($"Invalid arguments for op '{req.OpId}'.");
    }
}
