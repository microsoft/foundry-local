// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Chat.Slash;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Chat.Slash;

[Trait("Category", "Unit")]
public class SlashCommandHandlerTests
{
    [Fact]
    public async Task Help_ListsRegisteredCommands()
    {
        var router = new SlashCommandRouter()
            .Register(new HelpSlashCommand())
            .Register(new ContextSlashCommand())
            .Register(new ExitSlashCommand());
        var (ctx, renderer) = BuildContext(router);

        await router.DispatchAsync("/help", ctx, CancellationToken.None);

        Assert.Equal(new[] { 3 }, renderer.TableRowCounts);
        var rows = Assert.Single(renderer.Tables);
        var context = Assert.Single(rows, row => row["Command"] == "/context [details]");
        Assert.Equal(
            "Show estimated context; add 'details' for usage, timing, and per-message data.",
            context["Description"]);
    }

    [Fact]
    public async Task Exit_ReturnsExit()
    {
        var router = new SlashCommandRouter().Register(new ExitSlashCommand());
        var (ctx, _) = BuildContext(router);
        Assert.Equal(SlashResult.Exit, await router.DispatchAsync("/exit", ctx, CancellationToken.None));
    }

    [Fact]
    public async Task Clear_DropsTurnsKeepsSystemPrompt()
    {
        var router = new SlashCommandRouter().Register(new ClearSlashCommand());
        var (ctx, _) = BuildContext(router);
        ctx.Conversation.SetSystemPrompt("be brief");
        ctx.Conversation.AddTurn(ChatRole.User, "hi");

        await router.DispatchAsync("/clear", ctx, CancellationToken.None);
        Assert.Empty(ctx.Conversation.Turns);
        Assert.Equal("be brief", ctx.Conversation.SystemPrompt);
    }

    [Fact]
    public async Task History_NoMessages_RendersInfoNoTable()
    {
        var router = new SlashCommandRouter().Register(new HistorySlashCommand());
        var (ctx, renderer) = BuildContext(router);

        await router.DispatchAsync("/history", ctx, CancellationToken.None);
        Assert.Single(renderer.Infos);
        Assert.Empty(renderer.TableRowCounts);
    }

    [Fact]
    public async Task History_RendersTableWithOneRowPerTurn()
    {
        var router = new SlashCommandRouter().Register(new HistorySlashCommand());
        var (ctx, renderer) = BuildContext(router);
        ctx.Conversation.AddTurn(ChatRole.User, "hi");
        ctx.Conversation.AddTurn(ChatRole.Assistant, new string('x', 200));

        await router.DispatchAsync("/history", ctx, CancellationToken.None);
        Assert.Equal(new[] { 2 }, renderer.TableRowCounts);
    }

    [Fact]
    public async Task Copy_NoAssistantResponse_RendersError()
    {
        var router = new SlashCommandRouter().Register(new CopySlashCommand(_ => { }));
        var (ctx, renderer) = BuildContext(router);
        ctx.Conversation.AddTurn(ChatRole.User, "hi");

        await router.DispatchAsync("/copy", ctx, CancellationToken.None);

        var error = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.InvalidArgument, error.ErrorCode);
        Assert.Contains("No assistant response", error.Message);
    }

    [Fact]
    public async Task Copy_CopiesMostRecentAssistantResponse()
    {
        string? copied = null;
        var router = new SlashCommandRouter().Register(new CopySlashCommand(value => copied = value));
        var (ctx, renderer) = BuildContext(router);
        ctx.Conversation.AddTurn(ChatRole.Assistant, "first answer");
        ctx.Conversation.AddTurn(ChatRole.User, "next question");
        ctx.Conversation.AddTurn(ChatRole.Assistant, "second answer");

        await router.DispatchAsync("/copy", ctx, CancellationToken.None);

        Assert.Equal("second answer", copied);
        Assert.Single(renderer.Successes);
    }

    [Fact]
    public async Task Copy_WhenClipboardThrowsPlatformNotSupported_RendersUniformEnvelope()
    {
        var router = new SlashCommandRouter().Register(new CopySlashCommand(
            _ => throw new PlatformNotSupportedException("no clip.exe found")));
        var (ctx, renderer) = BuildContext(router);
        ctx.Conversation.AddTurn(ChatRole.Assistant, "answer");

        await router.DispatchAsync("/copy", ctx, CancellationToken.None);

        var error = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.InvalidArgument, error.ErrorCode);
        Assert.Equal(Foundry.Core.Platform.ClipboardErrors.UnavailableMessage, error.Message);
        Assert.Equal(Foundry.Core.Platform.ClipboardErrors.BuildHint(), error.Hint);
        Assert.IsType<PlatformNotSupportedException>(error.InnerException);
    }

    [Fact]
    public async Task System_SetsPrompt()
    {
        var router = new SlashCommandRouter().Register(new SystemSlashCommand());
        var (ctx, _) = BuildContext(router);

        await router.DispatchAsync("/system You are a Python expert.", ctx, CancellationToken.None);
        Assert.Equal("You are a Python expert.", ctx.Conversation.SystemPrompt);
    }

    [Fact]
    public async Task System_EmptyArgumentClearsPrompt()
    {
        var router = new SlashCommandRouter().Register(new SystemSlashCommand());
        var (ctx, _) = BuildContext(router);
        ctx.Conversation.SetSystemPrompt("first");

        await router.DispatchAsync("/system", ctx, CancellationToken.None);
        Assert.Null(ctx.Conversation.SystemPrompt);
    }

    [Fact]
    public async Task Context_DefaultRendersHeadlineOnlyForRoutineStop()
    {
        var router = new SlashCommandRouter().Register(new ContextSlashCommand());
        var (ctx, renderer) = BuildContext(router);
        ctx.Conversation.AddTurn(ChatRole.User, "hello world");
        ctx.RecordSuccessfulResult(new GenerationResult(
            "answer",
            string.Empty,
            "stop",
            new GenerationUsage(8, 2, 10),
            new GenerationTiming(
                TimeSpan.FromMilliseconds(180),
                TimeSpan.FromSeconds(1.4),
                1.43),
            ResponseId: null));

        await router.DispatchAsync("/context", ctx, CancellationToken.None);

        Assert.Equal(
            new[] { "Model: alpha  Estimated context: 3 / 4096 tokens (0%)" },
            renderer.Infos);
        var output = string.Join(Environment.NewLine, renderer.Infos);
        Assert.DoesNotContain("prompt", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("completion", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("total", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("finish stop", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TTFT", output, StringComparison.Ordinal);
        Assert.DoesNotContain("elapsed", output, StringComparison.Ordinal);
        Assert.Empty(renderer.TableRowCounts);
    }

    [Fact]
    public async Task Context_DetailsAddsSessionKnownUsageAndPerMessageTable()
    {
        var router = new SlashCommandRouter().Register(new ContextSlashCommand());
        var (ctx, renderer) = BuildContext(router);
        ctx.Conversation.AddTurn(ChatRole.User, "hello world");
        ctx.RecordSuccessfulResult(new GenerationResult(
            "answer",
            string.Empty,
            "length",
            new GenerationUsage(8, 2, 10),
            new GenerationTiming(null, TimeSpan.FromMilliseconds(20), null),
            ResponseId: null));

        await router.DispatchAsync("/context details", ctx, CancellationToken.None);

        Assert.Equal(
            new[]
            {
                "Model: alpha  Estimated context: 3 / 4096 tokens (0%)",
                "Last turn: Known usage 8 prompt | 2 completion | Output limit reached. | elapsed 20 ms",
                "Session known usage: 8 prompt | 2 completion | 10 total",
            },
            renderer.Infos);
        var output = string.Join(Environment.NewLine, renderer.Infos);
        Assert.DoesNotContain("finish length", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("10 total", renderer.Infos[1], StringComparison.Ordinal);
        Assert.Equal([1], renderer.TableRowCounts);
    }

    [Fact]
    public async Task Context_UnsupportedArgumentRendersUsageError()
    {
        var router = new SlashCommandRouter().Register(new ContextSlashCommand());
        var (ctx, renderer) = BuildContext(router);

        await router.DispatchAsync("/context detail", ctx, CancellationToken.None);

        var error = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.InvalidArgument, error.ErrorCode);
        Assert.Equal("Usage: /context [details]", error.Message);
        Assert.Empty(renderer.Infos);
        Assert.Empty(renderer.TableRowCounts);
    }

    [Fact]
    public async Task Context_NearFull_EmitsWarning()
    {
        var router = new SlashCommandRouter().Register(new ContextSlashCommand());
        var (ctx, renderer) = BuildContext(router, contextLength: 100);
        // Use a long message to push >= 90% of 100 → need ~360+ chars (chars/4 = 90 tokens).
        ctx.Conversation.AddTurn(ChatRole.User, new string('x', 400));

        await router.DispatchAsync("/context", ctx, CancellationToken.None);
        Assert.Single(renderer.Warnings);
    }

    [Fact]
    public async Task Context_ZeroUsageThenUnavailableUsage_PreservesCumulativeUsage()
    {
        var router = new SlashCommandRouter().Register(new ContextSlashCommand());
        var (ctx, renderer) = BuildContext(router);
        var timing = new GenerationTiming(null, TimeSpan.Zero, null);
        ctx.RecordSuccessfulResult(new GenerationResult(
            "first", string.Empty, "stop", GenerationUsage.Zero, timing, null));
        ctx.RecordSuccessfulResult(new GenerationResult(
            "second", string.Empty, "stop", null, timing, null));

        await router.DispatchAsync("/context details", ctx, CancellationToken.None);

        Assert.Contains(
            "Session known usage: 0 prompt | 0 completion | 0 total",
            renderer.Infos);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(10, null)]
    [InlineData(null, 100.25)]
    [InlineData(10, 100.25)]
    public async Task Context_DetailsFormatsTimingInLastTurnSummary(
        int? firstTokenMilliseconds,
        double? outputTokensPerSecond)
    {
        var router = new SlashCommandRouter().Register(new ContextSlashCommand());
        var (ctx, renderer) = BuildContext(router);
        var timing = new GenerationTiming(
            firstTokenMilliseconds is int milliseconds ? TimeSpan.FromMilliseconds(milliseconds) : null,
            TimeSpan.FromMilliseconds(20),
            outputTokensPerSecond);
        ctx.RecordSuccessfulResult(new GenerationResult(
            "answer", string.Empty, "stop", null, timing, null));

        await router.DispatchAsync("/context details", ctx, CancellationToken.None);

        var summary = Assert.Single(renderer.Infos, line =>
            line.StartsWith("Last turn:", StringComparison.Ordinal));
        Assert.Contains("Known usage unavailable", summary, StringComparison.Ordinal);
        Assert.Contains("elapsed 20 ms", summary, StringComparison.Ordinal);
        if (firstTokenMilliseconds is int firstTokenMs)
        {
            Assert.Contains($"TTFT {firstTokenMs} ms", summary, StringComparison.Ordinal);
        }
        if (outputTokensPerSecond is double rate)
        {
            Assert.Contains($"output {rate:0.##} tokens/sec", summary, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("finish stop", summary, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("length")]
    [InlineData("max_tokens")]
    [InlineData("max_output_tokens")]
    public async Task Context_DefaultRendersMeaningfulOutcomeWithoutPerTurnMetrics(
        string finishReason)
    {
        var router = new SlashCommandRouter().Register(new ContextSlashCommand());
        var (ctx, renderer) = BuildContext(router);
        ctx.RecordSuccessfulResult(new GenerationResult(
            "answer",
            string.Empty,
            finishReason,
            new GenerationUsage(8, 2, 10),
            new GenerationTiming(null, TimeSpan.FromMilliseconds(20), OutputTokensPerSecond: null),
            ResponseId: null));

        await router.DispatchAsync("/context", ctx, CancellationToken.None);

        Assert.Equal(
            new[]
            {
                "Model: alpha  Estimated context: 0 / 4096 tokens (0%)",
                "Last turn: Output limit reached.",
            },
            renderer.Infos);
        var output = string.Join(Environment.NewLine, renderer.Infos);
        Assert.DoesNotContain("prompt", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("completion", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("total", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"finish {finishReason}", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("elapsed", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_MissingArgument_RendersError()
    {
        var router = new SlashCommandRouter().Register(new AddSlashCommand((_) => Array.Empty<byte>(), (_) => false));
        var (ctx, renderer) = BuildContext(router);

        await router.DispatchAsync("/add", ctx, CancellationToken.None);
        var ex = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }

    [Fact]
    public async Task Add_NonexistentFile_RendersError()
    {
        var router = new SlashCommandRouter().Register(new AddSlashCommand(_ => Array.Empty<byte>(), _ => false));
        var (ctx, renderer) = BuildContext(router);

        await router.DispatchAsync("/add missing.txt", ctx, CancellationToken.None);
        Assert.Single(renderer.Errors);
        Assert.Empty(ctx.Conversation.Turns);
    }

    [Fact]
    public async Task Add_BinaryFile_Rejected()
    {
        var bytes = new byte[] { 0x48, 0x00, 0x69 }; // contains NUL
        var router = new SlashCommandRouter().Register(new AddSlashCommand(_ => bytes, _ => true));
        var (ctx, renderer) = BuildContext(router);

        await router.DispatchAsync("/add file.bin", ctx, CancellationToken.None);
        Assert.Single(renderer.Errors);
        Assert.Empty(ctx.Conversation.Turns);
    }

    [Fact]
    public async Task Add_TextFile_AppendsTurnWithHeader()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("hello world");
        var router = new SlashCommandRouter().Register(new AddSlashCommand(_ => bytes, _ => true));
        var (ctx, renderer) = BuildContext(router);

        await router.DispatchAsync("/add notes.md", ctx, CancellationToken.None);
        var turn = Assert.Single(ctx.Conversation.Turns);
        Assert.Equal(ChatRole.User, turn.Role);
        Assert.Contains("hello world", turn.Content);
        Assert.Contains("--- Contents of notes.md ---", turn.Content);
        Assert.Single(renderer.Successes);
    }

    private static (ChatSessionContext Context, CapturingRenderer Renderer) BuildContext(
        SlashCommandRouter router, long? contextLength = 4096)
    {
        var renderer = new CapturingRenderer();
        var markdown = new SlashCommandRouterTests.TestMarkdownRenderer();
        var detail = new ModelDetail
        {
            Alias = "alpha",
            Id = "alpha-cpu",
            DisplayName = "Alpha",
            Type = ModelType.Chat,
            ContextLength = contextLength,
        };
        return (new ChatSessionContext(new ChatConversation(), renderer, markdown, router, detail), renderer);
    }
}
