// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Chat.Slash;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Chat.Slash;

[Trait("Category", "Unit")]
public class TuningSlashCommandTests
{
    [Fact]
    public async Task Temperature_NoArgument_ShowsCurrentValue()
    {
        var (router, ctx, renderer) = Build(new TemperatureSlashCommand());
        ctx.Options = new ChatCompletionOptions { Temperature = 0.42 };
        await router.DispatchAsync("/temperature", ctx, CancellationToken.None);
        Assert.Contains("0.42", renderer.Infos.Single());
    }

    [Fact]
    public async Task Temperature_NumericValue_StoresInOptions()
    {
        var (router, ctx, _) = Build(new TemperatureSlashCommand());
        await router.DispatchAsync("/temperature 0.7", ctx, CancellationToken.None);
        Assert.Equal(0.7, ctx.Options.Temperature);
    }

    [Fact]
    public async Task Temperature_DefaultClearsOverride()
    {
        var (router, ctx, _) = Build(new TemperatureSlashCommand());
        ctx.Options = new ChatCompletionOptions { Temperature = 0.5, MaxTokens = 200 };
        await router.DispatchAsync("/temperature default", ctx, CancellationToken.None);
        Assert.Null(ctx.Options.Temperature);
        // Other settings preserved.
        Assert.Equal(200, ctx.Options.MaxTokens);
    }

    [Theory]
    [InlineData("-0.1")]
    [InlineData("1.5")]
    [InlineData("not-a-number")]
    public async Task Temperature_InvalidValue_RendersError(string arg)
    {
        var (router, ctx, renderer) = Build(new TemperatureSlashCommand());
        await router.DispatchAsync($"/temperature {arg}", ctx, CancellationToken.None);
        var ex = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Null(ctx.Options.Temperature);
    }

    [Fact]
    public async Task TemperatureAlias_TempWorks()
    {
        var (router, ctx, _) = Build(new TemperatureSlashCommand());
        await router.DispatchAsync("/temp 0.3", ctx, CancellationToken.None);
        Assert.Equal(0.3, ctx.Options.Temperature);
    }

    [Fact]
    public async Task MaxTokens_PositiveInt_Stored()
    {
        var (router, ctx, _) = Build(new MaxTokensSlashCommand());
        await router.DispatchAsync("/max-tokens 256", ctx, CancellationToken.None);
        Assert.Equal(256, ctx.Options.MaxTokens);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("foo")]
    public async Task MaxTokens_Invalid_RendersError(string arg)
    {
        var (router, ctx, renderer) = Build(new MaxTokensSlashCommand());
        await router.DispatchAsync($"/max-tokens {arg}", ctx, CancellationToken.None);
        Assert.Single(renderer.Errors);
        Assert.Null(ctx.Options.MaxTokens);
    }

    [Fact]
    public async Task MaxTokens_DefaultClearsOverride()
    {
        var (router, ctx, _) = Build(new MaxTokensSlashCommand());
        ctx.Options = new ChatCompletionOptions { MaxTokens = 100, Temperature = 0.4 };
        await router.DispatchAsync("/max-tokens default", ctx, CancellationToken.None);
        Assert.Null(ctx.Options.MaxTokens);
        Assert.Equal(0.4, ctx.Options.Temperature);
    }

    private static (SlashCommandRouter Router, ChatSessionContext Ctx, CapturingRenderer Renderer) Build(IChatSlashCommand cmd)
    {
        var router = new SlashCommandRouter().Register(cmd);
        var renderer = new CapturingRenderer();
        var markdown = new SlashCommandRouterTests.TestMarkdownRenderer();
        var detail = new ModelDetail
        {
            Alias = "alpha", Id = "alpha-cpu", DisplayName = "Alpha", Type = ModelType.Chat,
        };
        var ctx = new ChatSessionContext(new ChatConversation(), renderer, markdown, router, detail);
        return (router, ctx, renderer);
    }
}
