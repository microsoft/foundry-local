// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk.Dtos;

/// <summary>
/// One streamed chunk of an assistant response. <see cref="ContentDelta"/> is
/// the incremental text since the previous chunk; the terminal chunk also
/// carries <see cref="FinishReason"/>.
/// </summary>
/// <remarks>
/// <see cref="ContentDelta"/> uses a backing field with a null-coalescing
/// getter so that a JSON payload without the property (or one explicitly
/// setting it to <c>null</c>) still surfaces an empty string. Source-gen
/// JSON deserialization under Native AOT does not always invoke property
/// initializers, so the previous <c>= string.Empty</c> default could leave
/// the property null after deserializing the daemon's terminal <c>{}</c>
/// response — every consumer then NRE'd on
/// <c>chunk.ContentDelta.Length</c>.
/// </remarks>
public sealed class ChatResponse
{
    private string? _contentDelta;

    public string ContentDelta
    {
        get => _contentDelta ?? string.Empty;
        init => _contentDelta = value;
    }

    public string? FinishReason { get; init; }
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }

    /// <summary>
    /// Identifies the single terminal frame. Terminal metadata and the
    /// optional aggregate-text fallback are carried only on this frame.
    /// </summary>
    public bool IsTerminal { get; init; }
}
