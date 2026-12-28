// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Chat;

/// <summary>
/// Approximates token counts for chat messages without loading a tokenizer.
/// Uses the well-known "characters / 4" heuristic that the upstream
/// Foundry-Local CLI also uses for budget displays — accurate enough for a
/// progress bar / context-window warning, never used for billing or hard
/// truncation.
/// </summary>
public static class TokenEstimator
{
    /// <summary>Average characters per token under the GPT-style BPE family.</summary>
    private const double CharsPerToken = 4.0;

    /// <summary>Estimates the token count for a single string.</summary>
    public static int Estimate(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        // Round up — a 3-character message still counts as one token.
        return (int)Math.Ceiling(text.Length / CharsPerToken);
    }

    /// <summary>Sums <see cref="Estimate(string?)"/> over every supplied string.</summary>
    public static int Estimate(IEnumerable<string?> texts)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var total = 0;
        foreach (var text in texts)
        {
            total += Estimate(text);
        }

        return total;
    }
}
