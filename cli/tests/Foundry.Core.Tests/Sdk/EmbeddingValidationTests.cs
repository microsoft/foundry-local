// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class EmbeddingValidationTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ValidateResult_RejectsIncompleteOrInvalidVectors(int scenario)
    {
        IReadOnlyList<float[]> vectors = scenario switch
        {
            0 => [],
            1 => [Array.Empty<float>()],
            2 => [new[] { float.NaN }],
            _ => [new[] { 1f }, new[] { 1f, 2f }],
        };
        var result = new EmbeddingResult("model", vectors, 1, 1);
        Assert.Throws<FoundryException>(() => EmbeddingValidation.ValidateResult(result, scenario == 3 ? 2 : 1));
    }

    [Fact]
    public void ValidateInput_RejectsEmptyBatchOrMember()
    {
        Assert.Throws<FoundryException>(() => EmbeddingValidation.ValidateInput("model", []));
        Assert.Throws<FoundryException>(() => EmbeddingValidation.ValidateInput("model", ["valid", " "]));
    }
}
