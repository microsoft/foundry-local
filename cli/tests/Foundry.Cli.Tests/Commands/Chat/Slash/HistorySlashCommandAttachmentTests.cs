// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Chat.Images;
using Foundry.Cli.Commands.Chat.Slash;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Chat.Slash;

[Trait("Category", "Unit")]
public class HistorySlashCommandAttachmentTests
{
    [Fact]
    public async Task ExecuteAsync_TurnWithAttachments_RendersImageMarkersInMessageColumn()
    {
        var renderer = new CapturingRenderer();
        var conversation = new ChatConversation();
        conversation.AddTurn(
            ChatRole.User,
            "What's in this picture?",
            new[]
            {
                new ChatTurnAttachment("hello.png", "image/png", 100, 200),
                new ChatTurnAttachment("world.jpg", "image/jpeg", 50, 50),
            });

        var ctx = new ChatSessionContext(
            conversation,
            renderer,
            new SlashCommandRouterTests.TestMarkdownRenderer(),
            new SlashCommandRouter(),
            new ModelDetail { Alias = "vlm", Id = "vlm-cpu", DisplayName = "VLM", Type = ModelType.Multimodal });

        var cmd = new HistorySlashCommand();
        await cmd.ExecuteAsync(ctx, string.Empty, CancellationToken.None);

        var table = Assert.Single(renderer.Tables);
        var row = Assert.Single(table);
        var message = row["Message"];
        Assert.Contains("[image: hello.png]", message, StringComparison.Ordinal);
        Assert.Contains("[image: world.jpg]", message, StringComparison.Ordinal);
        Assert.Contains("What's in this picture?", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_TurnWithoutAttachments_RendersUnchanged()
    {
        var renderer = new CapturingRenderer();
        var conversation = new ChatConversation();
        conversation.AddTurn(ChatRole.User, "hello");

        var ctx = new ChatSessionContext(
            conversation,
            renderer,
            new SlashCommandRouterTests.TestMarkdownRenderer(),
            new SlashCommandRouter(),
            new ModelDetail { Alias = "a", Id = "a-cpu", DisplayName = "A", Type = ModelType.Chat });

        var cmd = new HistorySlashCommand();
        await cmd.ExecuteAsync(ctx, string.Empty, CancellationToken.None);

        var table = Assert.Single(renderer.Tables);
        var row = Assert.Single(table);
        Assert.Equal("hello", row["Message"]);
    }
}
