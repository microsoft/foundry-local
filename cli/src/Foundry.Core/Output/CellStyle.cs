// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Output;

/// <summary>
/// Renderer-neutral semantic styling for table cells. The text renderer maps
/// each value to a renderer-specific colour; JSON and other non-styled
/// renderers ignore the style entirely.
/// </summary>
/// <remarks>
/// This enum exists so command-handler code (in Foundry.Cli or future
/// alternative front-ends) doesn't have to embed Spectre.Console markup
/// directly in <see cref="TableColumn{T}"/>. Callers describe <em>intent</em>
/// (success / warning / muted / accent), and each renderer chooses how (or
/// whether) to express it.
/// </remarks>
public enum CellStyle
{
    /// <summary>Default-foreground text — no styling applied.</summary>
    Default = 0,

    /// <summary>Positive / "yes" semantics — green in text mode.</summary>
    Success,

    /// <summary>Caution semantics — amber in text mode.</summary>
    Warning,

    /// <summary>Negative / "no" semantics — red in text mode.</summary>
    Danger,

    /// <summary>Secondary / dim text — grey in text mode.</summary>
    Muted,

    /// <summary>Informational accent — blue in text mode.</summary>
    Info,

    /// <summary>Highlight accent — magenta in text mode.</summary>
    Accent,

    /// <summary>Secondary accent — cyan in text mode.</summary>
    Highlight,
}
