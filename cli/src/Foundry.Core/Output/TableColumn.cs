// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Output;

/// <summary>
/// Describes a single column for <see cref="IOutputRenderer.RenderTable{T}"/>.
/// </summary>
/// <remarks>
/// Columns carry an explicit string accessor so renderers never need reflection
/// over <typeparamref name="T"/> — keeps the table path AOT- and trim-clean.
/// JSON-mode renderers serialize the accessor result under <see cref="Header"/>
/// as the property name; text-mode renderers use it as the visible cell text.
/// </remarks>
public sealed class TableColumn<T>
{
    /// <summary>Visible column header (text mode) and JSON property name (json mode).</summary>
    public string Header { get; }

    /// <summary>Pure accessor that produces the cell string for one row.</summary>
    public Func<T, string> Accessor { get; }

    /// <summary>
    /// Optional renderer-neutral semantic style for the cell. The text renderer
    /// maps each <see cref="CellStyle"/> to a renderer-specific colour; the
    /// JSON renderer (and any non-styled renderer) ignores it entirely.
    /// Callers describe <em>intent</em>, never raw markup, so the
    /// table abstraction stays mode-agnostic.
    /// </summary>
    public Func<T, CellStyle>? StyleAccessor { get; }

    public TableColumn(string header, Func<T, string> accessor)
        : this(header, accessor, styleAccessor: null)
    {
    }

    public TableColumn(string header, Func<T, string> accessor, Func<T, CellStyle>? styleAccessor)
    {
        ArgumentException.ThrowIfNullOrEmpty(header);
        ArgumentNullException.ThrowIfNull(accessor);
        Header = header;
        Accessor = accessor;
        StyleAccessor = styleAccessor;
    }
}
