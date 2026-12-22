// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Errors;

/// <summary>
/// Thrown when the host does not have enough memory to load a model.
/// Maps from <see cref="OutOfMemoryException"/>. Exit code 1.
/// </summary>
public sealed class InsufficientMemoryException : FoundryException
{
    public InsufficientMemoryException(string? hint = null, Exception? innerException = null)
        : base(
            ErrorCode.OutOfMemory,
            "Insufficient memory to load model.",
            hint ?? "Unload other models or choose a smaller model from 'foundry model list --variants'.",
            innerException)
    {
    }
}
