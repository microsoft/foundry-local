// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk.Dtos;

/// <summary>Result of a single audio transcription request or streamed segment.</summary>
public sealed class TranscriptionResult
{
    public required string Text { get; init; }
    public string? Language { get; init; }
    public double? DurationSeconds { get; init; }
}
