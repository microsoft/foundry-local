// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Text;

namespace Foundry.Core.Tests.Text;

[Trait("Category", "Unit")]
public class FuzzyMatcherTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(int.MaxValue)]
    public void FindClose_PreservesReferenceRanking(int cutoff)
    {
        const string input = "phi-4-Mini-cuda";
        var candidates = new[]
        {
            input, "phi-4-mini-cuda", "phi-4-min-cuda", "phi-4-mini-cpu",
            "phi-4-mimi-cuda", "phi-4-minis-cuda", "unrelated-model",
        };
        var expected = candidates
            .Where(candidate => !string.Equals(input, candidate, StringComparison.Ordinal))
            .Select(candidate => (Value: candidate,
                Distance: LevenshteinDistanceTests.ReferenceDistance(input, candidate, ignoreCase: true)))
            .Where(candidate => candidate.Distance <= cutoff)
            .OrderBy(candidate => candidate.Distance)
            .ThenBy(candidate => candidate.Value, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .Select(candidate => candidate.Value)
            .ToArray();

        Assert.Equal(expected, FuzzyMatcher.FindClose(input, candidates, cutoff));
    }

    private static readonly string[] Aliases = new[]
    {
        "phi-4-mini",
        "phi-4-mini-cuda",
        "phi-4-mini-cpu",
        "qwen2.5-coder-7b",
        "deepseek-r1",
    };

    [Fact]
    public void FindClose_ExactMatch_IsExcluded()
    {
        // Caller already had a hit — fuzzy suggestions would be noise.
        var result = FuzzyMatcher.FindClose("phi-4-mini", Aliases);
        Assert.DoesNotContain("phi-4-mini", result);
    }

    [Fact]
    public void FindClose_SingleCloseMatch_DistanceOne_Returned()
    {
        var result = FuzzyMatcher.FindClose("phi-4-mimi", Aliases);
        Assert.Contains("phi-4-mini", result);
    }

    [Fact]
    public void FindClose_OrdersByDistanceThenAlphabetically()
    {
        // Two pairs at different distances, both pairs internally tied, so we
        // can assert distance-first then alpha-second ordering.
        // From "abcd": "abce" and "abcf" are distance 1 (one substitution);
        // "abxy" and "wxyz"... we need two more at distance 2.
        // Easier: explicitly hand-pick distances.
        // - "abcd" → "abce" : 1 (substitute d→e)
        // - "abcd" → "abcf" : 1 (substitute d→f)
        // - "abcd" → "abxy" : 2 (substitute c→x, d→y)
        // - "abcd" → "abzy" : 2 (substitute c→z, d→y)
        var pool = new[] { "abcf", "abxy", "abce", "abzy" };
        var result = FuzzyMatcher.FindClose("abcd", pool, maxDistance: 2);
        Assert.Equal(new[] { "abce", "abcf", "abxy", "abzy" }, result);
    }

    [Fact]
    public void FindClose_NothingWithinThreshold_ReturnsEmpty()
    {
        var result = FuzzyMatcher.FindClose("totally-unrelated-name", Aliases);
        Assert.Empty(result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void FindClose_EmptyOrWhitespaceInput_ReturnsEmpty(string input)
    {
        Assert.Empty(FuzzyMatcher.FindClose(input, Aliases));
    }

    [Fact]
    public void FindClose_IsCaseInsensitive()
    {
        var result = FuzzyMatcher.FindClose("PHI-4-MIMI", Aliases);
        Assert.Contains("phi-4-mini", result);
    }

    [Fact]
    public void FindClose_RespectsMaxResults()
    {
        // Six candidates all at distance 1 from "aa" — the cap should clip
        // the result list to maxResults regardless of how many qualify.
        var many = new[] { "ab", "ac", "ad", "ae", "af", "ag" };
        var result = FuzzyMatcher.FindClose("aa", many, maxDistance: 1, maxResults: 3);
        Assert.Equal(3, result.Count);
    }

    [Fact]
    public void FindClose_NullCandidate_IsSkipped()
    {
        // FindClose's parameter type is IEnumerable<string?> precisely so callers
        // can pass loose data sources (e.g. catalogs that may yield nulls) without
        // a null-forgiving suppression — null entries are dropped silently.
        var withNull = new string?[] { "phi-4-mini", null, "phi-4-mini-cpu" };
        var result = FuzzyMatcher.FindClose("phi-4-mimi", withNull);
        Assert.Contains("phi-4-mini", result);
    }

    [Fact]
    public void FindClose_CaseOnlyDifference_IsSuggested()
    {
        // When the catalog lookup is case-sensitive, a user typing the right
        // alias with the wrong casing should still see a "did you mean …" hint
        // pointing at the canonical entry — i.e. distance 0 (case-insensitive)
        // is only excluded when the casing also matches.
        var result = FuzzyMatcher.FindClose("PHI-4-MINI", Aliases);
        Assert.Contains("phi-4-mini", result);
    }

    [Fact]
    public void FindClose_OrdinalExactMatch_IsExcluded_EvenWhenCaseMatches()
    {
        // Belt-and-braces around FindClose_CaseOnlyDifference_IsSuggested:
        // when casing matches exactly, the candidate must drop out (caller
        // already had a definitive hit).
        var result = FuzzyMatcher.FindClose("phi-4-mini", new[] { "phi-4-mini", "phi-4-min" });
        Assert.DoesNotContain("phi-4-mini", result);
        // …but other close candidates are still surfaced.
        Assert.Contains("phi-4-min", result);
    }

    [Fact]
    public void FindClose_NonPositiveMaxResults_ReturnsEmpty()
    {
        Assert.Empty(FuzzyMatcher.FindClose("phi-4-mimi", Aliases, maxResults: 0));
    }
}
