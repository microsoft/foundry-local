// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Errors;

/// <summary>
/// Thrown when a model alias does not match any entry in the catalog.
/// Exit code 3.
/// </summary>
public sealed class ModelNotFoundException : FoundryException
{
    /// <summary>The alias the user tried to resolve.</summary>
    public string Alias { get; }

    public ModelNotFoundException(string alias, string? hint = null, Exception? innerException = null)
        : base(
            ErrorCode.ModelNotFound,
            $"No model matching '{alias}' was found in the catalog.",
            hint ?? "Run 'foundry model list' to see available models.",
            innerException)
    {
        ArgumentNullException.ThrowIfNull(alias);
        Alias = alias;
    }
}
