// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Chat.Images;
using Foundry.Cli.Commands.Chat.Input;
using Foundry.Cli.Commands.Chat.Slash;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Chat;

[Trait("Category", "Unit")]
public class ChatLoopResponsesRoutingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_AddAfterSuccessfulTurn_SendsAllUnsentTurnsOnce(bool useResponses)
    {
        var chat = new RoutingFakeChatSession();
        var responses = new FakeResponsesService();
        for (var i = 1; i <= 3; i++)
        {
            chat.EnqueueResponse([$"answer {i}"]);
            responses.EnqueueResponse([$"answer {i}"], $"resp_{i}");
        }
        var (loop, context) = BuildLoop(
            ["first", "/add first.txt", "/add second.txt", "question", "followup", null],
            chat, responses, ModelType.Multimodal,
            addCommand: new AddSlashCommand(path => System.Text.Encoding.UTF8.GetBytes(path), _ => true));
        if (useResponses)
        {
            context.PendingImages.Add(MakeImageAttachment("first.png"));
        }

        await loop.RunAsync(CancellationToken.None);

        var added = useResponses ? TextMessages(responses.Calls[1]) : chat.Calls[1];
        Assert.Equal(3, added.Count);
        Assert.All(added, message => Assert.Equal(ChatRole.User, message.Role));
        Assert.Contains("Contents of first.txt", added[0].Content, StringComparison.Ordinal);
        Assert.Contains("Contents of second.txt", added[1].Content, StringComparison.Ordinal);
        Assert.Equal("question", added[2].Content);
        var followup = useResponses ? TextMessages(responses.Calls[2]) : chat.Calls[2];
        Assert.Equal("followup", Assert.Single(followup).Content);
        if (useResponses)
        {
            Assert.Equal("resp_1", responses.Calls[1].PreviousResponseId);
            Assert.Equal("resp_2", responses.Calls[2].PreviousResponseId);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RunAsync_AddBeforeFailedOrCancelledTurn_PreservesUnsentContentForRetry(
        bool useResponses, bool cancel)
    {
        CancellationTokenSource? activeTurn = null;
        var chat = new RoutingFakeChatSession();
        var responses = new FakeResponsesService();
        for (var i = 1; i <= 3; i++)
        {
            chat.EnqueueResponse([$"answer {i}"]);
            responses.EnqueueResponse([$"answer {i}"], $"resp_{i}");
        }
        void FailSecondCompletion(int call)
        {
            if (call != 2)
            {
                return;
            }
            if (cancel)
            {
                activeTurn!.Cancel();
            }
            else
            {
                throw new ServerException("generation failed");
            }
        }
        chat.BeforeCompletion = FailSecondCompletion;
        responses.BeforeCompletion = FailSecondCompletion;
        var inputs = useResponses
            ? new string?[] { "first", "/add notes.txt", "/attach", "failed", "retry", "followup", null }
            : ["first", "/add notes.txt", "failed", "retry", "followup", null];
        var (loop, context) = BuildLoop(
            inputs, chat, responses, ModelType.Multimodal,
            registerPerTurnCancellation: cts =>
            {
                activeTurn = cts;
                return new NoOpDisposable();
            },
            addCommand: new AddSlashCommand(_ => System.Text.Encoding.UTF8.GetBytes("retained file"), _ => true));
        if (useResponses)
        {
            context.PendingImages.Add(MakeImageAttachment("first.png"));
            context.SlashCommands.Register(new AttachImageSlashCommand(MakeImageAttachment("retry.png")));
        }

        await loop.RunAsync(CancellationToken.None);

        if (useResponses)
        {
            var retry = responses.Calls[2];
            Assert.Equal("resp_1", retry.PreviousResponseId);
            Assert.Equal(2, retry.Input.Count);
            Assert.Contains("retained file", Assert.Single(retry.Input[0].Items).Text, StringComparison.Ordinal);
            Assert.Equal("retry", retry.Input[1].Items[0].Text);
            Assert.Single(retry.Input[1].Items, item => item.Kind == ResponseInputItemKind.ImageBase64);
            Assert.Equal("followup", Assert.Single(TextMessages(responses.Calls[3])).Content);
        }
        else
        {
            var retry = chat.Calls[2];
            Assert.Equal(4, retry.Count);
            Assert.Equal("first", retry[0].Content);
            Assert.Equal("answer 1", retry[1].Content);
            Assert.Contains("retained file", retry[2].Content, StringComparison.Ordinal);
            Assert.Equal("retry", retry[3].Content);
            Assert.Equal("followup", Assert.Single(chat.Calls[3]).Content);
        }
        Assert.DoesNotContain(context.Conversation.Turns, turn => turn.Content == "failed");
    }

    [Fact]
    public async Task RunAsync_AddAfterResponsesRefusal_SynchronizesWithoutReplayingRefusedTurn()
    {
        var chat = new RoutingFakeChatSession();
        var responses = new FakeResponsesService();
        responses.EnqueueChunks(
        [
            new ResponseChunk { Refusal = "Cannot answer." },
            new ResponseChunk { ResponseId = "resp_refusal" },
        ]);
        responses.EnqueueResponse(["next answer"], "resp_next");
        var (loop, context) = BuildLoop(
            ["first", "/add notes.txt", "question", null],
            chat, responses, ModelType.Multimodal,
            addCommand: new AddSlashCommand(_ => System.Text.Encoding.UTF8.GetBytes("new context"), _ => true));
        context.PendingImages.Add(MakeImageAttachment("first.png"));

        await loop.RunAsync(CancellationToken.None);

        var input = TextMessages(responses.Calls[1]);
        Assert.Equal(2, input.Count);
        Assert.Contains("new context", input[0].Content, StringComparison.Ordinal);
        Assert.Equal("question", input[1].Content);
        Assert.Equal("resp_refusal", responses.Calls[1].PreviousResponseId);
    }

    private static IReadOnlyList<ChatMessage> TextMessages(FakeResponsesCall call) =>
        call.Input.Select(turn => new ChatMessage
        {
            Role = turn.Role,
            Content = Assert.Single(turn.Items).Text!,
        }).ToArray();

    [Fact]
    public async Task RunAsync_NoImages_UsesChatTransport()
    {
        var fakeChat = new RoutingFakeChatSession();
        fakeChat.EnqueueResponse(new[] { "ok" });
        var fakeResponses = new FakeResponsesService();
        var (loop, ctx) = BuildLoop(
            inputs: new string?[] { "hi", null },
            chatSession: fakeChat,
            responsesService: fakeResponses,
            modelType: ModelType.Chat);

        await loop.RunAsync(CancellationToken.None);

        Assert.Single(fakeChat.Calls);
        Assert.Empty(fakeResponses.Calls);
        Assert.False(ctx.UseResponsesTransport);
        Assert.Null(ctx.LastResponseId);
    }

    [Fact]
    public async Task RunAsync_ImagePending_NonMultimodalModel_DropsQueueAndRendersError()
    {
        var fakeChat = new RoutingFakeChatSession();
        var fakeResponses = new FakeResponsesService();
        var (loop, ctx) = BuildLoop(
            inputs: new string?[] { "describe it", null },
            chatSession: fakeChat,
            responsesService: fakeResponses,
            modelType: ModelType.Chat);
        ctx.PendingImages.Add(MakeImageAttachment("a.png"));

        await loop.RunAsync(CancellationToken.None);

        Assert.Empty(fakeChat.Calls);
        Assert.Empty(fakeResponses.Calls);
        Assert.Empty(ctx.PendingImages);
        Assert.False(ctx.UseResponsesTransport);
        var renderer = (CapturingRenderer)ctx.Renderer;
        Assert.Single(renderer.Errors);
        Assert.Contains("multimodal", renderer.Errors[0].Message, StringComparison.OrdinalIgnoreCase);
        // Turn must not be consumed — the conversation should be empty.
        Assert.Empty(ctx.Conversation.Turns);
    }

    [Fact]
    public async Task RunAsync_ImagePending_MultimodalModel_FirstTurnSwitchesToResponses()
    {
        var fakeChat = new RoutingFakeChatSession();
        var fakeResponses = new FakeResponsesService();
        fakeResponses.EnqueueResponse(new[] { "a cat" }, terminalResponseId: "resp_1");
        var (loop, ctx) = BuildLoop(
            inputs: new string?[] { "what is it?", null },
            chatSession: fakeChat,
            responsesService: fakeResponses,
            modelType: ModelType.Multimodal);
        ctx.PendingImages.Add(MakeImageAttachment("cat.png"));

        await loop.RunAsync(CancellationToken.None);

        Assert.Empty(fakeChat.Calls);
        Assert.Single(fakeResponses.Calls);
        var call = fakeResponses.Calls[0];
        Assert.Null(call.PreviousResponseId);
        Assert.Single(call.Input);
        var turn = call.Input[0];
        Assert.Equal(ChatRole.User, turn.Role);
        Assert.Equal(2, turn.Items.Count);
        Assert.Equal(ResponseInputItemKind.Text, turn.Items[0].Kind);
        Assert.Equal("what is it?", turn.Items[0].Text);
        Assert.Equal(ResponseInputItemKind.ImageBase64, turn.Items[1].Kind);
        Assert.Equal("image/png", turn.Items[1].ImageMimeType);
        Assert.True(ctx.UseResponsesTransport);
        Assert.Equal("resp_1", ctx.LastResponseId);
        Assert.Empty(ctx.PendingImages);
        Assert.Equal(2, ctx.Conversation.Turns.Count);
        Assert.Equal(ChatRole.Assistant, ctx.Conversation.Turns[1].Role);
        Assert.Equal("a cat", ctx.Conversation.Turns[1].Content);
    }

    [Fact]
    public async Task RunAsync_FirstSwitch_RendersStickyTransportInfoOnce()
    {
        var fakeChat = new RoutingFakeChatSession();
        var fakeResponses = new FakeResponsesService();
        fakeResponses.EnqueueResponse(new[] { "a cat" }, terminalResponseId: "resp_1");
        fakeResponses.EnqueueResponse(new[] { "orange" }, terminalResponseId: "resp_2");
        var (loop, ctx) = BuildLoop(
            inputs: new string?[] { "what is it?", "what colour?", null },
            chatSession: fakeChat,
            responsesService: fakeResponses,
            modelType: ModelType.Multimodal);
        ctx.PendingImages.Add(MakeImageAttachment("cat.png"));

        await loop.RunAsync(CancellationToken.None);

        var renderer = (CapturingRenderer)ctx.Renderer;
        var stickyInfos = renderer.Infos
            .Where(m => m.Contains("Responses transport", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Single(stickyInfos);
        Assert.Contains("/clear", stickyInfos[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_AfterSwitch_TextOnlyFollowup_StaysOnResponsesAndChainsPreviousId()
    {
        var fakeChat = new RoutingFakeChatSession();
        var fakeResponses = new FakeResponsesService();
        fakeResponses.EnqueueResponse(new[] { "a cat" }, terminalResponseId: "resp_1");
        fakeResponses.EnqueueResponse(new[] { "orange" }, terminalResponseId: "resp_2");
        var (loop, ctx) = BuildLoop(
            inputs: new string?[] { "what is it?", "what colour?", null },
            chatSession: fakeChat,
            responsesService: fakeResponses,
            modelType: ModelType.Multimodal);
        ctx.PendingImages.Add(MakeImageAttachment("cat.png"));

        await loop.RunAsync(CancellationToken.None);

        Assert.Empty(fakeChat.Calls);
        Assert.Equal(2, fakeResponses.Calls.Count);
        var second = fakeResponses.Calls[1];
        Assert.Equal("resp_1", second.PreviousResponseId);
        // Subsequent turns send only the new user input — server holds prior state.
        Assert.Single(second.Input);
        Assert.Single(second.Input[0].Items);
        Assert.Equal(ResponseInputItemKind.Text, second.Input[0].Items[0].Kind);
        Assert.Equal("what colour?", second.Input[0].Items[0].Text);
        Assert.Equal("resp_2", ctx.LastResponseId);
    }

    [Fact]
    public async Task RunAsync_FirstSwitch_ReplaysExistingChatHistoryIntoInput()
    {
        var fakeChat = new RoutingFakeChatSession();
        fakeChat.EnqueueResponse(new[] { "fine" });
        var fakeResponses = new FakeResponsesService();
        fakeResponses.EnqueueResponse(new[] { "kitty" }, terminalResponseId: "resp_1");

        // First user prompt runs via the chat transport; the /attach slash
        // command queues an image; then the second user prompt triggers the
        // first switch to Responses with the full prior history replayed.
        var (loop, ctx) = BuildLoop(
            inputs: new string?[] { "how are you?", "/attach", "what is this?", null },
            chatSession: fakeChat,
            responsesService: fakeResponses,
            modelType: ModelType.Multimodal);
        ctx.Conversation.SetSystemPrompt("be brief");
        ctx.SlashCommands.Register(new AttachImageSlashCommand(MakeImageAttachment("scene.png")));

        await loop.RunAsync(CancellationToken.None);

        var call = fakeResponses.Calls.Single();
        Assert.Equal(4, call.Input.Count);
        Assert.Equal(ChatRole.System, call.Input[0].Role);
        Assert.Equal("be brief", call.Input[0].Items[0].Text);
        Assert.Equal(ChatRole.User, call.Input[1].Role);
        Assert.Equal("how are you?", call.Input[1].Items[0].Text);
        Assert.Equal(ChatRole.Assistant, call.Input[2].Role);
        Assert.Equal("fine", call.Input[2].Items[0].Text);
        Assert.Equal(ChatRole.User, call.Input[3].Role);
        Assert.Equal(2, call.Input[3].Items.Count);
        Assert.Equal("what is this?", call.Input[3].Items[0].Text);
        Assert.Equal(ResponseInputItemKind.ImageBase64, call.Input[3].Items[1].Kind);
    }

    [Fact]
    public async Task RunAsync_ResponsesPath_MissingResponseId_PreservesStateForRetry()
    {
        var fakeChat = new RoutingFakeChatSession();
        var fakeResponses = new FakeResponsesService();
        fakeResponses.EnqueueFailure(new FoundryException(
            ErrorCode.ServerError,
            "stream ended without response.completed"));
        fakeResponses.EnqueueResponse(new[] { "cat" }, terminalResponseId: "resp_retry");
        var (loop, ctx) = BuildLoop(
            inputs: new string?[] { "what?", "retry", null },
            chatSession: fakeChat,
            responsesService: fakeResponses,
            modelType: ModelType.Multimodal);
        var attachment = MakeImageAttachment("cat.png");
        ctx.PendingImages.Add(attachment);

        await loop.RunAsync(CancellationToken.None);

        // After failure: state must be preserved for retry — PendingImages
        // remain (otherwise the user would have to re-/image), conversation
        // turn was removed, LastResponseId stays null, UseResponsesTransport
        // stays whatever it was.
        // We model PendingImages preservation here: after the failure, the
        // user types "retry" and we still have the pending image — so the
        // second call must carry the image too.
        Assert.Equal(2, fakeResponses.Calls.Count);
        Assert.Equal(2, fakeResponses.Calls[1].Input[0].Items.Count);
        Assert.Equal("resp_retry", ctx.LastResponseId);
        // After successful retry the pending queue is now drained.
        Assert.Empty(ctx.PendingImages);
    }

    [Fact]
    public async Task RunAsync_PerTurnCancellation_OnResponsesPath_PreservesPendingImages()
    {
        var cancelNextTurn = true;
        using var noOpDispose = new NoOpDisposable();
        var fakeChat = new RoutingFakeChatSession();
        var fakeResponses = new FakeResponsesService();
        fakeResponses.EnqueueResponse(new[] { "later" }, terminalResponseId: "resp_after_cancel");
        var (loop, ctx) = BuildLoop(
            inputs: new string?[] { "cancel me", "retry", null },
            chatSession: fakeChat,
            responsesService: fakeResponses,
            modelType: ModelType.Multimodal,
            registerPerTurnCancellation: cts =>
            {
                if (cancelNextTurn)
                {
                    cancelNextTurn = false;
                    cts.Cancel();
                }

                return noOpDispose;
            });
        ctx.PendingImages.Add(MakeImageAttachment("cat.png"));

        await loop.RunAsync(CancellationToken.None);

        // First call was cancelled; second call must include the image
        // because PendingImages was preserved.
        Assert.Equal(2, fakeResponses.Calls.Count);
        Assert.Equal(2, fakeResponses.Calls[1].Input[0].Items.Count);
    }

    [Fact]
    public async Task RunAsync_ResponsesPath_AccumulatesRefusalDeltas()
    {
        var fakeChat = new RoutingFakeChatSession();
        var fakeResponses = new FakeResponsesService();
        fakeResponses.EnqueueChunks(new[]
        {
            new ResponseChunk { Refusal = "I can't " },
            new ResponseChunk { Refusal = "help with that." },
            new ResponseChunk { ResponseId = "resp_refusal" },
        });
        var (loop, ctx) = BuildLoop(
            inputs: new string?[] { "describe it", null },
            chatSession: fakeChat,
            responsesService: fakeResponses,
            modelType: ModelType.Multimodal);
        ctx.PendingImages.Add(MakeImageAttachment("cat.png"));

        await loop.RunAsync(CancellationToken.None);

        var renderer = (CapturingRenderer)ctx.Renderer;
        var warning = Assert.Single(renderer.Warnings);
        Assert.Contains("I can't help with that.", warning);
    }

    [Fact]
    public async Task RunAsync_ResponsesTerminal_RecordsActualUsageAndFinishReason()
    {
        var fakeChat = new RoutingFakeChatSession();
        var fakeResponses = new FakeResponsesService();
        fakeResponses.EnqueueChunks(
        [
            new ResponseChunk { ContentDelta = "answer" },
            new ResponseChunk
            {
                ResponseId = "resp_usage",
                FinishReason = "stop",
                InputTokens = 9,
                OutputTokens = 3,
                TotalTokens = 12,
            },
        ]);
        var (loop, ctx) = BuildLoop(
            inputs: new string?[] { "describe it", null },
            chatSession: fakeChat,
            responsesService: fakeResponses,
            modelType: ModelType.Multimodal);
        ctx.PendingImages.Add(MakeImageAttachment("cat.png"));

        await loop.RunAsync(CancellationToken.None);

        Assert.Equal(new GenerationUsage(9, 3, 12), ctx.LastUsage);
        Assert.Equal(new GenerationUsage(9, 3, 12), ctx.CumulativeUsage);
        Assert.Equal("stop", ctx.LastFinishReason);
    }

    [Fact]
    public async Task RunAsync_ResponsesLengthTerminal_PreservesPartialAssistantOutput()
    {
        var fakeChat = new RoutingFakeChatSession();
        var fakeResponses = new FakeResponsesService();
        fakeResponses.EnqueueChunks(new[]
        {
            new ResponseChunk { ContentDelta = "partial" },
            new ResponseChunk { ResponseId = "resp_limit", FinishReason = "length" },
        });
        var (loop, ctx) = BuildLoop(
            inputs: new string?[] { "describe it", null },
            chatSession: fakeChat,
            responsesService: fakeResponses,
            modelType: ModelType.Multimodal);
        ctx.PendingImages.Add(MakeImageAttachment("cat.png"));

        await loop.RunAsync(CancellationToken.None);

        Assert.Equal("resp_limit", ctx.LastResponseId);
        Assert.Equal(2, ctx.Conversation.Turns.Count);
        Assert.Equal(ChatRole.Assistant, ctx.Conversation.Turns[1].Role);
        Assert.Equal("partial", ctx.Conversation.Turns[1].Content);
        Assert.Empty(((CapturingRenderer)ctx.Renderer).Errors);
    }

    [Fact]
    public async Task RunAsync_ClearAfterResponsesTurn_ResetsChainingTransportAttachmentsAndUsage()
    {
        var fakeChat = new RoutingFakeChatSession();
        fakeChat.EnqueueResponse(["native answer"]);
        var fakeResponses = new FakeResponsesService();
        fakeResponses.EnqueueChunks(
        [
            new ResponseChunk { ContentDelta = "vision answer" },
            new ResponseChunk
            {
                ResponseId = "resp_usage",
                FinishReason = "stop",
                InputTokens = 9,
                OutputTokens = 3,
                TotalTokens = 12,
            },
        ]);
        var (loop, ctx) = BuildLoop(
            inputs: new string?[] { "describe it", "/clear", "start over", null },
            chatSession: fakeChat,
            responsesService: fakeResponses,
            modelType: ModelType.Multimodal);
        ctx.PendingImages.Add(MakeImageAttachment("cat.png"));

        await loop.RunAsync(CancellationToken.None);

        Assert.Single(fakeResponses.Calls);
        Assert.Single(fakeChat.Calls);
        Assert.Equal("start over", fakeChat.Calls[0].Single().Content);
        Assert.Equal(1, fakeResponses.DisposedSessions);
        Assert.False(ctx.UseResponsesTransport);
        Assert.Null(ctx.LastResponseId);
        Assert.Empty(ctx.PendingImages);
        Assert.Null(ctx.LastUsage);
        Assert.Equal(GenerationUsage.Zero, ctx.CumulativeUsage);
    }

    // --- Helpers ----------------------------------------------------

    private static (ChatLoop Loop, ChatSessionContext Context) BuildLoop(
        string?[] inputs,
        RoutingFakeChatSession chatSession,
        FakeResponsesService responsesService,
        ModelType modelType,
        Func<CancellationTokenSource, IDisposable>? registerPerTurnCancellation = null,
        IChatSlashCommand? addCommand = null)
    {
        var input = new QueueReader(inputs);
        var markdown = new SlashCommandRouterTests.TestMarkdownRenderer();
        var renderer = new CapturingRenderer();
        var router = addCommand is null
            ? ChatCommandTree.BuildSlashCommandRouter()
            : new SlashCommandRouter().Register(new ClearSlashCommand()).Register(addCommand);
        var detail = new ModelDetail
        {
            Alias = "phi-4-multimodal",
            Id = "phi-4-multimodal-cpu",
            DisplayName = "Phi 4 Multimodal",
            Type = modelType,
        };
        var ctx = new ChatSessionContext(new ChatConversation(), renderer, markdown, router, detail);
        var console = new TestConsole();
        var loop = new ChatLoop(
            input,
            chatSession,
            ctx,
            console,
            stream: true,
            registerPerTurnCancellation: registerPerTurnCancellation,
            voice: null,
            responsesService: responsesService);
        return (loop, ctx);
    }

    private static ImageAttachment MakeImageAttachment(string fileName) =>
        new(@"C:\images\" + fileName, fileName, "image/png", 64, 64, new byte[] { 1, 2, 3, 4 });

    private sealed class QueueReader : IChatInputReader
    {
        private readonly Queue<string?> _queue;
        public QueueReader(string?[] inputs) => _queue = new Queue<string?>(inputs);
        public Task<string?> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_queue.Count > 0 ? _queue.Dequeue() : null);
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class AttachImageSlashCommand : IChatSlashCommand
    {
        private readonly ImageAttachment _attachment;
        public AttachImageSlashCommand(ImageAttachment attachment) => _attachment = attachment;
        public string Name => "attach";
        public IReadOnlyList<string> Aliases => Array.Empty<string>();
        public string Description => "Test helper that queues a pre-built image attachment.";
        public Task<SlashResult> ExecuteAsync(ChatSessionContext context, string argument, CancellationToken cancellationToken)
        {
            context.PendingImages.Add(_attachment);
            return Task.FromResult(SlashResult.Continue);
        }
    }
}

internal sealed class RoutingFakeChatSession : IChatSession
{
    private readonly Queue<string[]> _responses = new();
    public List<IReadOnlyList<ChatMessage>> Calls { get; } = new();
    public Action<int>? BeforeCompletion { get; set; }

    public void EnqueueResponse(string[] tokens) => _responses.Enqueue(tokens);

    public async IAsyncEnumerable<ChatResponse> StreamCompletionAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatCompletionOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Calls.Add(messages);
        BeforeCompletion?.Invoke(Calls.Count);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_responses.TryDequeue(out var tokens))
        {
            yield break;
        }
        foreach (var t in tokens)
        {
            await Task.Yield();
            yield return new ChatResponse { ContentDelta = t };
        }
        yield return new ChatResponse { IsTerminal = true, FinishReason = "stop" };
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeResponsesService : IResponsesService
{
    private readonly Queue<ResponseChunk[]> _responses = new();
    private readonly Queue<Exception> _failures = new();
    public List<FakeResponsesCall> Calls { get; } = new();
    public int CreatedSessions { get; private set; }
    public int DisposedSessions { get; private set; }
    public Action<int>? BeforeCompletion { get; set; }

    public void EnqueueResponse(string[] tokens, string? terminalResponseId) =>
        EnqueueChunks(tokens
            .Select(t => new ResponseChunk { ContentDelta = t })
            .Concat(new[] { new ResponseChunk { ResponseId = terminalResponseId } })
            .ToArray());

    public void EnqueueChunks(ResponseChunk[] chunks) => _responses.Enqueue(chunks);

    public void EnqueueFailure(Exception ex) => _failures.Enqueue(ex);

    public Task<IResponsesSession> CreateSessionAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        CreatedSessions++;
        return Task.FromResult<IResponsesSession>(new Session(this));
    }

    private sealed class Session : IResponsesSession
    {
        private readonly FakeResponsesService _parent;
        public Session(FakeResponsesService parent) => _parent = parent;

        public async IAsyncEnumerable<ResponseChunk> StreamResponseAsync(
            IReadOnlyList<ResponseInputTurn> input,
            string? previousResponseId,
            ChatCompletionOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _parent.Calls.Add(new FakeResponsesCall(input, previousResponseId, options));
            _parent.BeforeCompletion?.Invoke(_parent.Calls.Count);
            cancellationToken.ThrowIfCancellationRequested();

            if (_parent._failures.TryDequeue(out var fail))
            {
                throw fail;
            }

            if (!_parent._responses.TryDequeue(out var chunks))
            {
                yield break;
            }

            foreach (var chunk in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                yield return chunk;
            }
        }

        public ValueTask DisposeAsync()
        {
            _parent.DisposedSessions++;
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed record FakeResponsesCall(
    IReadOnlyList<ResponseInputTurn> Input,
    string? PreviousResponseId,
    ChatCompletionOptions? Options);
