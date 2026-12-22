// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Text;

namespace Foundry.Cli.Cli;

/// <summary>
/// "Did you mean?" suggestion engine for unknown top-level commands.
/// Pure / AOT-safe — uses <see cref="LevenshteinDistance"/> with a small bounded threshold.
/// </summary>
public static class CommandSuggestion
{
    /// <summary>
    /// Returns the candidate closest to <paramref name="input"/>, or <c>null</c> if no
    /// candidate is within the suggestion threshold.
    /// </summary>
    /// <remarks>
    /// Threshold is <c>max(2, ceil(40% * input.Length))</c> — gives short tokens room
    /// for one or two typos and scales gently for longer commands while still rejecting
    /// wildly-different inputs.
    /// </remarks>
    public static string? FindClosest(string input, IEnumerable<string> candidates)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(candidates);

        if (input.Length == 0)
        {
            return null;
        }

        var threshold = Math.Max(2, (int)Math.Ceiling(input.Length * 0.4));

        string? best = null;
        var bestDistance = int.MaxValue;

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrEmpty(candidate))
            {
                continue;
            }

            var distance = LevenshteinDistance.ComputeIgnoreCase(input, candidate, threshold);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate;
            }
        }

        return bestDistance <= threshold ? best : null;
    }
}
