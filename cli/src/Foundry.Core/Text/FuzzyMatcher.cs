// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Text;

/// <summary>
/// Levenshtein-based fuzzy matcher for free-form CLI inputs (model aliases,
/// variant ids, etc.). Distinct from <c>CommandSuggestion</c>, which is
/// specialised for top-level subcommand names: this returns the full ordered
/// candidate list so callers can drive a confirm prompt (1 hit) or a picker
/// (2+ hits).
/// </summary>
/// <remarks>
/// <para>
/// Pure / AOT-safe: no reflection, and no per-candidate string allocations
/// beyond the result list and the sort buffer (case-insensitive comparison
/// is performed character-by-character, not by lower-casing inputs).
/// Comparison is case-insensitive ordinal.
/// </para>
/// </remarks>
public static class FuzzyMatcher
{
    /// <summary>
    /// Returns up to <paramref name="maxResults"/> candidates from
    /// <paramref name="candidates"/> within Levenshtein distance
    /// <paramref name="maxDistance"/> of <paramref name="input"/>, ordered by
    /// ascending distance and ties broken alphabetically (case-insensitive
    /// ordinal). Ordinal-exact matches (same casing) are excluded — the caller
    /// already had a definitive hit and doesn't need a suggestion. Candidates
    /// that differ only by casing are <em>not</em> excluded, so callers whose
    /// catalog lookup is case-sensitive can still surface a "did you mean …"
    /// hint pointing at the canonically-cased entry.
    /// </summary>
    /// <remarks>
    /// Empty / whitespace input returns an empty list — there is no useful
    /// signal to compute distance against. Null candidates are silently
    /// skipped so the helper composes with loose data sources (hence the
    /// <c>string?</c> element type).
    /// </remarks>
    public static IReadOnlyList<string> FindClose(
        string input,
        IEnumerable<string?> candidates,
        int maxDistance = 3,
        int maxResults = 5)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (string.IsNullOrWhiteSpace(input))
        {
            return Array.Empty<string>();
        }
        if (maxDistance < 0 || maxResults <= 0)
        {
            return Array.Empty<string>();
        }

        var scored = new List<(string Value, int Distance)>();
        foreach (var candidate in candidates)
        {
            if (candidate is null)
            {
                continue;
            }
            // Skip only ordinal-exact matches — case-only differences should
            // still be suggested so users get a pointer at the canonical casing.
            if (string.Equals(candidate, input, StringComparison.Ordinal))
            {
                continue;
            }
            // Cheap length-difference pre-check: any pair whose lengths differ
            // by more than maxDistance can't possibly fit, so skip the full
            // bounded DP. Saves real work on large catalogs where most
            // candidates are far from the input.
            if (Math.Abs(candidate.Length - input.Length) > maxDistance)
            {
                continue;
            }
            var distance = LevenshteinDistance.ComputeIgnoreCase(input, candidate, maxDistance);
            if (distance > maxDistance)
            {
                continue;
            }
            scored.Add((candidate, distance));
        }

        if (scored.Count == 0)
        {
            return Array.Empty<string>();
        }

        scored.Sort(static (a, b) =>
        {
            var byDistance = a.Distance.CompareTo(b.Distance);
            return byDistance != 0
                ? byDistance
                : string.Compare(a.Value, b.Value, StringComparison.OrdinalIgnoreCase);
        });

        var take = Math.Min(maxResults, scored.Count);
        var result = new string[take];
        for (var i = 0; i < take; i++)
        {
            result[i] = scored[i].Value;
        }
        return result;
    }
}
