// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Prompts;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Core.Text;
using Spectre.Console;

namespace Foundry.Cli.Commands.Models;

/// <summary>
/// Shared resolver for the <c>&lt;model&gt;</c> argument across <c>info</c>,
/// <c>download</c>, <c>load</c>, and <c>unload</c>. Handles the success path
/// (direct catalog hit) plus the fuzzy-suggestion ladder: 1 close match →
/// confirm prompt; 2+ → picker; JSON or
/// non-interactive → typed error with the candidate list folded into the hint.
/// </summary>
internal static class ModelResolution
{
    /// <summary>Distance threshold for "did you mean?" suggestions.</summary>
    private const int FuzzyMaxDistance = 3;

    /// <summary>Cap suggestions so the picker / hint stays readable.</summary>
    private const int FuzzyMaxResults = 5;

    /// <summary>
    /// Resolves <paramref name="requested"/> to a <see cref="ModelDetail"/>.
    /// On a direct miss, looks up close candidates and either prompts the user
    /// (text mode), or throws <see cref="ModelNotFoundException"/> with the
    /// candidate list in the hint (JSON / non-interactive). Callers should
    /// forward <c>detail.Id</c> (the canonical variant id) to subsequent SDK
    /// calls so behaviour stays deterministic regardless of whether the user
    /// typed an alias, a bare variant name, or a corrected fuzzy match.
    /// </summary>
    public static Task<ModelDetail> ResolveOrSuggestAsync(
        IModelCatalogService catalog,
        IPromptService prompts,
        OutputMode outputMode,
        string requested,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompts);
        return ResolveAsync(catalog, prompts, outputMode, requested, cancellationToken);
    }

    public static Task<ModelDetail> ResolveNonInteractiveAsync(
        IModelCatalogService catalog,
        string requested,
        CancellationToken cancellationToken = default)
        => ResolveAsync(catalog, null, OutputMode.Json, requested, cancellationToken);

    private static async Task<ModelDetail> ResolveAsync(
        IModelCatalogService catalog,
        IPromptService? prompts,
        OutputMode outputMode,
        string requested,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(requested);

        var direct = await catalog.GetAsync(requested, cancellationToken).ConfigureAwait(false);
        if (direct is not null)
        {
            return direct;
        }

        // Miss path — pull the catalog so we can suggest. We only consider the
        // model-level alias list (not variant ids) because most user typos
        // aim at aliases; including every variant id 6× inflates the candidate
        // pool without buying meaningfully better suggestions.
        // We let ListAsync exceptions propagate (network/server/SDK failures)
        // — ErrorClassifier classifies them appropriately. Wrapping them as
        // ModelNotFound would mask the real cause behind a misleading message.
        var all = await catalog.ListAsync(cancellationToken).ConfigureAwait(false);

        var candidates = FuzzyMatcher.FindClose(
            requested,
            all.Select(m => m.Alias),
            maxDistance: FuzzyMaxDistance,
            maxResults: FuzzyMaxResults);

        if (candidates.Count == 0)
        {
            throw new ModelNotFoundException(requested);
        }

        // JSON mode is non-interactive by contract — fold the candidate list
        // into the hint so script authors can recover without a round-trip.
        if (prompts is null || outputMode == OutputMode.Json)
        {
            throw FuzzyHintException(requested, candidates);
        }

        // Text mode: try to prompt. Spectre throws NotSupportedException when
        // stdin/stdout isn't a TTY (CI, piped). Treat the same as JSON mode.
        try
        {
            var chosen = candidates.Count == 1
                ? await ConfirmSingleAsync(prompts, candidates[0], cancellationToken).ConfigureAwait(false)
                : await PickFromManyAsync(prompts, candidates, cancellationToken).ConfigureAwait(false);

            if (chosen is null)
            {
                throw new ModelNotFoundException(requested);
            }

            // Re-resolve through the catalog so we return a real DTO. The
            // candidate came from ListAsync so this is expected to hit; if it
            // races (catalog mutated between calls) the user gets the canonical
            // not-found error rather than a NullReferenceException.
            var resolved = await catalog.GetAsync(chosen, cancellationToken).ConfigureAwait(false);
            if (resolved is null)
            {
                throw new ModelNotFoundException(chosen);
            }
            return resolved;
        }
        catch (NotSupportedException ex)
        {
            throw FuzzyHintException(requested, candidates, ex);
        }
    }

    private static async Task<string?> ConfirmSingleAsync(
        IPromptService prompts,
        string candidate,
        CancellationToken cancellationToken)
    {
        var ok = await prompts.ConfirmAsync(
            $"Did you mean '{candidate}'?",
            cancellationToken).ConfigureAwait(false);
        return ok ? candidate : null;
    }

    /// <summary>
    /// Sentinel "Cancel" entry — picker callers compare reference identity
    /// (or look at <see cref="FuzzyChoice.IsCancel"/>) to detect it instead of
    /// stringly-matching, so a future candidate literally named "Cancel"
    /// can't collide.
    /// </summary>
    private static async Task<string?> PickFromManyAsync(
        IPromptService prompts,
        IReadOnlyList<string> candidates,
        CancellationToken cancellationToken)
    {
        var entries = new List<FuzzyChoice>(candidates.Count + 1);
        foreach (var c in candidates)
        {
            entries.Add(FuzzyChoice.Candidate(c));
        }
        entries.Add(FuzzyChoice.Cancel);

        var chosen = await prompts.SelectAsync(
            "Did you mean one of these?",
            entries,
            cancellationToken).ConfigureAwait(false);
        return chosen.IsCancel ? null : chosen.Value;
    }

    private static ModelNotFoundException FuzzyHintException(
        string requested,
        IReadOnlyList<string> candidates,
        Exception? innerException = null)
    {
        // Cap displayed candidates at 3 — the picker shows up to 5 but a
        // hint line should stay scannable.
        var shown = candidates.Count > 3 ? candidates.Take(3) : candidates;
        var hint = $"Did you mean: {string.Join(", ", shown)}?";
        return new ModelNotFoundException(requested, hint, innerException);
    }

    /// <summary>
    /// Picker entry for the "did you mean?" multi-match prompt. Implements
    /// <see cref="IPickerLabel"/> so candidate rows render with default
    /// (escaped) text and the sentinel "Cancel" row at the bottom is rendered
    /// in muted grey to visually de-emphasise the bail-out option.
    /// </summary>
    internal sealed class FuzzyChoice : IPickerLabel
    {
        private const string MutedHex = "#6B7280";

        public static readonly FuzzyChoice Cancel = new(value: string.Empty, isCancel: true);

        public string Value { get; }
        public bool IsCancel { get; }

        private FuzzyChoice(string value, bool isCancel)
        {
            Value = value;
            IsCancel = isCancel;
        }

        public static FuzzyChoice Candidate(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            return new FuzzyChoice(value, isCancel: false);
        }

        public override string ToString() => IsCancel ? "Cancel" : Value;

        public string ToMarkup() => IsCancel
            ? $"[{MutedHex}]Cancel[/]"
            : Markup.Escape(Value);
    }
}
