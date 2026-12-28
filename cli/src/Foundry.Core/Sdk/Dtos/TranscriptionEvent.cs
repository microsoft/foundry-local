// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk.Dtos;

/// <summary>
/// One streamed transcription update emitted by the SDK's streaming file
/// transcription API or a live transcription session.
/// </summary>
/// <remarks>
/// <para>
/// Live sessions emit a mixture of interim updates (<see cref="IsFinal"/>
/// is <see langword="false"/>, with the running interim transcript in
/// <see cref="Text"/>) and final segments (<see cref="IsFinal"/> true);
/// the streaming file API typically only emits final fragments.
/// </para>
/// <para>
/// <see cref="OffsetSeconds"/> and <see cref="DurationSeconds"/> are
/// optional — most SDK paths populate them on final segments only.
/// </para>
/// </remarks>
public sealed class TranscriptionEvent
{
    /// <summary>The transcript text for this event.</summary>
    public required string Text { get; init; }

    /// <summary>
    /// <see langword="true"/> when this event is a finalized segment;
    /// <see langword="false"/> for interim updates that may be replaced
    /// by a subsequent event.
    /// </summary>
    public bool IsFinal { get; init; }

    /// <summary>
    /// Stable identity assigned at the SDK boundary for this segment. When
    /// present, repeated final callbacks for this segment are ignored by
    /// consumers without relying on its text.
    /// </summary>
    public string? SegmentId { get; init; }

    /// <summary>
    /// Monotonic source order assigned at the SDK boundary. It preserves
    /// distinct spoken segments even when their text is identical.
    /// </summary>
    public long? Sequence { get; init; }

    /// <summary>
    /// Indicates the terminal <c>SpeechResultItem</c> aggregate. Its text is
    /// authoritative for the utterance and replaces accumulated segments.
    /// </summary>
    public bool IsAggregate { get; init; }

    /// <summary>Detected language code (e.g. <c>"en"</c>) when reported by the SDK.</summary>
    public string? Language { get; init; }

    /// <summary>Start offset of this segment within the source audio, in seconds.</summary>
    public double? OffsetSeconds { get; init; }

    /// <summary>Duration of this segment, in seconds.</summary>
    public double? DurationSeconds { get; init; }
}
