// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Chat.Input;
using Foundry.Cli.Commands.Chat.Slash;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Sdk;
using NSubstitute;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Chat;

[Trait("Category", "Unit")]
public class ChatLoopTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_StreamFailureOrCancellation_FinishesPartialOutputLine(bool cancelled)
    {
        using var cts = new CancellationTokenSource();
        var loop = BuildLoopWithConsole(
            out var context,
            out var session,
            out _,
            out var console,
            inputs: ["hello", null]);
        if (cancelled)
        {
            session.AfterChunk = cts.Cancel;
            session.EnqueueResponse(["partial", "unreachable"]);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop.RunAsync(cts.Token));
        }
        else
        {
            session.EnqueueResponseThenFailure(["partial"], new IOException("stream failed"));
            await Assert.ThrowsAsync<IOException>(() => loop.RunAsync(cts.Token));
        }

        Assert.EndsWith("partial\n", console.Output.Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.DoesNotContain(context.Conversation.Turns, turn => turn.Role == ChatRole.Assistant);
    }

    [Fact]
    public async Task RunAsync_NullInputExits()
    {
        var loop = BuildLoop(out _, out var session, out _, inputs: new string?[] { null });

        var iterations = await loop.RunAsync(CancellationToken.None);

        Assert.Equal(0, iterations);
        Assert.Empty(session.Calls);
    }

    [Fact]
    public async Task RunAsync_PlainPrompt_StreamsAndAppendsAssistantTurn()
    {
        var loop = BuildLoop(out var ctx, out var session, out _, inputs: new string?[] { "tell me a joke", null });
        session.EnqueueResponse(new[] { "knock ", "knock!" });

        await loop.RunAsync(CancellationToken.None);

        var msgs = session.Calls.Single();
        Assert.Equal(ChatRole.User, msgs[^1].Role);
        Assert.Equal("tell me a joke", msgs[^1].Content);

        // Conversation should now have user + assistant.
        Assert.Equal(2, ctx.Conversation.Turns.Count);
        Assert.Equal(ChatRole.User, ctx.Conversation.Turns[0].Role);
        Assert.Equal(ChatRole.Assistant, ctx.Conversation.Turns[1].Role);
        Assert.Equal("knock knock!", ctx.Conversation.Turns[1].Content);
    }

    [Fact]
    public async Task RunAsync_SuccessfulTerminals_RecordLastAndCumulativeActualUsage()
    {
        var loop = BuildLoop(
            out var ctx,
            out var session,
            out _,
            inputs: new string?[] { "first", "second", null });
        session.EnqueueResponse(["one"], "stop", promptTokens: 10, completionTokens: 2);
        session.EnqueueResponse(["two"], "length", promptTokens: 14, completionTokens: 5);

        await loop.RunAsync(CancellationToken.None);

        Assert.Equal(new GenerationUsage(14, 5, 19), ctx.LastUsage);
        Assert.Equal("length", ctx.LastFinishReason);
        Assert.Equal(new GenerationUsage(24, 7, 31), ctx.CumulativeUsage);
    }

    [Fact]
    public async Task RunAsync_FailedNativeTurnPreservesEarlierSuccessfulTelemetry()
    {
        var loop = BuildLoop(
            out var ctx,
            out var session,
            out _,
            inputs: ["first", "failed", "/context details", null]);
        session.EnqueueResponse(["one"], "stop", promptTokens: 10, completionTokens: 2);
        session.EnqueueFailure(new ServerException("generation failed"));

        await loop.RunAsync(CancellationToken.None);

        Assert.Equal(new GenerationUsage(10, 2, 12), ctx.LastUsage);
        Assert.Equal(new GenerationUsage(10, 2, 12), ctx.CumulativeUsage);
        Assert.True(ctx.HasCumulativeUsage);
        Assert.Equal("stop", ctx.LastFinishReason);
        Assert.Equal(1, session.ResetCalls);
        Assert.Contains(((CapturingRenderer)ctx.Renderer).Infos, info =>
            info.StartsWith("Last turn:", StringComparison.Ordinal) &&
            info.Contains("10 prompt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_ContextShowsMeaningfulOutcomeWithoutDetailedUsage()
    {
        var loop = BuildLoop(
            out var ctx,
            out var session,
            out _,
            inputs: new string?[] { "first", "second", "/context", null });
        session.EnqueueResponse(["one"], "stop", promptTokens: 10, completionTokens: 2);
        session.EnqueueResponse(["two"], "length", promptTokens: 14, completionTokens: 5);

        await loop.RunAsync(CancellationToken.None);

        var renderer = (CapturingRenderer)ctx.Renderer;
        Assert.Equal(
            new[]
            {
                "Model: alpha  Estimated context: 6 / 4096 tokens (0%)",
                "Last turn: Output limit reached.",
            },
            renderer.Infos);
        var output = string.Join(Environment.NewLine, renderer.Infos);
        Assert.DoesNotContain("Known usage", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("prompt", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("completion", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("total", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("finish length", output, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(renderer.TableRowCounts);
    }

    [Fact]
    public async Task RunAsync_ChatDoesNotRenderAutomaticUsageOrMetricsFooter()
    {
        var loop = BuildLoopWithConsole(
            out _,
            out var session,
            out _,
            out var console,
            inputs: new string?[] { "first", null });
        session.EnqueueResponse(["answer"], "stop", promptTokens: 10, completionTokens: 2);

        await loop.RunAsync(CancellationToken.None);

        Assert.Contains("answer", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Usage:", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Client-observed", console.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "\n\n", "# Heading", "# Heading")]
    [InlineData(true, "\n\n", "# Heading", "# Heading")]
    [InlineData(false, "\n    ", "code", "    code")]
    [InlineData(true, "\n    ", "code", "    code")]
    public async Task RunAsync_LeadingWhitespaceIsStableInStreamAndHistory(
        bool split,
        string leadingWhitespace,
        string visibleText,
        string expected)
    {
        var loop = BuildLoopWithConsole(
            out var ctx,
            out var session,
            out _,
            out var console,
            inputs: ["question", null]);
        session.EnqueueResponse(
            split
                ? [leadingWhitespace, visibleText]
                : [leadingWhitespace + visibleText]);

        await loop.RunAsync(CancellationToken.None);

        Assert.Contains(expected, console.Output, StringComparison.Ordinal);
        var assistant = Assert.Single(
            ctx.Conversation.Turns,
            turn => turn.Role == ChatRole.Assistant);
        Assert.Equal(expected, assistant.Content);
    }

    [Fact]
    public async Task RunAsync_Clear_ResetsUsageAlongWithTransportAndSyncState()
    {
        var loop = BuildLoop(
            out var ctx,
            out var session,
            out _,
            inputs: new string?[] { "/clear", null });
        ctx.RecordSuccessfulResult(new GenerationResult(
            "one",
            string.Empty,
            "stop",
            new GenerationUsage(10, 2, 12),
            new GenerationTiming(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20), 100),
            ResponseId: null));
        ctx.LastResponseId = "resp_previous";
        ctx.UseResponsesTransport = true;

        await loop.RunAsync(CancellationToken.None);

        Assert.Null(ctx.LastUsage);
        Assert.Null(ctx.LastFinishReason);
        Assert.Null(ctx.LastTiming);
        Assert.Equal(GenerationUsage.Zero, ctx.CumulativeUsage);
        Assert.False(ctx.HasCumulativeUsage);
        Assert.Null(ctx.LastResponseId);
        Assert.False(ctx.UseResponsesTransport);
        Assert.Empty(ctx.PendingImages);
        Assert.Equal(1, session.ResetCalls);
    }

    [Fact]
    public async Task RunAsync_StreamWithoutTerminal_DoesNotCommitPartialAssistantOrUsage()
    {
        var loop = BuildLoop(
            out var ctx,
            out var session,
            out _,
            inputs: new string?[] { "question", null });
        session.EnqueueWithoutTerminal(["partial"]);

        await loop.RunAsync(CancellationToken.None);

        Assert.Empty(ctx.Conversation.Turns);
        Assert.Null(ctx.LastUsage);
        Assert.Single(((CapturingRenderer)ctx.Renderer).Errors);
    }

    [Fact]
    public async Task RunAsync_SlashExit_LeavesAfterDispatch()
    {
        var loop = BuildLoop(out var ctx, out var session, out _, inputs: new string?[] { "/exit", "should not reach" });

        var iterations = await loop.RunAsync(CancellationToken.None);

        Assert.Equal(0, iterations);
        Assert.Empty(session.Calls);
        Assert.Empty(ctx.Conversation.Turns);
    }

    [Fact]
    public async Task RunAsync_SlashClear_DropsTurnsContinuesLoop()
    {
        var loop = BuildLoop(out var ctx, out var session, out _, inputs: new string?[] { "first", "/clear", null });
        session.EnqueueResponse(new[] { "ok" });

        await loop.RunAsync(CancellationToken.None);

        // After /clear, conversation is empty.
        Assert.Empty(ctx.Conversation.Turns);
        Assert.Equal(1, session.ResetCalls);
    }

    [Theory]
    [InlineData("/clear", false, "original")]
    [InlineData("/clear", true, "original")]
    [InlineData("/system replacement", false, "replacement")]
    [InlineData("/system replacement", true, "replacement")]
    public async Task RunAsync_FailedReset_ReseedsNextTurn(string command, bool cancelled, string systemPrompt)
    {
        var loop = BuildLoop(
            out var context, out var session, out _,
            inputs: ["first", command, "after reset", null]);
        context.Conversation.SetSystemPrompt("original");
        session.EnqueueResponse(["one"]);
        session.EnqueueResponse(["two"]);
        var failure = cancelled
            ? (Exception)new OperationCanceledException("reset cancelled")
            : new IOException("reset failed");
        session.ResetFailure = failure;

        Assert.Same(failure, await Record.ExceptionAsync(() => loop.RunAsync(CancellationToken.None)));
        Assert.Empty(context.Conversation.Turns);
        session.ResetFailure = null;
        await loop.RunAsync(CancellationToken.None);

        AssertMessages(session.Calls[1], (ChatRole.System, systemPrompt), (ChatRole.User, "after reset"));
    }

    [Fact]
    public async Task RunAsync_NativeContext_SendsIncrementalTurnsAndReseedsAfterResets()
    {
        var loop = BuildLoop(
            out var ctx,
            out var session,
            out _,
            inputs: ["first", "follow-up", "/clear", "after clear", "/system replacement", "after system", null]);
        ctx.Conversation.SetSystemPrompt("original");
        session.EnqueueResponse(new[] { "one" });
        session.EnqueueResponse(new[] { "two" });
        session.EnqueueResponse(new[] { "three" });
        session.EnqueueResponse(new[] { "four" });

        await loop.RunAsync(CancellationToken.None);

        Assert.Collection(
            session.Calls,
            call => AssertMessages(call, (ChatRole.System, "original"), (ChatRole.User, "first")),
            call => AssertMessages(call, (ChatRole.User, "follow-up")),
            call => AssertMessages(call, (ChatRole.System, "original"), (ChatRole.User, "after clear")),
            call => AssertMessages(call, (ChatRole.System, "replacement"), (ChatRole.User, "after system")));
        Assert.Equal(2, session.ResetCalls);
        Assert.Equal(new[] { "after system", "four" }, ctx.Conversation.Turns.Select(turn => turn.Content));
    }

    [Fact]
    public async Task RunAsync_SlashSubmitPrompt_UsesNormalChatTurnPath()
    {
        var loop = BuildLoop(out var ctx, out var session, out _, inputs: new string?[] { "/submit spoken prompt", null });
        ctx.SlashCommands.Register(new SubmitSlashCommand());
        session.EnqueueResponse(new[] { "answer" });

        var iterations = await loop.RunAsync(CancellationToken.None);

        Assert.Equal(1, iterations);
        var msgs = session.Calls.Single();
        Assert.Equal(ChatRole.User, msgs[^1].Role);
        Assert.Equal("spoken prompt", msgs[^1].Content);
        Assert.Equal(2, ctx.Conversation.Turns.Count);
        Assert.Equal("spoken prompt", ctx.Conversation.Turns[0].Content);
        Assert.Equal("answer", ctx.Conversation.Turns[1].Content);
    }

    [Fact]
    public async Task RunAsync_SlashSubmitEmptyPrompt_DoesNotCallChatModel()
    {
        var loop = BuildLoop(out var ctx, out var session, out _, inputs: new string?[] { "/submit", null });
        ctx.SlashCommands.Register(new SubmitSlashCommand());

        var iterations = await loop.RunAsync(CancellationToken.None);

        Assert.Equal(1, iterations);
        Assert.Empty(session.Calls);
        Assert.Empty(ctx.Conversation.Turns);
    }

    [Fact]
    public async Task RunAsync_NonStreaming_RendersMarkdownForFinishedAssistantText()
    {
        var loop = BuildLoop(out _, out var session, out var markdown, inputs: new string?[] { "hi", null }, stream: false);
        session.EnqueueResponse(new[] { "**bold** ", "answer" });

        await loop.RunAsync(CancellationToken.None);

        Assert.Equal(new[] { "**bold** answer" }, markdown.Renders);
    }

    [Fact]
    public async Task RunAsync_Streaming_DoesNotRenderMarkdownDuplicate()
    {
        var loop = BuildLoop(out _, out var session, out var markdown, inputs: new string?[] { "hi", null }, stream: true);
        session.EnqueueResponse(new[] { "same answer" });

        await loop.RunAsync(CancellationToken.None);

        Assert.Empty(markdown.Renders);
    }

    [Fact]
    public async Task RunAsync_ForwardsContextOptionsToSession()
    {
        var loop = BuildLoop(out var ctx, out var session, out _, inputs: new string?[] { "hi", null });
        ctx.Options = new ChatCompletionOptions { MaxTokens = 64, Temperature = 0.25 };
        session.EnqueueResponse(new[] { "ok" });

        await loop.RunAsync(CancellationToken.None);

        Assert.NotNull(session.LastOptions);
        Assert.Equal(64, session.LastOptions!.MaxTokens);
        Assert.Equal(0.25, session.LastOptions.Temperature);
    }

    [Fact]
    public async Task RunAsync_PerTurnCancellation_RemovesUserTurnAndContinues()
    {
        CancellationTokenSource? activeTurn = null;
        using var neverDispose = new NoOpDisposable();
        var loop = BuildLoop(
            out var ctx,
            out var session,
            out _,
            inputs: new string?[] { "cancel me", "keep me", null },
            registerPerTurnCancellation: cts =>
            {
                activeTurn = cts;
                return neverDispose;
            });
        session.AfterChunk = () =>
        {
            session.AfterChunk = null;
            activeTurn!.Cancel();
        };
        session.EnqueueResponse(
            new[] { "partial", " must not commit" },
            "stop",
            promptTokens: 999,
            completionTokens: 999);
        session.EnqueueResponse(
            new[] { "ok" },
            "stop",
            promptTokens: 5,
            completionTokens: 1);

        await loop.RunAsync(CancellationToken.None);

        Assert.Equal(2, session.Calls.Count);
        Assert.Equal(2, ctx.Conversation.Turns.Count);
        Assert.Equal("keep me", ctx.Conversation.Turns[0].Content);
        Assert.Equal("ok", ctx.Conversation.Turns[1].Content);
        Assert.Equal(new GenerationUsage(5, 1, 6), ctx.CumulativeUsage);
        Assert.Contains("Response cancelled.", ((CapturingRenderer)ctx.Renderer).Infos);
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(2)]
    public async Task RunAsync_FailedResponse_RemovesPartialTurnAndReseedsNextTurn(int failureKind)
    {
        var loop = BuildLoop(out var ctx, out var session, out _,
            inputs: new string?[] { "first", "fail", "retry", null });
        session.EnqueueResponse(new[] { "one" });
        if (failureKind > 0)
        {
            session.EnqueueResponse(failureKind == 1 ? ["partial"] : [], "error");
        }
        else
        {
            session.EnqueueResponseThenFailure(["partial"], new Foundry.Core.Errors.FoundryException(
                Foundry.Core.Errors.ErrorCode.ServerError, "boom"));
        }
        session.EnqueueResponse(new[] { "ok" });

        await loop.RunAsync(CancellationToken.None);

        Assert.Equal(3, session.Calls.Count);
        Assert.Equal(new[] { "first", "one", "retry", "ok" }, ctx.Conversation.Turns.Select(turn => turn.Content));
        AssertMessages(
            session.Calls[2],
            (ChatRole.User, "first"),
            (ChatRole.Assistant, "one"),
            (ChatRole.User, "retry"));
        Assert.Equal(1, session.ResetCalls);
        Assert.Single(((CapturingRenderer)ctx.Renderer).Errors);
    }

    [Fact]
    public async Task RunAsync_WhenVoiceEnabled_ReadsVoiceInput()
    {
        var voice = new FakeVoiceInputSession("spoken prompt", null);
        var loop = BuildLoop(
            out var ctx,
            out var session,
            out _,
            inputs: Array.Empty<string?>(),
            voice: voice);
        session.EnqueueResponse(new[] { "answer" });

        await loop.RunAsync(CancellationToken.None);

        var msgs = session.Calls.Single();
        Assert.Equal("spoken prompt", msgs[^1].Content);
        Assert.Equal(2, ctx.Conversation.Turns.Count);
    }

    [Fact]
    public async Task RunAsync_WhenVoiceInputFails_DisablesVoiceAndFallsBackToTyping()
    {
        var voice = new FakeVoiceInputSession(new Foundry.Core.Errors.FoundryException(
            Foundry.Core.Errors.ErrorCode.InvalidArgument,
            "voice failed"));
        var loop = BuildLoop(
            out var ctx,
            out var session,
            out _,
            inputs: new string?[] { "typed retry", null },
            voice: voice);
        session.EnqueueResponse(new[] { "ok" });

        await loop.RunAsync(CancellationToken.None);

        Assert.False(voice.Enabled);
        Assert.Equal("typed retry", session.Calls.Single()[^1].Content);
        var renderer = (CapturingRenderer)ctx.Renderer;
        Assert.Single(renderer.Errors);
        Assert.Contains(renderer.Infos, i => i.Contains("Voice mode disabled", StringComparison.Ordinal));
    }

    private static ChatLoop BuildLoop(
        out ChatSessionContext context,
        out FakeChatSession session,
        out SlashCommandRouterTests.TestMarkdownRenderer markdown,
        string?[] inputs,
        bool stream = true,
        Func<CancellationTokenSource, IDisposable>? registerPerTurnCancellation = null,
        IChatVoiceInputSession? voice = null)
        => BuildLoopWithConsole(
            out context,
            out session,
            out markdown,
            out _,
            inputs,
            stream,
            registerPerTurnCancellation,
            voice);

    private static ChatLoop BuildLoopWithConsole(
        out ChatSessionContext context,
        out FakeChatSession session,
        out SlashCommandRouterTests.TestMarkdownRenderer markdown,
        out TestConsole console,
        string?[] inputs,
        bool stream = true,
        Func<CancellationTokenSource, IDisposable>? registerPerTurnCancellation = null,
        IChatVoiceInputSession? voice = null)
    {
        var input = new QueueInputReader(inputs);
        session = new FakeChatSession();
        markdown = new SlashCommandRouterTests.TestMarkdownRenderer();
        var renderer = new CapturingRenderer();
        var router = ChatCommandTree.BuildSlashCommandRouter();
        var detail = new ModelDetail
        {
            Alias = "alpha",
            Id = "alpha-cpu",
            DisplayName = "Alpha",
            Type = ModelType.Chat,
        };
        context = new ChatSessionContext(new ChatConversation(), renderer, markdown, router, detail);
        console = new TestConsole();
        return new ChatLoop(input, session, context, console, stream, registerPerTurnCancellation, voice);
    }

    private static void AssertMessages(
        IReadOnlyList<ChatMessage> actual,
        params (ChatRole Role, string Content)[] expected) =>
        Assert.Equal(expected, actual.Select(message => (message.Role, message.Content)));

    private sealed class QueueInputReader : IChatInputReader
    {
        private readonly Queue<string?> _queue;
        public QueueInputReader(string?[] inputs) => _queue = new Queue<string?>(inputs);
        public Task<string?> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_queue.Count > 0 ? _queue.Dequeue() : null);
    }

    private sealed class FakeChatSession : IChatSession
    {
        private readonly Queue<ResponsePlan> _plans = new();
        public List<IReadOnlyList<ChatMessage>> Calls { get; } = new();
        public ChatCompletionOptions? LastOptions { get; private set; }
        public int ResetCalls { get; private set; }
        public Action? AfterChunk { get; set; }
        public Exception? ResetFailure { get; set; }

        public void EnqueueResponse(
            string[] tokens,
            string? finishReason = "stop",
            int? promptTokens = null,
            int? completionTokens = null) =>
            _plans.Enqueue(new ResponsePlan(
                tokens,
                finishReason,
                promptTokens,
                completionTokens,
                EmitTerminal: true,
                Failure: null));
        public void EnqueueWithoutTerminal(string[] tokens) =>
            _plans.Enqueue(new ResponsePlan(
                tokens,
                FinishReason: null,
                PromptTokens: null,
                CompletionTokens: null,
                EmitTerminal: false,
                Failure: null));
        public void EnqueueFailure(Exception exception) =>
            _plans.Enqueue(new ResponsePlan(
                Array.Empty<string>(),
                FinishReason: null,
                PromptTokens: null,
                CompletionTokens: null,
                EmitTerminal: false,
                Failure: exception));
        public void EnqueueResponseThenFailure(string[] tokens, Exception exception) =>
            _plans.Enqueue(new ResponsePlan(
                tokens,
                FinishReason: null,
                PromptTokens: null,
                CompletionTokens: null,
                EmitTerminal: false,
                Failure: exception));

        public async IAsyncEnumerable<ChatResponse> StreamCompletionAsync(
            IReadOnlyList<ChatMessage> messages,
            ChatCompletionOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls.Add(messages);
            LastOptions = options;
            cancellationToken.ThrowIfCancellationRequested();

            if (!_plans.TryDequeue(out var plan))
            {
                yield break;
            }

            foreach (var token in plan.Tokens)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                yield return new ChatResponse { ContentDelta = token };
                AfterChunk?.Invoke();
            }

            if (plan.Failure is not null)
            {
                throw plan.Failure;
            }

            if (plan.EmitTerminal)
            {
                yield return new ChatResponse
                {
                    IsTerminal = true,
                    FinishReason = plan.FinishReason,
                    PromptTokens = plan.PromptTokens,
                    CompletionTokens = plan.CompletionTokens,
                };
            }
        }

        public Task ResetAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ResetCalls++;
            return ResetFailure is null ? Task.CompletedTask : Task.FromException(ResetFailure);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed record ResponsePlan(
            string[] Tokens,
            string? FinishReason,
            int? PromptTokens,
            int? CompletionTokens,
            bool EmitTerminal,
            Exception? Failure);
    }

    [Fact]
    public async Task CollectChatAsync_SuppressesLeadingLineBreaksAndPreservesIndentationAndInternalFormatting()
    {
        var rendered = new List<string>();
        var sut = new GenerationStreamCollector(TimeProvider.System);
        var chunks = AsAsync(
            new ChatResponse { ContentDelta = "\r\n" },
            new ChatResponse { ContentDelta = "  " },
            new ChatResponse { ContentDelta = "First paragraph" },
            new ChatResponse { ContentDelta = "\n\n    code\n" },
            new ChatResponse
            {
                IsTerminal = true,
                ContentDelta = "First paragraph\n\n    code\n",
                FinishReason = "stop",
                PromptTokens = 8,
                CompletionTokens = 4,
            });

        var result = await sut.CollectChatAsync(chunks, rendered.Add);

        Assert.Equal("  First paragraph\n\n    code\n", result.Text);
        Assert.Equal(result.Text, string.Concat(rendered));
        Assert.Equal(new GenerationUsage(8, 4, 12), result.Usage);
        Assert.Equal("stop", result.FinishReason);
    }

    [Theory]
    [InlineData("\n\n", "# Heading", "# Heading")]
    [InlineData("\n    ", "code", "    code")]
    [InlineData("\t  ", "code", "\t  code")]
    public async Task CollectChatAsync_NormalizesLeadingWhitespaceAcrossChunkBoundaries(
        string leadingWhitespace,
        string visibleText,
        string expected)
    {
        var sut = new GenerationStreamCollector(TimeProvider.System);
        var unsplitRendered = new List<string>();
        var splitRendered = new List<string>();

        var unsplit = await sut.CollectChatAsync(
            AsAsync(
                new ChatResponse { ContentDelta = leadingWhitespace + visibleText },
                new ChatResponse { IsTerminal = true, FinishReason = "stop" }),
            unsplitRendered.Add);
        var split = await sut.CollectChatAsync(
            AsAsync(
                new ChatResponse { ContentDelta = leadingWhitespace },
                new ChatResponse { ContentDelta = visibleText },
                new ChatResponse { IsTerminal = true, FinishReason = "stop" }),
            splitRendered.Add);

        Assert.Equal(expected, unsplit.Text);
        Assert.Equal(expected, split.Text);
        Assert.Equal(expected, string.Concat(unsplitRendered));
        Assert.Equal(expected, string.Concat(splitRendered));
    }

    [Fact]
    public async Task CollectChatAsync_UsesTerminalAggregateOnlyWhenNoVisibleTextStreamed()
    {
        var sut = new GenerationStreamCollector(TimeProvider.System);
        var chunks = AsAsync(
            new ChatResponse { ContentDelta = "\n\n" },
            new ChatResponse
            {
                IsTerminal = true,
                ContentDelta = "\n\nfallback",
                FinishReason = "stop",
            });

        var result = await sut.CollectChatAsync(chunks);

        Assert.Equal("fallback", result.Text);
    }

    [Fact]
    public async Task CollectChatAsync_SuppressesLeadingLineBreaksInsideFirstVisibleChunk()
    {
        var sut = new GenerationStreamCollector(TimeProvider.System);
        var chunks = AsAsync(
            new ChatResponse { ContentDelta = "\n\n# Heading" },
            new ChatResponse { IsTerminal = true, FinishReason = "stop" });

        var result = await sut.CollectChatAsync(chunks);

        Assert.Equal("# Heading", result.Text);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("trailing")]
    [InlineData("error")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("empty")]
    public async Task CollectChatAsync_InvalidTerminalMatrixThrows(string scenario)
    {
        var sut = new GenerationStreamCollector(TimeProvider.System);
        var chunks = scenario switch
        {
            "missing" => AsAsync(new ChatResponse { ContentDelta = "partial" }),
            "duplicate" => AsAsync(
                new ChatResponse { ContentDelta = "answer" },
                new ChatResponse { IsTerminal = true, FinishReason = "stop" },
                new ChatResponse { IsTerminal = true, FinishReason = "stop" }),
            "trailing" => AsAsync(
                new ChatResponse { ContentDelta = "answer" },
                new ChatResponse { IsTerminal = true, FinishReason = "stop" },
                new ChatResponse()),
            "error" => AsAsync(
                new ChatResponse { ContentDelta = "partial" },
                new ChatResponse { IsTerminal = true, FinishReason = "error" }),
            "failed" => AsAsync(
                new ChatResponse { ContentDelta = "partial" },
                new ChatResponse { IsTerminal = true, FinishReason = "failed" }),
            "cancelled" => AsAsync(
                new ChatResponse { ContentDelta = "partial" },
                new ChatResponse { IsTerminal = true, FinishReason = "cancelled" }),
            "empty" => AsAsync(
                new ChatResponse { ContentDelta = "\r\n" },
                new ChatResponse { IsTerminal = true, FinishReason = "stop", ContentDelta = "  " }),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };

        await Assert.ThrowsAsync<ServerException>(() => sut.CollectChatAsync(chunks));
    }

    [Fact]
    public async Task CollectChatAsync_OmitsPartialUsageMetadata()
    {
        var sut = new GenerationStreamCollector(TimeProvider.System);
        var chunks = AsAsync(
            new ChatResponse { ContentDelta = "answer" },
            new ChatResponse
            {
                IsTerminal = true,
                FinishReason = " ",
                PromptTokens = 8,
            });

        var result = await sut.CollectChatAsync(chunks);

        Assert.Null(result.Usage);
        Assert.Null(result.FinishReason);
    }

    [Fact]
    public async Task CollectResponsesAsync_UsesAggregateFallbackAndPreservesStreamedRefusal()
    {
        var sut = new GenerationStreamCollector(TimeProvider.System);
        var chunks = AsAsync(
            new ResponseChunk { ContentDelta = "\n" },
            new ResponseChunk { Refusal = "Cannot comply." },
            new ResponseChunk
            {
                ResponseId = "resp_1",
                ContentDelta = "aggregate fallback",
                FinishReason = "refusal",
                InputTokens = 6,
                OutputTokens = 2,
                TotalTokens = 8,
            });

        var result = await sut.CollectResponsesAsync(chunks);

        Assert.Equal("aggregate fallback", result.Text);
        Assert.Equal("Cannot comply.", result.Refusal);
        Assert.Equal("resp_1", result.ResponseId);
        Assert.Equal(new GenerationUsage(6, 2, 8), result.Usage);
    }

    [Fact]
    public async Task CollectResponsesAsync_TerminalSuffixCompletesPartialRefusalDeltas()
    {
        var sut = new GenerationStreamCollector(TimeProvider.System);
        var chunks = AsAsync(
            new ResponseChunk { Refusal = "Cannot " },
            new ResponseChunk
            {
                ResponseId = "resp_1",
                Refusal = "comply.",
                FinishReason = "refusal",
            });

        var result = await sut.CollectResponsesAsync(chunks);

        Assert.Equal("Cannot comply.", result.Refusal);
        Assert.Equal("refusal", result.FinishReason);
    }

    [Fact]
    public async Task CollectResponsesAsync_TerminalSuffixCompletesPartialTextDeltas()
    {
        var sut = new GenerationStreamCollector(TimeProvider.System);
        var rendered = new List<string>();
        var chunks = AsAsync(
            new ResponseChunk { ContentDelta = "Hello " },
            new ResponseChunk
            {
                ResponseId = "resp_1",
                ContentDelta = "world",
                FinishReason = "stop",
            });

        var result = await sut.CollectResponsesAsync(chunks, rendered.Add);

        Assert.Equal("Hello world", result.Text);
        Assert.Equal("Hello world", string.Concat(rendered));
    }

    [Theory]
    [InlineData("\n\n", "# Heading", "# Heading")]
    [InlineData("\n    ", "code", "    code")]
    public async Task CollectResponsesAsync_NormalizesLeadingWhitespaceCompletedByTerminalSuffix(
        string leadingWhitespace,
        string terminalSuffix,
        string expected)
    {
        var sut = new GenerationStreamCollector(TimeProvider.System);
        var rendered = new List<string>();
        var chunks = AsAsync(
            new ResponseChunk { ContentDelta = leadingWhitespace },
            new ResponseChunk
            {
                ResponseId = "resp_1",
                ContentDelta = terminalSuffix,
                FinishReason = "stop",
            });

        var result = await sut.CollectResponsesAsync(chunks, rendered.Add);

        Assert.Equal(expected, result.Text);
        Assert.Equal(expected, string.Concat(rendered));
    }

    [Fact]
    public async Task CollectChatAsync_UsesMonotonicProviderForClientObservedTimingAndRate()
    {
        var time = new ManualTimeProvider();
        var sut = new GenerationStreamCollector(time);

        var result = await sut.CollectChatAsync(TimedChunks(time));

        Assert.Equal(TimeSpan.FromMilliseconds(50), result.Timing.TimeToFirstToken);
        Assert.Equal(TimeSpan.FromSeconds(1), result.Timing.Elapsed);
        Assert.Equal(4d, result.Timing.OutputTokensPerSecond);
    }

    [Fact]
    public async Task CollectResponsesAsync_TtftIgnoresEmptyAndIncludesWhitespaceOnlyRefusalDelta()
    {
        var time = new ManualTimeProvider();
        var sut = new GenerationStreamCollector(time);

        var result = await sut.CollectResponsesAsync(TimedRefusalChunks(time));

        Assert.Equal(TimeSpan.FromMilliseconds(200), result.Timing.TimeToFirstToken);
        Assert.Equal(" Cannot comply.", result.Refusal);
    }

    [Theory]
    [InlineData("length")]
    [InlineData(" MAX_TOKENS ")]
    [InlineData("\tMaX_oUtPuT_ToKeNs\r\n")]
    public async Task CollectChatAsync_EmptyOutputLimitTerminalThrowsGenerationLimit(
        string finishReason)
    {
        var sut = new GenerationStreamCollector(TimeProvider.System);
        var chunks = AsAsync(
            new ChatResponse
            {
                IsTerminal = true,
                ContentDelta = " ",
                FinishReason = finishReason,
            });

        var exception = await Assert.ThrowsAsync<FoundryException>(
            () => sut.CollectChatAsync(chunks));

        Assert.Equal(ErrorCode.GenerationLimit, exception.ErrorCode);
        Assert.Equal(7, exception.ExitCode);
        Assert.Equal("Increase --max-tokens and try again.", exception.Hint);
    }

    [Fact]
    public async Task CollectChatAsync_ReportsRateWithCompletionTokensOnly()
    {
        var time = new ManualTimeProvider();
        var sut = new GenerationStreamCollector(time);

        var result = await sut.CollectChatAsync(TimedChunks(time, includePrompt: false));

        Assert.Null(result.Usage);
        Assert.Equal(4d, result.Timing.OutputTokensPerSecond);
    }

    [Fact]
    public async Task ChatAndCompleteCollector_PreviousDaemonFramingPreservesMetadataWithoutDuplicateText()
    {
        var frames = AsAsync<IpcMessage>(
            StreamEvent("""{"ContentDelta":"hello "}"""),
            StreamEvent("""{"ContentDelta":"world"}"""),
            StreamEvent(
                """{"ContentDelta":"","FinishReason":"stop","PromptTokens":8,"CompletionTokens":2}"""),
            new IpcResponse(IpcOps.ChatComplete, JsonDocument.Parse("{}").RootElement.Clone()));
        var client = Substitute.For<IIpcClient>();
        client.RequestStreamAsync(
                IpcOps.ChatComplete,
                Arg.Any<ChatCompleteArgs>(),
                Arg.Any<JsonTypeInfo<ChatCompleteArgs>>(),
                Arg.Any<CancellationToken>())
            .Returns(frames);
        client.RequestAsync(
                IpcOps.ChatClose,
                Arg.Any<ChatCloseArgs>(),
                Arg.Any<JsonTypeInfo<ChatCloseArgs>>(),
                Arg.Any<JsonTypeInfo<EmptyArgs>>(),
                Arg.Any<CancellationToken>())
            .Returns(new EmptyArgs());
        var gateway = Substitute.For<IFoundryDaemonGateway>();
        gateway.TryConnectAsync(Arg.Any<CancellationToken>()).Returns(client);
        gateway.EnsureReadyAsync(
                client,
                Arg.Any<IProgress<DaemonStartupEvent>?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var chat = new IpcChatService(gateway);
        await using var session = await chat.CreateSessionAsync("model");
        var normalized = new List<ChatResponse>();
        var rendered = new List<string>();
        var collector = new GenerationStreamCollector(TimeProvider.System);

        var result = await collector.CollectChatAsync(
            CaptureAsync(
                session.StreamCompletionAsync(
                    [new ChatMessage { Role = ChatRole.User, Content = "hi" }]),
                normalized),
            rendered.Add);

        Assert.Equal("hello world", result.Text);
        Assert.Equal(["hello ", "world"], rendered);
        Assert.Equal("stop", result.FinishReason);
        Assert.Equal(new GenerationUsage(8, 2, 10), result.Usage);
        var terminal = Assert.Single(normalized, chunk => chunk.IsTerminal);
        Assert.Equal("stop", terminal.FinishReason);
        Assert.Equal(8, terminal.PromptTokens);
        Assert.Equal(2, terminal.CompletionTokens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectResponsesAsync_TerminalOnlyVisibleContentUsesCompletionTimestamp(
        bool refusal)
    {
        var time = new AdvancingTimeProvider(TimeSpan.FromMilliseconds(100));
        var sut = new GenerationStreamCollector(time);
        var terminal = new ResponseChunk
        {
            ResponseId = "resp_1",
            ContentDelta = refusal ? string.Empty : "answer",
            Refusal = refusal ? "refused" : null,
            FinishReason = refusal ? "refusal" : "stop",
        };

        var result = await sut.CollectResponsesAsync(AsAsync(terminal));

        Assert.NotNull(result.Timing.TimeToFirstToken);
        Assert.InRange(
            result.Timing.TimeToFirstToken.Value,
            TimeSpan.Zero,
            result.Timing.Elapsed);
        Assert.Equal(result.Timing.Elapsed, result.Timing.TimeToFirstToken);
    }

    private static IpcStreamEvent StreamEvent(string json) =>
        new(
            IpcOps.ChatComplete,
            "token",
            JsonDocument.Parse(json).RootElement.Clone());

    private static async IAsyncEnumerable<T> CaptureAsync<T>(
        IAsyncEnumerable<T> source,
        ICollection<T> capture,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var item in source.WithCancellation(cancellationToken))
        {
            capture.Add(item);
            yield return item;
        }
    }

    private static async IAsyncEnumerable<T> AsAsync<T>(
        params T[] chunks)
    {
        foreach (var chunk in chunks)
        {
            await Task.Yield();
            yield return chunk;
        }
    }

    private static async IAsyncEnumerable<ChatResponse> TimedChunks(
        ManualTimeProvider time,
        bool includePrompt = true,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        time.Advance(TimeSpan.FromMilliseconds(50));
        yield return new ChatResponse { ContentDelta = "\n" };
        time.Advance(TimeSpan.FromMilliseconds(150));
        yield return new ChatResponse { ContentDelta = "answer" };
        time.Advance(TimeSpan.FromMilliseconds(800));
        yield return new ChatResponse
        {
            IsTerminal = true,
            FinishReason = "stop",
            PromptTokens = includePrompt ? 3 : null,
            CompletionTokens = 4,
        };
    }

    private static async IAsyncEnumerable<ResponseChunk> TimedRefusalChunks(
        ManualTimeProvider time,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        time.Advance(TimeSpan.FromMilliseconds(50));
        yield return new ResponseChunk { Refusal = string.Empty };
        time.Advance(TimeSpan.FromMilliseconds(150));
        yield return new ResponseChunk { Refusal = " " };
        time.Advance(TimeSpan.FromMilliseconds(300));
        yield return new ResponseChunk { Refusal = "Cannot comply." };
        time.Advance(TimeSpan.FromMilliseconds(500));
        yield return new ResponseChunk
        {
            ResponseId = "resp_1",
            FinishReason = "refusal",
        };
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _timestamp;

        public void Advance(TimeSpan duration) => _timestamp += duration.Ticks;
    }

    private sealed class AdvancingTimeProvider(TimeSpan step) : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            var timestamp = _timestamp;
            _timestamp += step.Ticks;
            return timestamp;
        }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class SubmitSlashCommand : IChatSlashCommand
    {
        public string Name => "submit";
        public IReadOnlyList<string> Aliases => Array.Empty<string>();
        public string Description => "Submit test prompt.";

        public Task<SlashResult> ExecuteAsync(
            ChatSessionContext context,
            string argument,
            CancellationToken cancellationToken) =>
            Task.FromResult(SlashResult.SubmitPrompt(argument));
    }

    private sealed class FakeVoiceInputSession : IChatVoiceInputSession
    {
        private readonly Queue<object?> _queue;

        public FakeVoiceInputSession(params object?[] inputs)
        {
            _queue = new Queue<object?>(inputs);
        }

        public bool Enabled { get; private set; } = true;

        public void Disable() => Enabled = false;

        public Task<string?> ReadInputAsync(CancellationToken cancellationToken)
        {
            if (_queue.Count == 0)
            {
                return Task.FromResult<string?>(null);
            }

            var next = _queue.Dequeue();
            if (next is Exception ex)
            {
                throw ex;
            }

            return Task.FromResult((string?)next);
        }
    }
}
