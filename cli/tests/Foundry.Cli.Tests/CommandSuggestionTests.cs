// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Cli;

namespace Foundry.Cli.Tests;

public class CommandSuggestionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void FindClosest_PreservesFirstCandidateOnDistanceTie()
    {
        Assert.Equal("abce", CommandSuggestion.FindClosest("abcd", ["wxyz", "abce", "abcf"]));
        Assert.Equal("abcf", CommandSuggestion.FindClosest("abcd", ["abcf", "abce", "wxyz"]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FindClosest_IncludesCandidateExactlyAtThreshold()
    {
        Assert.Equal("abxy", CommandSuggestion.FindClosest("abcd", ["wxyz", "abxy"]));
        Assert.Null(CommandSuggestion.FindClosest("abcd", ["axyz", "wxyz"]));
    }

    private static readonly string[] KnownCommands = ["model", "config", "chat", "server"];

    [Fact]
    [Trait("Category", "Unit")]
    public void FindClosest_ExactMatch_ReturnsItself()
    {
        Assert.Equal("model", CommandSuggestion.FindClosest("model", KnownCommands));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FindClosest_TypoForModel_SuggestsModel()
    {
        Assert.Equal("model", CommandSuggestion.FindClosest("mdoel", KnownCommands));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FindClosest_TypoForConfig_SuggestsConfig()
    {
        Assert.Equal("config", CommandSuggestion.FindClosest("confog", KnownCommands));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FindClosest_CaseInsensitive()
    {
        Assert.Equal("model", CommandSuggestion.FindClosest("MODL", KnownCommands));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FindClosest_TooFar_ReturnsNull()
    {
        // Wildly unrelated input — outside the threshold for every candidate.
        Assert.Null(CommandSuggestion.FindClosest("xyzzy", KnownCommands));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FindClosest_EmptyInput_ReturnsNull()
    {
        Assert.Null(CommandSuggestion.FindClosest("", KnownCommands));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FindClosest_EmptyCandidates_ReturnsNull()
    {
        Assert.Null(CommandSuggestion.FindClosest("model", Array.Empty<string>()));
    }
}
