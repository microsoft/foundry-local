// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Buffers;

namespace Foundry.Core.Text;

/// <summary>
/// Pure, AOT-safe Levenshtein edit-distance computation.
/// Used by the CLI to suggest near-miss command names.
/// </summary>
public static class LevenshteinDistance
{
    private const int StackBufferLength = 256;

    /// <summary>
    /// Computes the exact Levenshtein distance. O(|a|*|b|) time,
    /// O(min(|a|,|b|)) memory. Comparison is ordinal (case-sensitive).
    /// </summary>
    public static int Compute(string a, string b) =>
        ComputeCore(a, b, int.MaxValue, ignoreCase: false);

    /// <summary>
    /// Returns the exact distance when it is at most <paramref name="maxDistance"/>,
    /// otherwise <paramref name="maxDistance"/> + 1. A narrow diagonal band and
    /// early rejection avoid computing distances that cannot qualify.
    /// </summary>
    public static int Compute(string a, string b, int maxDistance) =>
        ComputeCore(a, b, maxDistance, ignoreCase: false);

    /// <summary>
    /// Exact case-insensitive distance using <see cref="char.ToUpperInvariant(char)"/>.
    /// Case folding is performed once per character, not per matrix cell.
    /// </summary>
    public static int ComputeIgnoreCase(string a, string b) =>
        ComputeCore(a, b, int.MaxValue, ignoreCase: true);

    /// <summary>
    /// Case-insensitive bounded distance. Returns <paramref name="maxDistance"/> + 1
    /// when the distance exceeds the cutoff; otherwise returns the exact distance.
    /// </summary>
    public static int ComputeIgnoreCase(string a, string b, int maxDistance) =>
        ComputeCore(a, b, maxDistance, ignoreCase: true);

    private static int ComputeCore(string a, string b, int maxDistance, bool ignoreCase)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        ArgumentOutOfRangeException.ThrowIfNegative(maxDistance);

        if (Math.Abs(a.Length - b.Length) > maxDistance)
        {
            return maxDistance + 1;
        }

        var left = a.AsSpan();
        var right = b.AsSpan();
        var prefix = 0;
        while (prefix < Math.Min(left.Length, right.Length) &&
            Equal(left[prefix], right[prefix], ignoreCase))
        {
            prefix++;
        }
        left = left[prefix..];
        right = right[prefix..];
        var suffix = 0;
        while (suffix < Math.Min(left.Length, right.Length) &&
            Equal(left[^(suffix + 1)], right[^(suffix + 1)], ignoreCase))
        {
            suffix++;
        }
        left = left[..(left.Length - suffix)];
        right = right[..(right.Length - suffix)];

        if (left.Length < right.Length)
        {
            var temporary = left;
            left = right;
            right = temporary;
        }
        if (right.IsEmpty)
        {
            return left.Length <= maxDistance ? left.Length : maxDistance + 1;
        }
        if (maxDistance == 0)
        {
            return 1;
        }

        var limit = Math.Min(maxDistance, left.Length);
        var exceeded = limit + 1;
        int[]? rentedRow = null;
        char[]? rentedCharacters = null;
        Span<int> row = right.Length < StackBufferLength
            ? stackalloc int[right.Length + 1]
            : (rentedRow = ArrayPool<int>.Shared.Rent(right.Length + 1)).AsSpan(0, right.Length + 1);
        try
        {
            if (ignoreCase)
            {
                Span<char> folded = right.Length <= StackBufferLength
                    ? stackalloc char[right.Length]
                    : (rentedCharacters = ArrayPool<char>.Shared.Rent(right.Length)).AsSpan(0, right.Length);
                for (var j = 0; j < right.Length; j++)
                {
                    folded[j] = char.ToUpperInvariant(right[j]);
                }
                return ComputeBanded(left, folded, row, limit, exceeded, ignoreCase);
            }

            return ComputeBanded(left, right, row, limit, exceeded, ignoreCase);
        }
        finally
        {
            if (rentedRow is not null)
            {
                ArrayPool<int>.Shared.Return(rentedRow);
            }
            if (rentedCharacters is not null)
            {
                ArrayPool<char>.Shared.Return(rentedCharacters);
            }
        }
    }

    private static int ComputeBanded(
        ReadOnlySpan<char> left, ReadOnlySpan<char> right, Span<int> row,
        int limit, int exceeded, bool ignoreCase)
    {
        for (var j = 0; j < row.Length; j++)
        {
            row[j] = Math.Min(j, exceeded);
        }
        for (var i = 1; i <= left.Length; i++)
        {
            var start = Math.Max(1, i - limit);
            var end = (int)Math.Min(right.Length, (long)i + limit);
            var diagonal = row[start - 1];
            row[start - 1] = start == 1 ? i : exceeded;
            var minimum = row[start - 1];
            var character = ignoreCase ? char.ToUpperInvariant(left[i - 1]) : left[i - 1];
            for (var j = start; j <= end; j++)
            {
                var above = row[j];
                row[j] = Math.Min(exceeded, Math.Min(
                    Math.Min(above + 1, row[j - 1] + 1),
                    diagonal + (character == right[j - 1] ? 0 : 1)));
                minimum = Math.Min(minimum, row[j]);
                diagonal = above;
            }
            // The next row can enter this cell; discard its stale value.
            if (end < right.Length)
            {
                row[end + 1] = exceeded;
            }
            if (minimum > limit)
            {
                return exceeded;
            }
        }
        return row[right.Length];
    }

    private static bool Equal(char left, char right, bool ignoreCase) =>
        left == right || (ignoreCase && char.ToUpperInvariant(left) == char.ToUpperInvariant(right));
}
