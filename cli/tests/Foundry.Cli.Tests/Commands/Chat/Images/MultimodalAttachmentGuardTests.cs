// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Chat.Images;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Chat.Images;

[Trait("Category", "Unit")]
public class MultimodalAttachmentGuardTests
{
    [Theory]
    [InlineData(ModelType.Chat)]
    [InlineData(ModelType.Speech)]
    [InlineData(ModelType.Embedding)]
    [InlineData(ModelType.Unknown)]
    public void RequireMultimodalModel_NonMultimodal_Throws(ModelType type)
    {
        var detail = MakeDetail(type);
        var ex = Assert.Throws<FoundryException>(() =>
            MultimodalAttachmentGuard.RequireMultimodalModel(detail));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("multimodal", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(ex.Hint);
        Assert.Contains("model list", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("multimodal", ex.Hint!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RequireMultimodalModel_Multimodal_DoesNotThrow()
    {
        MultimodalAttachmentGuard.RequireMultimodalModel(MakeDetail(ModelType.Multimodal));
    }

    [Fact]
    public void RequireMultimodalModel_Null_Throws()
    {
        Assert.Throws<ArgumentNullException>(() =>
            MultimodalAttachmentGuard.RequireMultimodalModel(null!));
    }

    private static ModelDetail MakeDetail(ModelType type) => new()
    {
        Alias = "phi-4-multimodal",
        Id = "phi-4-multimodal-cpu",
        DisplayName = "Phi 4 Multimodal",
        Type = type,
    };
}
