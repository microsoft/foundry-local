// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk.Dtos;

/// <summary>
/// Optional knobs applied to a single
/// <see cref="IChatSession.StreamCompletionAsync"/> call. Both fields are
/// nullable so a CLI command can opt into one without forcing a value for
/// the other.
/// </summary>
/// <remarks>
/// Forwarded to the daemon over IPC and applied as per-request
/// <c>RequestOptions</c>, so concurrent completions never share mutable
/// sampling settings.
/// </remarks>
public sealed class ChatCompletionOptions
{
    /// <summary>
    /// Maximum number of tokens to generate. <c>null</c> defers to the
    /// model's own default.
    /// </summary>
    public int? MaxTokens { get; init; }

    /// <summary>
    /// Sampling temperature in <c>[0.0, 1.0]</c>. <c>null</c> defers to
    /// the model's own default. The CLI validates the range up-front.
    /// </summary>
    public double? Temperature { get; init; }
}
