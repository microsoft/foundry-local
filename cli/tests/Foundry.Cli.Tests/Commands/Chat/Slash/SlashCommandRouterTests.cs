// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Chat.Markdown;
using Foundry.Cli.Commands.Chat.Slash;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Chat;

[Trait("Category", "Unit")]
public class SlashCommandRouterTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("hello", false)]
    [InlineData("/", true)]
    [InlineData("/help", true)]
    [InlineData("/help me", true)]
    public void IsSlashCommand_DetectsLeadingSlash(string? input, bool expected) =>
        Assert.Equal(expected, SlashCommandRouter.IsSlashCommand(input));

    [Fact]
    public void Register_DuplicateName_Throws()
    {
        var router = new SlashCommandRouter().Register(new ExitSlashCommand());
        Assert.Throws<ArgumentException>(() => router.Register(new ExitSlashCommand()));
    }

    [Fact]
    public async Task DispatchAsync_KnownCommand_RoutesToHandler()
    {
        var (router, ctx, recorder) = BuildRouter(new RecordingCommand());
        var result = await router.DispatchAsync("/rec arg1 arg2", ctx, CancellationToken.None);

        Assert.Equal(SlashResult.Continue, result);
        Assert.Equal("arg1 arg2", recorder.LastArgument);
    }

    [Fact]
    public async Task DispatchAsync_UnknownCommand_RendersErrorAndContinues()
    {
        var (router, ctx, _) = BuildRouter(new RecordingCommand());
        var renderer = (CapturingRenderer)ctx.Renderer;
        var result = await router.DispatchAsync("/unknown", ctx, CancellationToken.None);

        Assert.Equal(SlashResult.Continue, result);
        var error = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.InvalidArgument, error.ErrorCode);
        Assert.Contains("/unknown", error.Message);
    }

    [Fact]
    public async Task DispatchAsync_AliasIsCaseInsensitive()
    {
        var (router, ctx, _) = BuildRouter(new HelpSlashCommand(), new ExitSlashCommand());
        var result = await router.DispatchAsync("/QUIT", ctx, CancellationToken.None);
        Assert.Equal(SlashResult.Exit, result);
    }

    [Fact]
    public async Task DispatchAsync_EmptyName_RendersError()
    {
        var (router, ctx, _) = BuildRouter(new HelpSlashCommand());
        var renderer = (CapturingRenderer)ctx.Renderer;
        await router.DispatchAsync("/   ", ctx, CancellationToken.None);
        Assert.Single(renderer.Errors);
    }

    private static (SlashCommandRouter Router, ChatSessionContext Context, RecordingCommand Recorder) BuildRouter(params IChatSlashCommand[] commands)
    {
        var router = new SlashCommandRouter();
        RecordingCommand? rec = null;
        foreach (var c in commands)
        {
            router.Register(c);
            if (c is RecordingCommand recCmd)
            {
                rec = recCmd;
            }
        }

        var renderer = new CapturingRenderer();
        var markdown = new TestMarkdownRenderer();
        var ctx = new ChatSessionContext(
            new ChatConversation(),
            renderer,
            markdown,
            router,
            new ModelDetail
            {
                Alias = "alpha", Id = "alpha-cpu", DisplayName = "Alpha", Type = ModelType.Chat,
            });
        return (router, ctx, rec ?? new RecordingCommand());
    }

    private sealed class RecordingCommand : IChatSlashCommand
    {
        public string Name => "rec";
        public IReadOnlyList<string> Aliases => Array.Empty<string>();
        public string Description => "test";
        public string? LastArgument { get; private set; }

        public Task<SlashResult> ExecuteAsync(ChatSessionContext context, string argument, CancellationToken cancellationToken)
        {
            LastArgument = argument;
            return Task.FromResult(SlashResult.Continue);
        }
    }

    internal sealed class TestMarkdownRenderer : IChatMarkdownRenderer
    {
        public List<string> Renders { get; } = new();
        public void Render(string markdown) => Renders.Add(markdown);
    }
}
