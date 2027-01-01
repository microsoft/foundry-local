// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Chat;

[Trait("Category", "Unit")]
public class ChatModelRedirectTests
{
    [Theory]
    [InlineData(ModelType.Chat)]
    [InlineData(ModelType.Multimodal)]
    [InlineData(ModelType.Unknown)]
    public void GuardChatTarget_ChatCompatibleOrUnknown_DoesNothing(ModelType type)
    {
        var detail = MakeDetail(type);
        // Should not throw.
        ChatModelRedirect.GuardChatTarget(detail);
    }

    [Fact]
    public void GuardChatTarget_Speech_ThrowsInvalidArgumentWithTranscribeHint()
    {
        var detail = MakeDetail(ModelType.Speech);
        var ex = Assert.Throws<FoundryException>(() => ChatModelRedirect.GuardChatTarget(detail));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("speech model", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("transcribe", ex.Hint!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(ModelType.Embedding, "foundry embed")]
    [InlineData(ModelType.Ranking, "rank")]
    [InlineData(ModelType.Decision, "decide")]
    public void GuardChatTarget_NonChatModel_UsesMatchingCommand(ModelType type, string command)
    {
        var detail = MakeDetail(type);

        var ex = Assert.Throws<FoundryException>(() => ChatModelRedirect.GuardChatTarget(detail));

        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains(command, ex.Hint!, StringComparison.OrdinalIgnoreCase);
    }

    private static ModelDetail MakeDetail(ModelType type) => new()
    {
        Alias = "whisper-medium",
        Id = "whisper-medium-cpu",
        DisplayName = "Whisper Medium",
        Type = type,
    };
}
