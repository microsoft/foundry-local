// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Chat.Images;
using Foundry.Cli.Commands.Chat.Slash;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Chat.Slash;

[Trait("Category", "Unit")]
public class ContextSlashCommandAttachmentTests
{
    [Fact]
    public async Task ExecuteAsync_WithPendingAttachments_RendersPendingListBeforeContextStats()
    {
        var renderer = new CapturingRenderer();
        var ctx = BuildContext(renderer);
        ctx.PendingImages.Add(new ImageAttachment(@"C:\a.png", "a.png", "image/png", 4, 4, new byte[] { 1, 2, 3 }));
        ctx.PendingImages.Add(new ImageAttachment(@"C:\b.jpg", "b.jpg", "image/jpeg", 8, 8, new byte[] { 1, 2 }));

        var cmd = new ContextSlashCommand();
        await cmd.ExecuteAsync(ctx, string.Empty, CancellationToken.None);

        // Pending images should appear in the renderer.Infos before the
        // "Model: …" line — order in CapturingRenderer.Infos is insertion order.
        Assert.NotEmpty(renderer.Infos);
        var first = renderer.Infos[0];
        Assert.Contains("a.png", first, StringComparison.Ordinal);
        Assert.Contains("b.jpg", first, StringComparison.Ordinal);
        Assert.Contains("Pending", first, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_NoPendingAttachments_DoesNotMentionPending()
    {
        var renderer = new CapturingRenderer();
        var ctx = BuildContext(renderer);

        var cmd = new ContextSlashCommand();
        await cmd.ExecuteAsync(ctx, string.Empty, CancellationToken.None);

        foreach (var info in renderer.Infos)
        {
            Assert.DoesNotContain("Pending", info, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static ChatSessionContext BuildContext(CapturingRenderer renderer)
    {
        return new ChatSessionContext(
            new ChatConversation(),
            renderer,
            new SlashCommandRouterTests.TestMarkdownRenderer(),
            new SlashCommandRouter(),
            new ModelDetail
            {
                Alias = "vlm",
                Id = "vlm-cpu",
                DisplayName = "VLM",
                Type = ModelType.Multimodal,
                ContextLength = 4096,
            });
    }
}
