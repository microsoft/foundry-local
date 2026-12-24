// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Transcribe;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Transcribe;

[Trait("Category", "Unit")]
public class NonSpeechModelGuardTests
{
    [Fact]
    public void GuardTranscribeTarget_Speech_DoesNothing()
    {
        var detail = MakeDetail(ModelType.Speech);
        NonSpeechModelGuard.GuardTranscribeTarget(detail);
    }

    [Theory]
    [InlineData(ModelType.Chat)]
    [InlineData(ModelType.Embedding)]
    [InlineData(ModelType.Unknown)]
    public void GuardTranscribeTarget_NonSpeech_ThrowsInvalidArgumentWithChatHint(ModelType type)
    {
        var detail = MakeDetail(type);
        var ex = Assert.Throws<FoundryException>(() => NonSpeechModelGuard.GuardTranscribeTarget(detail));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("not a speech model", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("foundry chat", ex.Hint!, StringComparison.OrdinalIgnoreCase);
    }

    private static ModelDetail MakeDetail(ModelType type) => new()
    {
        Alias = "phi-4-mini",
        Id = "phi-4-mini-cpu",
        DisplayName = "Phi-4 Mini",
        Type = type,
    };
}
