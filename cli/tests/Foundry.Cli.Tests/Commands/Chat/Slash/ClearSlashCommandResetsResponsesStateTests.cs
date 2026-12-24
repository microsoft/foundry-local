// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Chat.Images;
using Foundry.Cli.Commands.Chat.Slash;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Chat.Slash;

[Trait("Category", "Unit")]
public class ClearSlashCommandResetsResponsesStateTests
{
    [Fact]
    public async Task ExecuteAsync_ResetsPendingImagesAndResponsesTransport()
    {
        var renderer = new CapturingRenderer();
        var router = ChatCommandTree.BuildSlashCommandRouter();
        var detail = new ModelDetail
        {
            Alias = "a",
            Id = "a-cpu",
            DisplayName = "A",
            Type = ModelType.Multimodal,
        };
        var ctx = new ChatSessionContext(
            new ChatConversation(),
            renderer,
            new SlashCommandRouterTests.TestMarkdownRenderer(),
            router,
            detail);
        ctx.PendingImages.Add(new ImageAttachment(@"C:\x.png", "x.png", "image/png", 10, 10, new byte[] { 1 }));
        ctx.LastResponseId = "resp_999";
        ctx.UseResponsesTransport = true;

        var clear = new ClearSlashCommand();
        var result = await clear.ExecuteAsync(ctx, string.Empty, CancellationToken.None);

        Assert.Equal(SlashResult.Continue, result);
        Assert.Empty(ctx.PendingImages);
        Assert.Null(ctx.LastResponseId);
        Assert.False(ctx.UseResponsesTransport);
    }
}
