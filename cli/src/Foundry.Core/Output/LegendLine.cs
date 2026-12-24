// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Output;

/// <summary>
/// Renderer-neutral text fragments for table footer legends. Text renderers can
/// style each segment; JSON renderers ignore legends entirely.
/// </summary>
public sealed class LegendLine
{
    public required IReadOnlyList<LegendSegment> Segments { get; init; }

    public static LegendLine FromSegments(params LegendSegment[] segments) => new()
    {
        Segments = segments,
    };
}

public readonly record struct LegendSegment(string Text, CellStyle Style = CellStyle.Default);