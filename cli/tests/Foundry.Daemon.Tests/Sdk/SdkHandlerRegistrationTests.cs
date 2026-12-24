// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Ipc;
using Foundry.Daemon.Sdk;
using Microsoft.AI.Foundry.Local;
using Microsoft.Extensions.Logging;
using NSubstitute;
using MicrosoftLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class SdkHandlerRegistrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AudioLiveOpen_FailedDelivery_DrainsThenDisposesSession(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var backend = new FakeAudioBackend();
        await using var audio = new AudioService(backend);
        var dispatcher = ReadyDispatcher();
        await using var sessions = SdkHandlerRegistration.RegisterAll(
            dispatcher, CatalogWith(("speech", "speech-id")), new FakeChat(), audio);
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = new CapturingChannel
        {
            CaptureErrors = true,
            BeforeResponse = () =>
            {
                Assert.Single(backend.OpenedSessions).StopDelay = releaseStop.Task;
                if (cancel)
                {
                    cancellation.Cancel();
                }
                else
                {
                    throw new IOException("open response failed");
                }
            },
        };
        var dispatch = dispatcher.DispatchAsync(
            Request(IpcOps.AudioLiveOpen, new AudioLiveOpenArgs("speech", null)),
            channel, cancellation.Token);
        var inner = Assert.Single(backend.OpenedSessions);
        Exception? failure;
        try
        {
            var completed = await Task.WhenAny(inner.StopStarted.Task, dispatch).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(inner.StopStarted.Task, completed);
            Assert.False(inner.DisposeStarted.Task.IsCompleted);
            Assert.False(inner.StopCancellationToken.IsCancellationRequested);
            Assert.False(dispatch.IsCompleted);
        }
        finally
        {
            releaseStop.TrySetResult();
            failure = await Record.ExceptionAsync(() => dispatch);
        }

        if (cancel)
        {
            Assert.IsAssignableFrom<OperationCanceledException>(failure);
        }
        else
        {
            Assert.Null(failure);
            Assert.Equal("open response failed", Assert.Single(channel.Errors).Message);
        }
        Assert.Empty(channel.Responses);
        Assert.Equal(1, inner.StopCalls);
        Assert.Equal(1, inner.DisposeCalls);
        Assert.False(inner.DisposedBeforeStopCompleted);
        Assert.Empty(audio.ActiveSessionIds);
    }

    [Fact]
    public async Task AudioLiveOpen_CleanupFailure_PreservesDeliveryFailure()
    {
        var backend = new FakeAudioBackend();
        await using var audio = new AudioService(backend);
        var dispatcher = ReadyDispatcher();
        await using var sessions = SdkHandlerRegistration.RegisterAll(
            dispatcher, CatalogWith(("speech", "speech-id")), new FakeChat(), audio);
        var channel = new CapturingChannel
        {
            CaptureErrors = true,
            BeforeResponse = () =>
            {
                var inner = Assert.Single(backend.OpenedSessions);
                inner.DisposeException = new IOException("cleanup failed");
                inner.ReleaseNativeResourcesOnDisposeFailure = true;
                throw new IOException("open response failed");
            },
        };

        await dispatcher.DispatchAsync(
            Request(IpcOps.AudioLiveOpen, new AudioLiveOpenArgs("speech", null)),
            channel, CancellationToken.None);

        Assert.Equal("open response failed", Assert.Single(channel.Errors).Message);
        Assert.Equal(1, Assert.Single(backend.OpenedSessions).DisposeCalls);
        Assert.Empty(channel.Responses);
        Assert.Empty(audio.ActiveSessionIds);
    }

    [Theory]
    [InlineData(false, true, "dispose failed")]
    [InlineData(true, false, "stop failed")]
    [InlineData(true, true, "stop failed")]
    public async Task AudioLiveStop_PreservesPrimaryFailure(
        bool stopFails, bool disposeFails, string expectedMessage)
    {
        var backend = new FakeAudioBackend();
        await using var audio = new AudioService(backend);
        var dispatcher = ReadyDispatcher();
        await using var sessions = SdkHandlerRegistration.RegisterAll(
            dispatcher, CatalogWith(("speech", "speech-id")), new FakeChat(), audio);
        var live = (AudioService.LiveSession)await audio.OpenLiveSessionAsync("speech", cancellationToken: CancellationToken.None);
        var inner = Assert.Single(backend.OpenedSessions);
        inner.StopException = stopFails ? new IOException("stop failed") : null;
        inner.DisposeException = disposeFails ? new IOException("dispose failed") : null;
        inner.ReleaseNativeResourcesOnDisposeFailure = true;
        var channel = new CapturingChannel { CaptureErrors = true };

        await dispatcher.DispatchAsync(
            Request(IpcOps.AudioLiveStop, new AudioLiveStopArgs(live.SessionId)),
            channel, CancellationToken.None);

        Assert.Empty(channel.Responses);
        Assert.Equal(expectedMessage, Assert.Single(channel.Errors).Message);
        Assert.Equal(1, inner.StopCalls);
        Assert.Equal(1, inner.DisposeCalls);
        Assert.False(inner.DisposedBeforeStopCompleted);
        Assert.Empty(audio.ActiveSessionIds);
    }

    [Fact]
    public async Task EmbeddingGenerate_Handler_ReturnsTypedOrderedVectors()
    {
        var catalog = CatalogWith(("embedding", "embedding-cpu:1"));
        var backend = Substitute.For<IEmbeddingService>();
        backend.GenerateAsync("embedding-cpu:1", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new EmbeddingResult("embedding-cpu:1", [new[] { 1f }, new[] { 2f }], 2, 2));
        await using var embeddings = new EmbeddingService(catalog, backend);
        var dispatcher = ReadyDispatcher();
        await using var audio = NewAudio();
        await using var sessions = SdkHandlerRegistration.RegisterAll(
            dispatcher, catalog, new FakeChat(), audio, embeddings: embeddings);
        var channel = new CapturingChannel();

        var request = new IpcRequest(IpcOps.EmbeddingGenerate,
            JsonSerializer.SerializeToElement(new EmbeddingGenerateArgs("embedding", ["hello", "world"]),
                SdkHandlersJsonContext.Default.EmbeddingGenerateArgs))
        {
            CorrelationId = "cid",
        };
        await dispatcher.DispatchAsync(request, channel, CancellationToken.None);

        var result = JsonSerializer.Deserialize(Assert.Single(channel.Responses),
            SdkHandlersJsonContext.Default.EmbeddingResult)!;
        Assert.Equal("embedding-cpu:1", result.Model);
        Assert.Equal(2f, result.Embeddings[1][0]);
        Assert.Empty(channel.StreamEvents);
        await backend.Received(1).GenerateAsync("embedding-cpu:1",
            Arg.Is<IReadOnlyList<string>>(x => x.SequenceEqual(new[] { "hello", "world" })), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void ChatService_VisibleFinalText_ReturnsOnlyOrdinaryAssistantContent()
    {
        using var direct = new TextItem("direct");
        using var assistant = new MessageItem(
            MessageRole.Assistant,
            [
                new TextItem("answer"),
                new TextItem("hidden", TextItemType.Reasoning),
                new TextItem("{\"opaque\":true}", TextItemType.OpenAIJson),
            ]);
        using var user = MessageItem.User("prompt");

        var text = ChatService.GetVisibleFinalText([direct, assistant, user]);

        Assert.Equal("answer", text);
    }

    [Fact]
    public void ChatService_VisibleFinalText_ReturnsEmptyForReasoningOnly()
    {
        using var reasoning = new TextItem("hidden", TextItemType.Reasoning);

        var text = ChatService.GetVisibleFinalText([reasoning]);

        Assert.Equal(string.Empty, text);
    }

    [Fact]
    public void ChatService_NoVisibleTextAtTokenLimit_AllowsTerminalMetadata()
    {
        var exception = Record.Exception(() =>
            ChatService.ThrowIfNoVisibleAssistantText(" \r\n", FinishReason.Length));

        Assert.Null(exception);
    }

    [Theory]
    [InlineData(FinishReason.Stop)]
    [InlineData(FinishReason.ToolCalls)]
    public void ChatService_NoVisibleTextAtOtherTerminal_ThrowsError(FinishReason finishReason)
    {
        var exception = Assert.Throws<Foundry.Core.Errors.ServerException>(() =>
            ChatService.ThrowIfNoVisibleAssistantText(string.Empty, finishReason));

        Assert.Contains("without producing visible assistant text", exception.Message);
    }

    [Fact]
    public async Task CatalogList_Handler_Returns_ModelDtos()
    {
        var dispatcher = ReadyDispatcher();
        var catalog = new FakeCatalog
        {
            ListResult = new[]
            {
                new ModelListItem { Alias = "phi", Id = "phi-cpu", DisplayName = "Phi" },
            },
        };
        var channel = new CapturingChannel();
        SdkHandlerRegistration.RegisterAll(dispatcher, catalog, new FakeChat(), NewAudio(), new FakeResponses());

        await dispatcher.DispatchAsync(Request(IpcOps.CatalogList, new EmptyArgs()), channel, CancellationToken.None);

        var response = Assert.Single(channel.Responses);
        var models = JsonSerializer.Deserialize(response, SdkTestJsonContext.Default.IReadOnlyListModelListItem);
        Assert.NotNull(models);
        Assert.Equal("phi", Assert.Single(models!).Alias);
    }

    [Theory]
    [InlineData("vision-language", ModelType.Multimodal)]
    [InlineData("vision-language-chat", ModelType.Multimodal)]
    [InlineData("Vision_Language_Chat", ModelType.Multimodal)]
    [InlineData("chat-completion", ModelType.Chat)]
    [InlineData("automatic-speech-recognition", ModelType.Speech)]
    [InlineData("text-embedding", ModelType.Embedding)]
    [InlineData("future-model-task", ModelType.Unknown)]
    [InlineData("vision-chat", ModelType.Unknown)]
    public async Task CatalogList_Handler_MapsSdkTaskMetadata(string task, ModelType expected)
    {
        var sdkModel = Substitute.For<IModel>();
        sdkModel.Alias.Returns("model");
        sdkModel.Id.Returns("model:1");
        sdkModel.Info.Returns(new ModelInfo
        {
            Id = "model:1",
            Name = "model",
            Alias = "model",
            ProviderType = "provider",
            Uri = "uri",
            Task = task,
            ModelType = "ONNX",
            Runtime = new Runtime { DeviceType = DeviceType.CPU, ExecutionProvider = "CPUExecutionProvider" },
        });
        sdkModel.Variants.Returns([sdkModel]);

        var sdkCatalog = Substitute.For<ICatalog>();
        sdkCatalog.ListModelsAsync(Arg.Any<CancellationToken>()).Returns([sdkModel]);
        sdkCatalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([]);
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, Arg.Any<CancellationToken>()).Returns(sdkCatalog);
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>()).Returns(Substitute.For<ICatalog>());

        var dispatcher = ReadyDispatcher();
        var channel = new CapturingChannel();
        SdkHandlerRegistration.RegisterAll(
            dispatcher,
            new ModelCatalogService(provider),
            new FakeChat(),
            NewAudio(),
            new FakeResponses());

        await dispatcher.DispatchAsync(
            Request(IpcOps.CatalogList, new EmptyArgs()),
            channel,
            CancellationToken.None);

        var models = JsonSerializer.Deserialize(
            Assert.Single(channel.Responses),
            SdkTestJsonContext.Default.IReadOnlyListModelListItem);
        Assert.Equal(expected, Assert.Single(models!).Type);
    }

    [Fact]
    public async Task ModelDownload_Handler_Relays_Progress()
    {
        var dispatcher = ReadyDispatcher();
        var catalog = new FakeCatalog();
        var channel = new CapturingChannel();
        SdkHandlerRegistration.RegisterAll(dispatcher, catalog, new FakeChat(), NewAudio(), new FakeResponses());

        await dispatcher.DispatchAsync(
            Request(IpcOps.ModelDownload, new ModelDownloadArgs("phi", Force: true)),
            channel,
            CancellationToken.None);

        Assert.Equal(("downloading", 12.5), Assert.Single(channel.Progresses));
        Assert.Single(channel.Responses);
        Assert.Equal("phi", catalog.DownloadedAlias);
        Assert.True(catalog.DownloadForce);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ModelRegisterAndUnregister_Handlers_ForwardByomOperations(bool? toolCalling, bool? reasoning)
    {
        var dispatcher = ReadyDispatcher();
        var catalog = new FakeCatalog();
        var channel = new CapturingChannel();
        SdkHandlerRegistration.RegisterAll(dispatcher, catalog, new FakeChat(), NewAudio(), new FakeResponses());
        var metadata = new ModelRegistrationMetadata("chat-completion", "Local model",
            SupportsToolCalling: toolCalling, SupportsReasoning: reasoning);

        await dispatcher.DispatchAsync(
            Request(IpcOps.ModelRegister, new ModelRegisterArgs(@"C:\models\local", "local:1", metadata)),
            channel,
            CancellationToken.None);
        await dispatcher.DispatchAsync(
            Request(IpcOps.ModelUnregister, new ModelLookupArgs("local:1")),
            channel,
            CancellationToken.None);

        var registered = JsonSerializer.Deserialize(
            channel.Responses[0],
            SdkTestJsonContext.Default.ModelDetail);
        Assert.Equal("local:1", registered!.Id);
        Assert.Equal(@"C:\models\local", catalog.RegisteredPath);
        Assert.Equal(metadata, catalog.RegisteredMetadata);
        Assert.Equal("local:1", catalog.UnregisteredAliasOrId);
        Assert.Equal(JsonValueKind.Object, channel.Responses[1].ValueKind);
        Assert.Empty(channel.Responses[1].EnumerateObject());
    }

    [Fact]
    public async Task ChatComplete_Handler_Relays_StreamEvents()
    {
        var dispatcher = ReadyDispatcher();
        var channel = new CapturingChannel();
        SdkHandlerRegistration.RegisterAll(
            dispatcher, CatalogWith(("phi", "phi-id")), new FakeChat(), NewAudio(), new FakeResponses());

        await dispatcher.DispatchAsync(
            Request(IpcOps.ChatComplete, new ChatCompleteArgs("phi", "session-1", [new ChatMessage { Role = ChatRole.User, Content = "hi" }])),
            channel,
            CancellationToken.None);

        var evt = Assert.Single(channel.StreamEvents);
        Assert.Equal("token", evt.eventType);
        var chunk = JsonSerializer.Deserialize(evt.payload, SdkTestJsonContext.Default.ChatResponse);
        Assert.Equal("hello", chunk!.ContentDelta);
        Assert.False(chunk.IsTerminal);

        var response = Assert.Single(channel.Responses);
        var terminal = JsonSerializer.Deserialize(response, SdkTestJsonContext.Default.ChatResponse);
        Assert.NotNull(terminal);
        Assert.True(terminal!.IsTerminal);
        Assert.Equal("stop", terminal.FinishReason);
        Assert.Equal(4, terminal.PromptTokens);
        Assert.Equal(2, terminal.CompletionTokens);
    }

    [Theory]
    [InlineData(CatalogType.Public)]
    [InlineData(CatalogType.Local)]
    public async Task ChatComplete_ResolvesModelOnceBeforeSessionCreation(CatalogType owner)
    {
        var model = Substitute.For<IModel>();
        model.Id.Returns("phi-id");
        model.LoadAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("load probe")));
        var publicCatalog = Substitute.For<ICatalog>();
        var localCatalog = Substitute.For<ICatalog>();
        foreach (var sdkCatalog in new[] { publicCatalog, localCatalog })
        {
            sdkCatalog.GetModelAsync("phi", Arg.Any<CancellationToken>()).Returns((IModel?)null);
            sdkCatalog.GetModelVariantAsync("phi", Arg.Any<CancellationToken>()).Returns((IModel?)null);
            sdkCatalog.ListModelsAsync(Arg.Any<CancellationToken>()).Returns([]);
        }
        var owningCatalog = owner == CatalogType.Public ? publicCatalog : localCatalog;
        owningCatalog.GetModelAsync("phi", Arg.Any<CancellationToken>()).Returns(model);
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, Arg.Any<CancellationToken>()).Returns(publicCatalog);
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>()).Returns(localCatalog);
        var dispatcher = ReadyDispatcher();
        await using var registry = SdkHandlerRegistration.RegisterAll(
            dispatcher, new ModelCatalogService(provider), new ChatService(provider), NewAudio());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DispatchAsync(dispatcher, IpcOps.ChatComplete, ChatArgs("phi", "session"), new CapturingChannel()));

        Assert.Equal("load probe", error.Message);
        await model.Received(1).LoadAsync(Arg.Any<CancellationToken>());
        await publicCatalog.Received(1).GetModelAsync("phi", Arg.Any<CancellationToken>());
        await localCatalog.Received(1).GetModelAsync("phi", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(CatalogType.Public)]
    [InlineData(CatalogType.Local)]
    public async Task ChatComplete_ExistingSession_RechecksCatalogCollisionsOnEveryRequest(CatalogType owner)
    {
        var model = Substitute.For<IModel>();
        model.Id.Returns("phi-id");
        var collision = Substitute.For<IModel>();
        collision.Id.Returns("collision-id");
        var publicCatalog = Substitute.For<ICatalog>();
        var localCatalog = Substitute.For<ICatalog>();
        foreach (var sdkCatalog in new[] { publicCatalog, localCatalog })
        {
            sdkCatalog.GetModelAsync("phi", Arg.Any<CancellationToken>()).Returns((IModel?)null);
            sdkCatalog.GetModelVariantAsync("phi", Arg.Any<CancellationToken>()).Returns((IModel?)null);
            sdkCatalog.ListModelsAsync(Arg.Any<CancellationToken>()).Returns([]);
        }
        var owningCatalog = owner == CatalogType.Public ? publicCatalog : localCatalog;
        var otherCatalog = owner == CatalogType.Public ? localCatalog : publicCatalog;
        owningCatalog.GetModelAsync("phi", Arg.Any<CancellationToken>()).Returns(model);
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, Arg.Any<CancellationToken>()).Returns(publicCatalog);
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>()).Returns(localCatalog);
        var dispatcher = ReadyDispatcher();
        await using var registry = SdkHandlerRegistration.RegisterAll(
            dispatcher, new ModelCatalogService(provider), new ChatService(provider), NewAudio());
        var session = await new FakeChat().CreateSessionAsync("phi");
        await using (var operation = await registry.AcquireAsync(
            "session", "phi", "phi-id", true, _ => Task.FromResult(session)))
        {
            Assert.Same(session, operation.Session);
        }
        var args = new ChatCompleteArgs("phi", "session", [], AllowCreate: false);

        var firstChannel = new CapturingChannel();
        await DispatchAsync(dispatcher, IpcOps.ChatComplete, args, firstChannel);
        Assert.Single(firstChannel.Responses);
        otherCatalog.GetModelAsync("phi", Arg.Any<CancellationToken>()).Returns(collision);
        var collisionChannel = new CapturingChannel();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DispatchAsync(dispatcher, IpcOps.ChatComplete, args, collisionChannel));
        Assert.Contains("ambiguous", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(collisionChannel.StreamEvents);
        otherCatalog.GetModelAsync("phi", Arg.Any<CancellationToken>()).Returns((IModel?)null);
        var recoveredChannel = new CapturingChannel();
        await DispatchAsync(dispatcher, IpcOps.ChatComplete, args, recoveredChannel);

        Assert.Single(recoveredChannel.Responses);
        await publicCatalog.Received(3).GetModelAsync("phi", Arg.Any<CancellationToken>());
        await localCatalog.Received(3).GetModelAsync("phi", Arg.Any<CancellationToken>());
        await model.DidNotReceive().LoadAsync(Arg.Any<CancellationToken>());
        await collision.DidNotReceive().LoadAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ChatComplete_MissingContinuation_DoesNotCreateSession()
    {
        var dispatcher = ReadyDispatcher();
        var chat = new FakeChat();
        await using var registry = SdkHandlerRegistration.RegisterAll(
            dispatcher, CatalogWith(("phi", "phi-id")), chat, NewAudio(), new FakeResponses());
        var args = new ChatCompleteArgs("phi", "expired", [], AllowCreate: false);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DispatchAsync(dispatcher, IpcOps.ChatComplete, args, new CapturingChannel()));
        Assert.Contains("expired", error.Message);
        Assert.Empty(chat.Sessions);

        var legacy = JsonSerializer.Deserialize(
            """{"alias_or_id":"phi","session_id":"new","messages":[]}""",
            SdkTestJsonContext.Default.ChatCompleteArgs)!;
        Assert.True(legacy.AllowCreate);
        await DispatchAsync(dispatcher, IpcOps.ChatComplete, legacy, new CapturingChannel());
        Assert.Single(chat.Sessions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatClose_OptionalWait_FencesSessionAndDrainsNativeCleanup(bool waitForCleanup)
    {
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var session = Substitute.For<IChatSession>();
#pragma warning disable CA2012 // Configure the substitute's ValueTask without invoking native disposal.
        session.DisposeAsync().Returns(_ =>
        {
            disposing.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
            {
                throw new TimeoutException("Test did not release native disposal.");
            }
            return ValueTask.CompletedTask;
        });
#pragma warning restore CA2012
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync("phi", Arg.Any<CancellationToken>()).Returns(session);
        var dispatcher = ReadyDispatcher();
        await using var registry = SdkHandlerRegistration.RegisterAll(
            dispatcher, CatalogWith(("phi", "phi-id")), chat, NewAudio());
        await using (var operation = await registry.AcquireAsync("session", "phi", "phi-id"))
        {
        }
        using var args = JsonDocument.Parse(waitForCleanup
            ? """{"session_id":"session"}"""
            : """{"session_id":"session","wait_for_cleanup":false}""");
        var channel = new CapturingChannel();
        var close = Task.Run(() => dispatcher.DispatchAsync(
            new IpcRequest(IpcOps.ChatClose, args.RootElement.Clone()),
            channel, CancellationToken.None));
        Task? unload = null;
        Task? shutdown = null;
        try
        {
            await disposing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (waitForCleanup)
            {
                Assert.False(close.IsCompleted);
                Assert.Empty(channel.Responses);
            }
            else
            {
                await close.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Single(channel.Responses);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    registry.AcquireAsync("session", "phi", "phi-id", allowCreate: false));
                var unloaded = false;
                unload = registry.CloseModelAsync("phi-id", _ =>
                {
                    unloaded = true;
                    return Task.CompletedTask;
                }, CancellationToken.None);
                shutdown = registry.DisposeAsync().AsTask();
                Assert.False(unload.IsCompleted);
                Assert.False(shutdown.IsCompleted);
                Assert.False(unloaded);
            }
        }
        finally
        {
            release.Set();
            await Task.WhenAll(close, unload ?? Task.CompletedTask, shutdown ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Single(channel.Responses);
        await session.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task ChatClose_BackgroundCleanupFailure_IsLoggedWithoutFailingAcknowledgment()
    {
        var failure = new IOException("native disposal failed");
        var session = Substitute.For<IChatSession>();
#pragma warning disable CA2012 // Configure the substitute's ValueTask without invoking native disposal.
        session.DisposeAsync().Returns(ValueTask.FromException(failure));
#pragma warning restore CA2012
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync("phi", Arg.Any<CancellationToken>()).Returns(session);
        var dispatcher = ReadyDispatcher();
        var logger = new CleanupErrorLogger();
        await using var registry = SdkHandlerRegistration.RegisterAll(
            dispatcher, CatalogWith(("phi", "phi-id")), chat, NewAudio(), chatLogger: logger);
        await using (var operation = await registry.AcquireAsync("session", "phi", "phi-id"))
        {
        }
        using var args = JsonDocument.Parse("""{"session_id":"session","wait_for_cleanup":false}""");
        var channel = new CapturingChannel();

        await dispatcher.DispatchAsync(
            new IpcRequest(IpcOps.ChatClose, args.RootElement.Clone()), channel, CancellationToken.None);

        Assert.Single(channel.Responses);
        Assert.Same(failure, await logger.Failure.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ChatComplete_InvalidModels_DoNotCreateSessionsOrModelGates()
    {
        var dispatcher = ReadyDispatcher();
        var catalog = new FakeCatalog();
        var chat = new FakeChat();
        await using var registry = SdkHandlerRegistration.RegisterAll(
            dispatcher, catalog, chat, NewAudio(), new FakeResponses());

        for (var i = 0; i < 100; i++)
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DispatchAsync(
                    dispatcher,
                    IpcOps.ChatComplete,
                    ChatArgs($"invalid-{i}", $"session-{i}"),
                    new CapturingChannel()));
            Assert.Contains("was found in the catalog", exception.Message, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Empty(chat.Sessions);
        Assert.Equal(0, registry.ModelGateCount);
    }

    [Fact]
    public async Task ModelUnload_InvalidModel_DoesNotCreateModelGate()
    {
        var dispatcher = ReadyDispatcher();
        await using var registry = SdkHandlerRegistration.RegisterAll(
            dispatcher, new FakeCatalog(), new FakeChat(), NewAudio(), new FakeResponses());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DispatchAsync(
                dispatcher,
                IpcOps.ModelUnload,
                new ModelLookupArgs("invalid-model"),
                new CapturingChannel()));

        Assert.Contains("was found in the catalog", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, registry.ModelGateCount);
    }

    [Fact]
    public async Task ValidAliasesForSameModel_ShareCanonicalModelGate()
    {
        var dispatcher = ReadyDispatcher();
        var catalog = CatalogWith(("phi", "phi-id"), ("phi-alias", "phi-id"));
        await using var registry = SdkHandlerRegistration.RegisterAll(
            dispatcher, catalog, new FakeChat(), NewAudio(), new FakeResponses());

        await DispatchAsync(
            dispatcher, IpcOps.ChatComplete, ChatArgs("phi", "session-1"), new CapturingChannel());
        await DispatchAsync(
            dispatcher, IpcOps.ChatComplete, ChatArgs("phi-alias", "session-2"), new CapturingChannel());

        Assert.Equal(1, registry.ModelGateCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Registry_SerializesSessions_AndDrainsClose(bool closeAll)
    {
        var chat = new FakeChat();
        await using var registry = new ChatSessionRegistry(chat);
        var first = await registry.AcquireAsync("logical-session", "phi", "phi-id", CancellationToken.None);
        var second = registry.AcquireAsync("logical-session", "phi", "phi-id", CancellationToken.None);
        var unrelated = await registry
            .AcquireAsync("other-session", "phi", "phi-id", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        var session = chat.Sessions[0];
        Assert.False(second.IsCompleted);
        await first.DisposeAsync();
        await using var secondOperation = await second.WaitAsync(TimeSpan.FromSeconds(5));
        var close = closeAll
            ? registry.CloseAllAsync(CancellationToken.None)
            : registry.CloseAsync("logical-session", CancellationToken.None);
        Assert.False(close.IsCompleted);
        await secondOperation.DisposeAsync();
        await unrelated.DisposeAsync();
        await close.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, session.DisposeCalls);
    }

    [Fact]
    public async Task ModelUnload_DrainsAndFencesSameModel_ButAllowsOtherModels()
    {
        var unloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUnload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new FakeCatalog { Unload = PauseUnloadAsync };
        catalog.Details["phi"] = new ModelDetail { Id = "phi-id", Alias = "phi", DisplayName = "Phi" };
        var dispatcher = ReadyDispatcher();
        var chat = new FakeChat(blockFirstCompletion: true);
        await using var registry = SdkHandlerRegistration.RegisterAll(
            dispatcher, catalog, chat, NewAudio(), new FakeResponses());
        var first = DispatchAsync(
            dispatcher, IpcOps.ChatComplete, ChatArgs("phi", "active"), new CapturingChannel());
        var active = Assert.Single(chat.Sessions);
        var unload = DispatchAsync(
            dispatcher, IpcOps.ModelUnload, new ModelLookupArgs("phi"), new CapturingChannel());
        var sameModel = DispatchAsync(
            dispatcher, IpcOps.ChatComplete, ChatArgs("phi", "new"), new CapturingChannel());
        try
        {
            catalog.Details["other"] = new ModelDetail { Id = "other-id", Alias = "other", DisplayName = "Other" };
            await DispatchAsync(
                dispatcher, IpcOps.ChatComplete, ChatArgs("other", "other"), new CapturingChannel())
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(unloadStarted.Task.IsCompleted);
            Assert.False(sameModel.IsCompleted);
            active.ReleaseFirstCompletion();
            await unloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, active.DisposeCalls);
            Assert.Equal(0, chat.Sessions[1].DisposeCalls);
            Assert.False(sameModel.IsCompleted);
            releaseUnload.TrySetResult();
            await Task.WhenAll(first, unload, sameModel).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(3, chat.Sessions.Count);
        }
        finally
        {
            active.ReleaseFirstCompletion();
            releaseUnload.TrySetResult();
        }

        async Task PauseUnloadAsync(string _, CancellationToken ct)
        {
            unloadStarted.TrySetResult();
            await releaseUnload.Task.WaitAsync(ct);
        }
    }

    [Fact]
    public async Task Registry_Dispose_DrainsOperationsBeforeDisposingModelGates()
    {
        var unloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUnload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new ChatSessionRegistry(new FakeChat());
        var operation = await registry.AcquireAsync(
            "session", "phi", "phi-id", CancellationToken.None);
        var unload = registry.CloseModelAsync("phi-id", PauseUnloadAsync, CancellationToken.None);
        var dispose = registry.DisposeAsync().AsTask();
        var repeatedDispose = registry.DisposeAsync().AsTask();

        Assert.Same(dispose, repeatedDispose);
        Assert.False(unload.IsCompleted);
        Assert.False(dispose.IsCompleted);
        await operation.DisposeAsync();
        await unloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(dispose.IsCompleted);
        Assert.Equal(1, registry.ModelGateCount);

        releaseUnload.TrySetResult();
        await Task.WhenAll(unload, dispose).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, registry.ModelGateCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            registry.AcquireAsync("new", "phi", "phi-id", CancellationToken.None));

        async Task PauseUnloadAsync(CancellationToken ct)
        {
            unloadStarted.TrySetResult();
            await releaseUnload.Task.WaitAsync(ct);
        }
    }

    [Fact]
    public async Task Registry_Dispose_DrainsCancelledModelGateWaiter()
    {
        var unloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUnload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new ChatSessionRegistry(new FakeChat());
        using var cancellation = new CancellationTokenSource();
        var unload = registry.CloseModelAsync("phi-id", PauseUnloadAsync, CancellationToken.None);
        await unloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var acquire = registry.AcquireAsync("session", "phi", "phi-id", cancellation.Token);

        Assert.False(acquire.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acquire);

        var dispose = registry.DisposeAsync().AsTask();
        Assert.False(dispose.IsCompleted);
        releaseUnload.TrySetResult();
        await Task.WhenAll(unload, dispose).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, registry.ModelGateCount);

        async Task PauseUnloadAsync(CancellationToken ct)
        {
            unloadStarted.TrySetResult();
            await releaseUnload.Task.WaitAsync(ct);
        }
    }

    [Fact]
    public async Task Registry_Dispose_DrainsLiveModelGateWaiterBeforeDisposingGate()
    {
        var unloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUnload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new ChatSessionRegistry(new FakeChat());
        var unload = registry.CloseModelAsync("phi-id", PauseUnloadAsync, CancellationToken.None);
        await unloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var acquire = registry.AcquireAsync("session", "phi", "phi-id", CancellationToken.None);
        var dispose = registry.DisposeAsync().AsTask();

        Assert.False(acquire.IsCompleted);
        Assert.False(dispose.IsCompleted);
        releaseUnload.TrySetResult();

        await unload.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            acquire.WaitAsync(TimeSpan.FromSeconds(5)));
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, registry.ModelGateCount);

        async Task PauseUnloadAsync(CancellationToken ct)
        {
            unloadStarted.TrySetResult();
            await releaseUnload.Task.WaitAsync(ct);
        }
    }

    [Fact]
    public async Task Registry_Dispose_ClearsModelGatesWhenSessionDisposalFails()
    {
        var registry = new ChatSessionRegistry(new FakeChat(failSessionDispose: true));
        var operation = await registry.AcquireAsync(
            "session", "phi", "phi-id", CancellationToken.None);
        var dispose = registry.DisposeAsync().AsTask();

        Assert.False(dispose.IsCompleted);
        await operation.DisposeAsync();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dispose.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal("session dispose failed", exception.Message);
        Assert.Equal(0, registry.ModelGateCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            registry.AcquireAsync("new", "phi", "phi-id", CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelUnload_ReleasesFenceAfterFailureOrCancellation(bool cancel)
    {
        var unloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUnload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = new FakeChat();
        await using var registry = new ChatSessionRegistry(chat);
        using var cancellation = new CancellationTokenSource();
        var unload = registry.CloseModelAsync("phi-id", FailUnloadAsync, cancellation.Token);
        await unloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var acquire = registry.AcquireAsync("new", "phi", "phi-id", CancellationToken.None);
        Assert.False(acquire.IsCompleted);
        if (cancel)
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unload);
        }
        else
        {
            releaseUnload.TrySetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => unload);
        }
        await using var operation = await acquire.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(chat.Sessions);

        async Task FailUnloadAsync(CancellationToken ct)
        {
            unloadStarted.TrySetResult();
            await releaseUnload.Task.WaitAsync(ct);
            throw new InvalidOperationException("unload failed");
        }
    }

    [Fact]
    public async Task ResponsesComplete_Handler_Streams_Tokens_Then_Sends_Terminal_Response()
    {
        var dispatcher = ReadyDispatcher();
        var channel = new CapturingChannel();
        var responses = new FakeResponses
        {
            Stream = new[]
            {
                new ResponseChunk { ContentDelta = "Hel" },
                new ResponseChunk { ContentDelta = "lo" },
                new ResponseChunk
                {
                    ResponseId = "resp_abc",
                    FinishReason = "stop",
                    InputTokens = 4,
                    OutputTokens = 2,
                    TotalTokens = 6,
                },
            },
        };
        SdkHandlerRegistration.RegisterAll(dispatcher, new FakeCatalog(), new FakeChat(), NewAudio(), responses);

        var args = new ResponsesCompleteArgs(
            "phi",
            new[]
            {
                new ResponseInputTurn
                {
                    Role = ChatRole.User,
                    Items = new[] { new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "hi" } },
                },
            },
            PreviousResponseId: "resp_prev",
            Options: null);

        await dispatcher.DispatchAsync(Request(IpcOps.ResponsesComplete, args), channel, CancellationToken.None);

        Assert.Equal(2, channel.StreamEvents.Count);
        foreach (var evt in channel.StreamEvents)
        {
            Assert.Equal("token", evt.eventType);
            var chunk = JsonSerializer.Deserialize(evt.payload, SdkTestJsonContext.Default.ResponseChunk);
            Assert.Null(chunk!.ResponseId);
            Assert.NotEmpty(chunk.ContentDelta);
        }

        var response = Assert.Single(channel.Responses);
        var terminal = JsonSerializer.Deserialize(response, SdkTestJsonContext.Default.ResponseChunk);
        Assert.Equal("resp_abc", terminal!.ResponseId);
        Assert.Equal("stop", terminal.FinishReason);
        Assert.Equal(4, terminal.InputTokens);
        Assert.Equal(2, terminal.OutputTokens);
        Assert.Equal(6, terminal.TotalTokens);

        Assert.Equal("phi", responses.LastAlias);
        Assert.Equal("resp_prev", responses.LastPreviousResponseId);
        Assert.Single(responses.LastInput!);
        Assert.Empty(responses.DeletedResponseIds);
    }

    [Fact]
    public async Task ResponsesComplete_Stream_Without_Terminal_Surfaces_Error()
    {
        var dispatcher = ReadyDispatcher();
        var channel = new CapturingChannel();
        var responses = new FakeResponses
        {
            Stream = new[]
            {
                new ResponseChunk { ContentDelta = "partial" },
            },
        };
        SdkHandlerRegistration.RegisterAll(dispatcher, new FakeCatalog(), new FakeChat(), NewAudio(), responses);

        var args = new ResponsesCompleteArgs(
            "phi",
            new[]
            {
                new ResponseInputTurn
                {
                    Role = ChatRole.User,
                    Items = new[] { new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "hi" } },
                },
            });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dispatcher.DispatchAsync(Request(IpcOps.ResponsesComplete, args), channel, CancellationToken.None));
        // CapturingChannel.SendErrorAsync wraps the daemon error as InvalidOperationException
        // carrying the message; the dispatcher's error path is what we're verifying surfaced.
        Assert.Contains("response.completed", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(channel.Responses);
    }

    [Fact]
    public async Task ResponsesComplete_DuplicateTerminal_SurfacesErrorWithoutResponse()
    {
        var dispatcher = ReadyDispatcher();
        var channel = new CapturingChannel();
        var responses = new FakeResponses
        {
            Stream =
            [
                new ResponseChunk { ResponseId = "resp_1", FinishReason = "stop" },
                new ResponseChunk { ResponseId = "resp_2", FinishReason = "stop" },
            ],
        };
        SdkHandlerRegistration.RegisterAll(
            dispatcher,
            new FakeCatalog(),
            new FakeChat(),
            NewAudio(),
            responses);

        var args = new ResponsesCompleteArgs(
            "phi",
            [
                new ResponseInputTurn
                {
                    Role = ChatRole.User,
                    Items = [new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "hi" }],
                },
            ]);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dispatcher.DispatchAsync(
                Request(IpcOps.ResponsesComplete, args),
                channel,
                CancellationToken.None));

        Assert.Contains("more than one terminal", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(channel.Responses);
    }

    [Fact]
    public async Task ResponsesComplete_LengthTerminal_PreservesPartialOutput()
    {
        var dispatcher = ReadyDispatcher();
        var channel = new CapturingChannel();
        var responses = new FakeResponses
        {
            Stream = new[]
            {
                new ResponseChunk { ContentDelta = "partial" },
                new ResponseChunk { ResponseId = "resp_limit", FinishReason = "length" },
            },
        };
        SdkHandlerRegistration.RegisterAll(dispatcher, new FakeCatalog(), new FakeChat(), NewAudio(), responses);

        var args = new ResponsesCompleteArgs(
            "phi",
            new[]
            {
                new ResponseInputTurn
                {
                    Role = ChatRole.User,
                    Items = new[] { new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "hi" } },
                },
            });

        await dispatcher.DispatchAsync(Request(IpcOps.ResponsesComplete, args), channel, CancellationToken.None);

        var streamed = Assert.Single(channel.StreamEvents);
        var partial = JsonSerializer.Deserialize(streamed.payload, SdkTestJsonContext.Default.ResponseChunk);
        Assert.Equal("partial", partial!.ContentDelta);

        var response = Assert.Single(channel.Responses);
        var terminal = JsonSerializer.Deserialize(response, SdkTestJsonContext.Default.ResponseChunk);
        Assert.Equal("resp_limit", terminal!.ResponseId);
        Assert.Equal("length", terminal.FinishReason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("public")]
    [InlineData("local")]
    public async Task ResponsesDelete_Handler_ForwardsCatalog_And_Returns_Empty_Object(string? catalogName)
    {
        var dispatcher = ReadyDispatcher();
        var channel = new CapturingChannel();
        var responses = new FakeResponses();
        SdkHandlerRegistration.RegisterAll(dispatcher, new FakeCatalog(), new FakeChat(), NewAudio(), responses);

        await dispatcher.DispatchAsync(
            Request(IpcOps.ResponsesDelete, new ResponsesDeleteArgs("resp_root", catalogName)),
            channel,
            CancellationToken.None);

        Assert.Equal("resp_root", Assert.Single(responses.DeletedResponseIds));
        Assert.Equal(catalogName, Assert.Single(responses.DeletedCatalogNames));
        var response = Assert.Single(channel.Responses);
        Assert.Equal(JsonValueKind.Object, response.ValueKind);
        Assert.Empty(response.EnumerateObject());
    }

    [Theory]
    [InlineData("public")]
    [InlineData("local")]
    public async Task ResponsesComplete_TerminalDeliveryCancellation_DeletesFromOwningCatalog(string catalogName)
    {
        using var cts = new CancellationTokenSource();
        var dispatcher = ReadyDispatcher();
        var channel = new CapturingChannel
        {
            BeforeResponse = cts.Cancel,
        };
        var responses = new FakeResponses
        {
            Stream =
            [
                new ResponseChunk
                {
                    ResponseId = "resp_undelivered", FinishReason = "stop", CatalogName = catalogName,
                },
            ],
        };
        SdkHandlerRegistration.RegisterAll(dispatcher, new FakeCatalog(), new FakeChat(), NewAudio(), responses);

        var args = new ResponsesCompleteArgs(
            "phi",
            [
                new ResponseInputTurn
                {
                    Role = ChatRole.User,
                    Items = [new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "hi" }],
                },
            ]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => dispatcher.DispatchAsync(
                Request(IpcOps.ResponsesComplete, args),
                channel,
                cts.Token));

        Assert.Equal("resp_undelivered", Assert.Single(responses.DeletedResponseIds));
        Assert.Equal(catalogName, Assert.Single(responses.DeletedCatalogNames));
        Assert.Empty(channel.Responses);
    }

    [Fact]
    public async Task VoidReturningHandlers_SendEmptyObjectResponse_NotJsonNull()
    {
        // Regression: void-returning ops and model.download declare EmptyArgs
        // as their wire response type. Sending JSON `null` instead of `{}`
        // causes the CLI's deserializer to fail the unary contract. Chat now
        // uses its final response to preserve terminal metadata.
        var dispatcher = ReadyDispatcher();
        var catalog = new FakeCatalog();
        var channel = new CapturingChannel();
        catalog.Details["phi"] = new ModelDetail { Id = "phi-id", Alias = "phi", DisplayName = "Phi" };
        SdkHandlerRegistration.RegisterAll(dispatcher, catalog, new FakeChat(), NewAudio(), new FakeResponses());

        await dispatcher.DispatchAsync(
            Request(IpcOps.ModelLoad, new ModelLookupArgs("phi")),
            channel,
            CancellationToken.None);
        await dispatcher.DispatchAsync(
            Request(IpcOps.ModelUnload, new ModelLookupArgs("phi")),
            channel,
            CancellationToken.None);
        await dispatcher.DispatchAsync(
            Request(IpcOps.CacheRemove, new ModelLookupArgs("phi")),
            channel,
            CancellationToken.None);
        await dispatcher.DispatchAsync(
            Request(IpcOps.ModelDownload, new ModelDownloadArgs("phi", Force: false)),
            channel,
            CancellationToken.None);
        await dispatcher.DispatchAsync(
            Request(IpcOps.ChatComplete, new ChatCompleteArgs("phi", "session-1", [new ChatMessage { Role = ChatRole.User, Content = "hi" }])),
            channel,
            CancellationToken.None);

        Assert.Equal(5, channel.Responses.Count);
        foreach (var response in channel.Responses.Take(4))
        {
            Assert.Equal(JsonValueKind.Object, response.ValueKind);
            Assert.Empty(response.EnumerateObject());
        }
        var chatTerminal = JsonSerializer.Deserialize(
            channel.Responses[4],
            SdkTestJsonContext.Default.ChatResponse);
        Assert.True(chatTerminal!.IsTerminal);
    }

    [Fact]
    public void All_Sdk_ops_have_a_registered_handler()
    {
        // Guardrail: when a new SDK op is added to IpcOps + IpcOpRegistry but
        // nobody wires a handler in SdkHandlerRegistration, this test fails
        // with the missing op id so the gap is caught at build time rather
        // than as a runtime "unknown op" error from the daemon dispatcher.
        var dispatcher = ReadyDispatcher();
        SdkHandlerRegistration.RegisterAll(dispatcher, new FakeCatalog(), new FakeChat(), NewAudio(), new FakeResponses());

        var sdkOps = IpcOpRegistry.KnownOps
            .Where(kvp => kvp.Value.Family == OpFamily.Sdk)
            .Select(kvp => kvp.Key)
            .ToHashSet(StringComparer.Ordinal);
        var registered = dispatcher.RegisteredOps.ToHashSet(StringComparer.Ordinal);

        var missing = sdkOps.Except(registered).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        Assert.True(missing.Length == 0,
            "SdkHandlerRegistration.RegisterAll is missing handlers for SDK ops: " +
            string.Join(", ", missing) +
            ". Wire them in SdkHandlerRegistration before they ship.");
    }

    private static IpcDispatcher ReadyDispatcher() =>
        new(new StubStateProvider { CurrentState = Foundry.Core.Errors.DaemonState.Ready });

    private static AudioService NewAudio() => new AudioService(new FakeAudioBackend());

    private static FakeCatalog CatalogWith(params (string Lookup, string Id)[] models)
    {
        var catalog = new FakeCatalog();
        foreach (var (lookup, id) in models)
        {
            catalog.Details[lookup] = new ModelDetail { Id = id, Alias = lookup, DisplayName = lookup };
        }
        return catalog;
    }

    private static IpcRequest Request<T>(string opId, T args) =>
        new(opId, SerializeArgs(args))
        {
            CorrelationId = "cid",
        };

    private static Task DispatchAsync<T>(IpcDispatcher dispatcher, string opId, T args, CapturingChannel channel) =>
        dispatcher.DispatchAsync(Request(opId, args), channel, CancellationToken.None);

    private static ChatCompleteArgs ChatArgs(string aliasOrId, string sessionId) =>
        new(aliasOrId, sessionId, [new ChatMessage { Role = ChatRole.User, Content = "hi" }]);

    private static JsonElement SerializeArgs<T>(T args)
    {
        if (args is EmptyArgs empty)
        {
            return JsonSerializer.SerializeToElement(empty, SdkTestJsonContext.Default.EmptyArgs);
        }
        if (args is ModelLookupArgs lookup)
        {
            return JsonSerializer.SerializeToElement(lookup, SdkTestJsonContext.Default.ModelLookupArgs);
        }
        if (args is ModelDownloadArgs download)
        {
            return JsonSerializer.SerializeToElement(download, SdkTestJsonContext.Default.ModelDownloadArgs);
        }
        if (args is ModelRegisterArgs register)
        {
            return JsonSerializer.SerializeToElement(register, SdkTestJsonContext.Default.ModelRegisterArgs);
        }
        if (args is ChatCompleteArgs chat)
        {
            return JsonSerializer.SerializeToElement(chat, SdkTestJsonContext.Default.ChatCompleteArgs);
        }
        if (args is ResponsesCompleteArgs responses)
        {
            return JsonSerializer.SerializeToElement(responses, SdkTestJsonContext.Default.ResponsesCompleteArgs);
        }
        if (args is ResponsesDeleteArgs delete)
        {
            return JsonSerializer.SerializeToElement(delete, SdkTestJsonContext.Default.ResponsesDeleteArgs);
        }
        if (args is AudioLiveOpenArgs open)
        {
            return JsonSerializer.SerializeToElement(open, SdkHandlersJsonContext.Default.AudioLiveOpenArgs);
        }
        if (args is AudioLiveStopArgs stop)
        {
            return JsonSerializer.SerializeToElement(stop, SdkHandlersJsonContext.Default.AudioLiveStopArgs);
        }
        throw new InvalidOperationException($"No test JSON context for {typeof(T).Name}.");
    }

    private sealed class StubStateProvider : IDaemonStateProvider
    {
        public Foundry.Core.Errors.DaemonState CurrentState { get; init; }
        public string? StartupFailureDiagnostic => null;
    }

    private sealed class CleanupErrorLogger : ILogger
    {
        public TaskCompletionSource<Exception> Failure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(MicrosoftLogLevel logLevel) => true;
        public void Log<TState>(MicrosoftLogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == MicrosoftLogLevel.Error && exception is not null)
            {
                Failure.TrySetResult(exception);
            }
        }
    }

    private sealed class CapturingChannel : IIpcResponseChannel
    {
        public List<JsonElement> Responses { get; } = new();
        public List<(string stage, double? percent)> Progresses { get; } = new();
        public List<(string eventType, JsonElement payload)> StreamEvents { get; } = new();
        public Action? BeforeResponse { get; init; }
        public bool CaptureErrors { get; init; }
        public List<(string Kind, string Message)> Errors { get; } = [];

        public Task SendErrorAsync(string c, string o, string k, string m, JsonElement p, CancellationToken ct)
        {
            if (!CaptureErrors)
            {
                throw new InvalidOperationException(m);
            }
            Errors.Add((k, m));
            return Task.CompletedTask;
        }
        public Task SendResponseAsync(string c, string o, JsonElement r, CancellationToken ct)
        {
            BeforeResponse?.Invoke();
            ct.ThrowIfCancellationRequested();
            Responses.Add(r.Clone());
            return Task.CompletedTask;
        }
        public Task SendProgressAsync(string c, string o, string stage, double? pct, string? msg, JsonElement p, CancellationToken ct)
        { Progresses.Add((stage, pct)); return Task.CompletedTask; }
        public Task SendStreamEventAsync(string c, string o, string evt, JsonElement p, CancellationToken ct)
        { StreamEvents.Add((evt, p.Clone())); return Task.CompletedTask; }
    }

    private sealed class FakeCatalog : IModelCatalogService
    {
        public Dictionary<string, ModelDetail> Details { get; } = new(StringComparer.Ordinal);
        public Func<string, CancellationToken, Task>? Unload { get; init; }
        public IReadOnlyList<ModelListItem> ListResult { get; init; } = Array.Empty<ModelListItem>();
        public string? DownloadedAlias { get; private set; }
        public bool DownloadForce { get; private set; }
        public string? RegisteredPath { get; private set; }
        public ModelRegistrationMetadata? RegisteredMetadata { get; private set; }
        public string? UnregisteredAliasOrId { get; private set; }
        public Task<IReadOnlyList<ModelListItem>> ListAsync(CancellationToken cancellationToken = default) => Task.FromResult(ListResult);
        public Task<IReadOnlyList<ModelVariantRow>> ListVariantsAsync(
            bool includeCachePath = false,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ModelVariantRow>>(Array.Empty<ModelVariantRow>());
        public Task<IReadOnlyList<ModelListItem>> ListCachedAsync(
            bool includeCachePath = false,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ModelListItem>>(Array.Empty<ModelListItem>());
        public Task<IReadOnlyList<ModelListItem>> ListLoadedAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ModelListItem>>(Array.Empty<ModelListItem>());
        public Task<ModelDetail?> GetAsync(string aliasOrId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Details.TryGetValue(aliasOrId, out var detail) ? detail : null);
        public Task<ModelDetail> RegisterAsync(
            string modelPath,
            string modelId,
            ModelRegistrationMetadata metadata,
            CancellationToken cancellationToken = default)
        {
            RegisteredPath = modelPath;
            RegisteredMetadata = metadata;
            return Task.FromResult(new ModelDetail
            {
                Alias = modelId[..modelId.LastIndexOf(':')],
                Id = modelId,
                DisplayName = metadata.DisplayName ?? modelId,
            });
        }
        public Task UnregisterAsync(string aliasOrId, CancellationToken cancellationToken = default)
        {
            UnregisteredAliasOrId = aliasOrId;
            return Task.CompletedTask;
        }
        public Task DownloadAsync(string aliasOrId, IProgress<double>? progress = null, bool force = false, CancellationToken cancellationToken = default)
        {
            DownloadedAlias = aliasOrId;
            DownloadForce = force;
            progress?.Report(12.5);
            return Task.CompletedTask;
        }
        public Task LoadAsync(string aliasOrId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UnloadAsync(string aliasOrId, CancellationToken cancellationToken = default) =>
            Unload?.Invoke(aliasOrId, cancellationToken) ?? Task.CompletedTask;
        public Task RemoveFromCacheAsync(string aliasOrId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeChat(
        bool blockFirstCompletion = false,
        bool failSessionDispose = false) : IChatService
    {
        public List<Session> Sessions { get; } = [];

        public Task<IChatSession> CreateSessionAsync(string aliasOrId, CancellationToken cancellationToken = default)
        {
            var session = new Session(blockFirstCompletion && Sessions.Count == 0, failSessionDispose);
            Sessions.Add(session);
            return Task.FromResult<IChatSession>(session);
        }

        public sealed class Session(bool blockFirstCompletion, bool failDispose) : IChatSession
        {
            private readonly TaskCompletionSource _releaseFirstCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public int DisposeCalls { get; private set; }
            public async IAsyncEnumerable<ChatResponse> StreamCompletionAsync(
                IReadOnlyList<ChatMessage> messages,
                ChatCompletionOptions? options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                if (blockFirstCompletion)
                {
                    await _releaseFirstCompletion.Task.WaitAsync(cancellationToken);
                }
                yield return new ChatResponse { ContentDelta = "hello" };
                yield return new ChatResponse
                {
                    IsTerminal = true,
                    FinishReason = "stop",
                    PromptTokens = 4,
                    CompletionTokens = 2,
                };
            }
            public void ReleaseFirstCompletion() => _releaseFirstCompletion.TrySetResult();
            public ValueTask DisposeAsync()
            {
                DisposeCalls++;
                return failDispose
                    ? ValueTask.FromException(new InvalidOperationException("session dispose failed"))
                    : ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FakeResponses : IResponsesService
    {
        public IReadOnlyList<ResponseChunk> Stream { get; init; } = Array.Empty<ResponseChunk>();
        public string? LastAlias { get; private set; }
        public string? LastPreviousResponseId { get; private set; }
        public IReadOnlyList<ResponseInputTurn>? LastInput { get; private set; }
        public ChatCompletionOptions? LastOptions { get; private set; }
        public List<string> DeletedResponseIds { get; } = [];
        public List<string?> DeletedCatalogNames { get; } = [];

        public Task<IResponsesSession> CreateSessionAsync(string aliasOrId, CancellationToken cancellationToken = default)
        {
            LastAlias = aliasOrId;
            return Task.FromResult<IResponsesSession>(new Session(this));
        }

        public Task DeleteResponseAsync(string responseId, CancellationToken cancellationToken = default)
            => DeleteResponseAsync(responseId, null, cancellationToken);

        public Task DeleteResponseAsync(
            string responseId, string? catalogName, CancellationToken cancellationToken = default)
        {
            DeletedResponseIds.Add(responseId);
            DeletedCatalogNames.Add(catalogName);
            return Task.CompletedTask;
        }

        private sealed class Session : IResponsesSession
        {
            private readonly FakeResponses _owner;
            public Session(FakeResponses owner) => _owner = owner;

            public async IAsyncEnumerable<ResponseChunk> StreamResponseAsync(
                IReadOnlyList<ResponseInputTurn> input,
                string? previousResponseId,
                ChatCompletionOptions? options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                _owner.LastInput = input;
                _owner.LastPreviousResponseId = previousResponseId;
                _owner.LastOptions = options;
                foreach (var chunk in _owner.Stream)
                {
                    await Task.Yield();
                    yield return chunk;
                }
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(EmptyArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ModelLookupArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ModelDownloadArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ModelRegisterArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ModelRegistrationMetadata))]
[System.Text.Json.Serialization.JsonSerializable(typeof(CatalogListArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ChatCompleteArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ResponsesCompleteArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ResponsesDeleteArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(IReadOnlyList<ModelListItem>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ModelDetail))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ChatResponse))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ResponseChunk))]
internal sealed partial class SdkTestJsonContext : System.Text.Json.Serialization.JsonSerializerContext { }
