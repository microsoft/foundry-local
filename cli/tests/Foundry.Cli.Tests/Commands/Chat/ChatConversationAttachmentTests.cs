// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Chat.Images;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Chat;

[Trait("Category", "Unit")]
public class ChatConversationAttachmentTests
{
    [Fact]
    public void AddTurn_WithoutAttachments_ProducesEmptyList()
    {
        var conv = new ChatConversation();
        var turn = conv.AddTurn(ChatRole.User, "hi");
        Assert.Empty(turn.Attachments);
    }

    [Fact]
    public void AddTurn_WithAttachments_RecordsLightweightMetadata()
    {
        var conv = new ChatConversation();
        var attachments = new List<ChatTurnAttachment>
        {
            new("cat.png", "image/png", 200, 100),
            new("dog.jpg", "image/jpeg", 800, 600),
        };

        var turn = conv.AddTurn(ChatRole.User, "compare these", attachments);

        Assert.Equal(2, turn.Attachments.Count);
        Assert.Equal("cat.png", turn.Attachments[0].FileName);
        Assert.Equal("image/png", turn.Attachments[0].MimeType);
        Assert.Equal(200, turn.Attachments[0].WidthPx);
    }

    [Fact]
    public void BuildWireMessages_IgnoresAttachments()
    {
        var conv = new ChatConversation();
        conv.AddTurn(
            ChatRole.User,
            "see image",
            new List<ChatTurnAttachment> { new("a.png", "image/png", 32, 32) });
        var msgs = conv.BuildWireMessages();
        Assert.Single(msgs);
        Assert.Equal("see image", msgs[0].Content);
    }
}
