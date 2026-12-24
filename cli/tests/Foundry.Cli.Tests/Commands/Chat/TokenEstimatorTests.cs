// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;

namespace Foundry.Cli.Tests.Commands.Chat;

[Trait("Category", "Unit")]
public class TokenEstimatorTests
{
    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("abc", 1)]   // 3/4 → ceil = 1
    [InlineData("abcd", 1)]  // 4/4
    [InlineData("abcde", 2)] // 5/4 → ceil = 2
    public void Estimate_String_UsesCharsOver4WithCeiling(string? input, int expected) =>
        Assert.Equal(expected, TokenEstimator.Estimate(input));

    [Fact]
    public void Estimate_Sequence_SumsEachItem() =>
        Assert.Equal(3, TokenEstimator.Estimate(new[] { "abcd", "abcd", "abcd" }));
}
