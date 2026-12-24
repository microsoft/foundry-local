// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Sdk;

/// <summary>An embedding operation target and its discovered provider descriptor, when known.</summary>
public sealed record EmbeddingModelSelection(ModelDetail Model, string? ExecutionProvider);

/// <summary>Selects existing embedding variants; never overrides a model's runtime configuration.</summary>
public static class EmbeddingModelResolution
{
    /// <summary>
    /// Resolves a model without prompts or lifecycle operations. A provider request selects a
    /// unique matching variant of an alias; any non-alias lookup stays pinned to its resolved ID.
    /// Provider comparisons are ordinal case-insensitive; the returned descriptor retains its
    /// catalog spelling. Missing metadata, incompatible requests, and ambiguous matches fail.
    /// </summary>
    public static async Task<EmbeddingModelSelection> ResolveAsync(
        IModelCatalogService catalog,
        string requested,
        string? executionProvider = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (string.IsNullOrWhiteSpace(requested) ||
            (executionProvider is not null && string.IsNullOrWhiteSpace(executionProvider)))
        {
            throw new FoundryException(ErrorCode.InvalidArgument,
                "An embedding model and a non-blank execution-provider descriptor are required.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var model = await catalog.GetAsync(requested, cancellationToken).ConfigureAwait(false)
            ?? throw new ModelNotFoundException(requested);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureEmbedding(model);
        var rows = await catalog.ListVariantsAsync(false, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (executionProvider is null)
        {
            var selectedRows = rows.Where(row =>
                Same(row.Alias, model.Alias) && Same(row.Source, model.Source) &&
                row.Type == ModelType.Embedding && Same(row.VariantId, model.Id)).ToArray();
            return new EmbeddingModelSelection(model, selectedRows.Length == 1
                ? selectedRows[0].ExecutionProvider
                : null);
        }

        // An exact ID takes precedence even if another catalog name looks like that ID.
        var isAlias = Same(requested, model.Alias) && !rows.Any(row => Same(row.VariantId, requested));
        var matches = rows.Where(row =>
            Same(row.Alias, model.Alias) && Same(row.Source, model.Source) &&
            row.Type == ModelType.Embedding && Same(row.ExecutionProvider, executionProvider) &&
            (isAlias || Same(row.VariantId, model.Id))).ToArray();
        if (matches.Length == 0)
        {
            throw new FoundryException(ErrorCode.InvalidArgument,
                $"Execution provider '{executionProvider}' is unavailable or incompatible with '{requested}'.",
                "Use 'foundry model list --type embedding --variants' to discover descriptors. " +
                "Explicit variant IDs cannot select a sibling variant.");
        }
        if (matches.Length != 1)
        {
            throw new FoundryException(ErrorCode.InvalidArgument,
                $"Execution provider '{executionProvider}' is ambiguous for '{requested}'.",
                $"Use an exact variant ID: {string.Join(", ", matches.Select(row => row.VariantId))}.");
        }

        var match = matches[0];
        // Fail closed if the catalog resolved an explicit ID to a different sibling.
        if (!isAlias && rows.Any(row => Same(row.VariantId, requested) && !Same(row.VariantId, model.Id)))
        {
            throw new FoundryException(ErrorCode.InvalidArgument,
                $"Model lookup '{requested}' did not resolve to its exact variant ID.");
        }
        var selected = await catalog.GetAsync(match.VariantId, cancellationToken).ConfigureAwait(false)
            ?? throw new ModelNotFoundException(match.VariantId);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureEmbedding(selected);
        if (!Same(selected.Id, match.VariantId) ||
            !Same(selected.Alias, model.Alias) || !Same(selected.Source, model.Source))
        {
            throw new FoundryException(ErrorCode.InvalidArgument,
                $"The selected embedding variant '{match.VariantId}' no longer matches the catalog.");
        }
        return new EmbeddingModelSelection(selected, match.ExecutionProvider);
    }

    private static bool Same(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static void EnsureEmbedding(ModelDetail model)
    {
        if (model.Type != ModelType.Embedding)
        {
            throw new FoundryException(ErrorCode.InvalidArgument,
                $"'{model.Id}' is not an embedding model.",
                "Use 'foundry model list --type embedding' to find embedding models.");
        }
    }
}
