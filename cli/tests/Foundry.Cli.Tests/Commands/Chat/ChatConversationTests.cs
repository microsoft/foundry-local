// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Chat;

[Trait("Category", "Unit")]
public class ChatConversationTests
{
    [Fact]
    public void AddTurn_RecordsRoleContentAndTimestamp()
    {
        var sut = new ChatConversation();
        var before = DateTimeOffset.UtcNow.AddMilliseconds(-1);
        var turn = sut.AddTurn(ChatRole.User, "hello");
        var after = DateTimeOffset.UtcNow.AddMilliseconds(1);

        Assert.Equal(ChatRole.User, turn.Role);
        Assert.Equal("hello", turn.Content);
        Assert.InRange(turn.Timestamp, before, after);
        Assert.Single(sut.Turns);
    }

    [Fact]
    public void Clear_KeepsSystemPromptDropsTurns()
    {
        var sut = new ChatConversation();
        sut.SetSystemPrompt("be brief");
        sut.AddTurn(ChatRole.User, "hi");
        sut.AddTurn(ChatRole.Assistant, "hello");

        sut.Clear();

        Assert.Empty(sut.Turns);
        Assert.Equal("be brief", sut.SystemPrompt);
    }

    [Fact]
    public void SetSystemPrompt_NullOrWhitespace_Clears()
    {
        var sut = new ChatConversation();
        sut.SetSystemPrompt("first");
        sut.SetSystemPrompt("   ");

        Assert.Null(sut.SystemPrompt);
    }

    [Fact]
    public void BuildWireMessages_PrependsSystemPromptThenTurns()
    {
        var sut = new ChatConversation();
        sut.SetSystemPrompt("be brief");
        sut.AddTurn(ChatRole.User, "hi");
        sut.AddTurn(ChatRole.Assistant, "hello");

        var wire = sut.BuildWireMessages();

        Assert.Collection(wire,
            m => { Assert.Equal(ChatRole.System, m.Role); Assert.Equal("be brief", m.Content); },
            m => { Assert.Equal(ChatRole.User, m.Role); Assert.Equal("hi", m.Content); },
            m => { Assert.Equal(ChatRole.Assistant, m.Role); Assert.Equal("hello", m.Content); });
    }

    [Fact]
    public void BuildWireMessages_NoSystemPrompt_OmitsSystemTurn()
    {
        var sut = new ChatConversation();
        sut.AddTurn(ChatRole.User, "hi");

        var wire = sut.BuildWireMessages();
        Assert.Single(wire);
        Assert.Equal(ChatRole.User, wire[0].Role);
    }
}
