// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Text;

namespace Foundry.Core.Tests.Text;

public class LevenshteinDistanceTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("", "", 0, 0)]
    [InlineData("", "Model", 5, 5)]
    [InlineData("kitten", "sitting", 3, 3)]
    [InlineData("MODEL", "model", 5, 0)]
    [InlineData("mdoel", "model", 2, 2)]
    [InlineData("a", "AAAA", 4, 3)]
    [InlineData("\u00e9", "\u00c9", 1, 0)]
    [InlineData("\u00e9", "e", 1, 1)]
    public void ComputeVariants_PreserveDistanceAndSymmetry(
        string a,
        string b,
        int caseSensitive,
        int ignoreCase)
    {
        Assert.Equal(caseSensitive, LevenshteinDistance.Compute(a, b));
        Assert.Equal(caseSensitive, LevenshteinDistance.Compute(b, a));
        Assert.Equal(ignoreCase, LevenshteinDistance.ComputeIgnoreCase(a, b));
        Assert.Equal(ignoreCase, LevenshteinDistance.ComputeIgnoreCase(b, a));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ComputeIgnoreCase_NullArguments_ThrowsWithParameterName()
    {
        Assert.Equal("a", Assert.Throws<ArgumentNullException>(() =>
            LevenshteinDistance.ComputeIgnoreCase(null!, "x")).ParamName);
        Assert.Equal("b", Assert.Throws<ArgumentNullException>(() =>
            LevenshteinDistance.ComputeIgnoreCase("x", null!)).ParamName);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(false)]
    [InlineData(true)]
    public void BoundedDistance_MatchesReferenceForExhaustiveShortInputs(bool ignoreCase)
    {
        var inputs = new List<string> { "" };
        var alphabet = new[] { 'a', 'A', 'b', '\u00e9' };
        var level = new List<string> { "" };
        for (var length = 1; length <= 3; length++)
        {
            level = level.SelectMany(prefix => alphabet.Select(c => prefix + c)).ToList();
            inputs.AddRange(level);
        }
        foreach (var a in inputs)
        {
            foreach (var b in inputs)
            {
                AssertMatchesReference(a, b, ignoreCase);
            }
        }
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(false)]
    [InlineData(true)]
    public void BoundedDistance_MatchesReferenceForLongAndUnicodeInputs(bool ignoreCase)
    {
        var random = new Random(42);
        var alphabet = new[] { 'a', 'A', 'b', '\u00e9', '\u00c9', '\u0131', 'I', '\ud83d', '\ude80' };
        foreach (var length in new[] { 1, 63, 254, 255, 256, 257, 400 })
        {
            var a = new string(Enumerable.Range(0, length)
                .Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
            var unrelated = new string(Enumerable.Range(0, length + 2)
                .Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
            AssertMatchesReference(a, unrelated, ignoreCase);
            AssertMatchesReference(a, "x" + (a.Length > 1 ? a[1..^1] : string.Empty) + "y", ignoreCase);
            AssertMatchesReference(a, "x" + a + "y", ignoreCase);
            AssertMatchesReference(a, a.ToUpperInvariant(), ignoreCase);
            AssertMatchesReference("prefix" + a + "suffix", "prefix" + unrelated + "suffix", ignoreCase);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BoundedDistance_ValidatesArguments()
    {
        Assert.Throws<ArgumentNullException>(() => LevenshteinDistance.Compute(null!, "x", 3));
        Assert.Throws<ArgumentNullException>(() => LevenshteinDistance.Compute("x", null!, 3));
        Assert.Throws<ArgumentNullException>(() => LevenshteinDistance.ComputeIgnoreCase(null!, "x", 3));
        Assert.Throws<ArgumentNullException>(() => LevenshteinDistance.ComputeIgnoreCase("x", null!, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => LevenshteinDistance.Compute("a", "b", -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => LevenshteinDistance.ComputeIgnoreCase("a", "b", -1));
    }

    private static void AssertMatchesReference(string a, string b, bool ignoreCase)
    {
        var expected = ReferenceDistance(a, b, ignoreCase);
        Assert.Equal(expected, ignoreCase
            ? LevenshteinDistance.ComputeIgnoreCase(a, b)
            : LevenshteinDistance.Compute(a, b));
        foreach (var cutoff in new[] { 0, 1, 2, 3, expected, Math.Max(a.Length, b.Length), int.MaxValue })
        {
            var bounded = ignoreCase
                ? LevenshteinDistance.ComputeIgnoreCase(a, b, cutoff)
                : LevenshteinDistance.Compute(a, b, cutoff);
            Assert.Equal(expected <= cutoff ? expected : cutoff + 1, bounded);
        }
    }

    internal static int ReferenceDistance(string a, string b, bool ignoreCase)
    {
        var matrix = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++)
        {
            matrix[i, 0] = i;
        }
        for (var j = 0; j <= b.Length; j++)
        {
            matrix[0, j] = j;
        }
        for (var i = 1; i <= a.Length; i++)
        {
            for (var j = 1; j <= b.Length; j++)
            {
                var left = ignoreCase ? char.ToUpperInvariant(a[i - 1]) : a[i - 1];
                var right = ignoreCase ? char.ToUpperInvariant(b[j - 1]) : b[j - 1];
                matrix[i, j] = Math.Min(
                    Math.Min(matrix[i - 1, j] + 1, matrix[i, j - 1] + 1),
                    matrix[i - 1, j - 1] + (left == right ? 0 : 1));
            }
        }
        return matrix[a.Length, b.Length];
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_IdenticalStrings_ReturnsZero()
    {
        Assert.Equal(0, LevenshteinDistance.Compute("model", "model"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_BothEmpty_ReturnsZero()
    {
        Assert.Equal(0, LevenshteinDistance.Compute("", ""));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_OneEmpty_ReturnsLengthOfOther()
    {
        Assert.Equal(5, LevenshteinDistance.Compute("", "model"));
        Assert.Equal(5, LevenshteinDistance.Compute("model", ""));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_SingleInsertion_ReturnsOne()
    {
        Assert.Equal(1, LevenshteinDistance.Compute("model", "models"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_SingleDeletion_ReturnsOne()
    {
        Assert.Equal(1, LevenshteinDistance.Compute("models", "model"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_SingleSubstitution_ReturnsOne()
    {
        Assert.Equal(1, LevenshteinDistance.Compute("model", "modal"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_TransposedAdjacentLetters_ReturnsTwo()
    {
        // "mdoel" vs "model" — two single-char substitutions under classic Levenshtein.
        Assert.Equal(2, LevenshteinDistance.Compute("mdoel", "model"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_IsCaseSensitive()
    {
        Assert.Equal(1, LevenshteinDistance.Compute("model", "Model"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ComputeIgnoreCase_TreatsCaseAsEqual()
    {
        Assert.Equal(0, LevenshteinDistance.ComputeIgnoreCase("MODEL", "model"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Compute_NullArguments_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => LevenshteinDistance.Compute(null!, "x"));
        Assert.Throws<ArgumentNullException>(() => LevenshteinDistance.Compute("x", null!));
    }
}
