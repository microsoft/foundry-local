// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization.Metadata;
using Foundry.Core.Errors;

namespace Foundry.Core.Output;

/// <summary>
/// Mode-agnostic output sink for every CLI command. One implementation backs
/// <c>--output text</c> (Spectre.Console pretty rendering) and another backs
/// <c>--output json</c> (machine-readable envelopes).
///
/// Commands depend only on this interface; mode selection happens once at
/// composition time in <c>Program</c> and is invisible to the handlers.
/// </summary>
/// <remarks>
/// <para>
/// Status methods (<see cref="RenderSuccess"/>, <see cref="RenderError"/>,
/// <see cref="RenderWarning"/>, <see cref="RenderInfo"/>) follow the standard status-line palette: glyph carries the colour;
/// the bold label and message body stay default-foreground in text mode; json
/// mode produces <c>{ "success": true }</c> / structured error envelopes / a
/// warning envelope respectively.
/// </para>
/// <para>
/// The generic methods (<see cref="RenderTable{T}"/>, <see cref="RenderJson{T}"/>)
/// take explicit accessor / metadata parameters so neither path needs reflection
/// over <typeparamref name="T"/> — the renderers stay clean under
/// <c>EnableTrimAnalyzer</c> / <c>EnableAotAnalyzer</c>.
/// </para>
/// </remarks>
public interface IOutputRenderer
{
    /// <summary>
    /// Renders a success status. Text mode: green <c>●</c> glyph + bold
    /// <c>success:</c> label + message. JSON mode: <c>{"success":true,"message":"..."}</c>.
    /// </summary>
    void RenderSuccess(string message);

    /// <summary>
    /// Renders a classified <see cref="FoundryException"/>. Text mode: red <c>●</c>
    /// glyph + bold <c>error:</c> label + message + optional <c>Hint:</c> line.
    /// JSON mode: the canonical <c>{"error":{...}}</c> envelope.
    /// </summary>
    /// <remarks>
    /// <see cref="ErrorCode.Cancelled"/> renders nothing in either mode.
    /// </remarks>
    void RenderError(FoundryException exception);

    /// <summary>
    /// Renders a warning. Text mode: amber <c>▲</c> glyph + bold <c>warning:</c>
    /// label + message. JSON mode: <c>{"success":true,"warning":"..."}</c>.
    /// </summary>
    void RenderWarning(string message);

    /// <summary>
    /// Renders an informational status line. Text mode: blue <c>■</c> glyph +
    /// bold <c>note:</c> label + message. JSON mode:
    /// <c>{"success":true,"info":"..."}</c>.
    /// </summary>
    void RenderInfo(string message);

    /// <summary>
    /// Renders human-facing explanatory text after a table. Text mode may use
    /// styling; JSON mode emits nothing so machine-readable commands keep a
    /// single typed response envelope.
    /// </summary>
    void RenderLegend(IReadOnlyList<LegendLine> lines);

    /// <summary>
    /// Renders a stylised action banner used by long-running model commands
    /// (<c>download</c>, <c>load</c>, …). Text mode: blue <c>■</c> glyph + bold
    /// <c>"&lt;action&gt; model"</c> label + dim parenthesised <c>"(label[, suffix])"</c>.
    /// JSON mode is a no-op — only the final success / error envelope is emitted.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="RenderInfo"/> on purpose: action banners introduce
    /// a discrete operation about to start (no <c>note:</c> prefix), while
    /// <see cref="RenderInfo"/> is for incidental status messages.
    /// </remarks>
    /// <param name="action">Verb in title case (e.g. <c>"Loading"</c>, <c>"Downloading"</c>).</param>
    /// <param name="label">The artefact identifier (typically a model variant id).</param>
    /// <param name="suffix">Optional secondary detail rendered inside the parens (e.g. <c>"1.2 GB"</c>).</param>
    void RenderActionHeader(string action, string label, string? suffix = null);

    /// <summary>
    /// Renders a tabular result. <paramref name="columns"/> supplies header text
    /// and a pure string accessor per column — no reflection over
    /// <typeparamref name="T"/> is performed.
    /// </summary>
    /// <remarks>
    /// JSON mode emits <c>{"items":[{header:value,...},...]}</c> using the same
    /// string accessors. Commands that need richer JSON typing should bypass
    /// this method and call <see cref="RenderJson{T}"/> with a strongly-typed DTO.
    /// </remarks>
    void RenderTable<T>(IEnumerable<T> rows, IReadOnlyList<TableColumn<T>> columns);

    /// <summary>
    /// Renders an arbitrary value as JSON. Caller supplies a source-generated
    /// <see cref="JsonTypeInfo{T}"/> so serialization stays AOT-clean.
    /// Text mode falls back to the JSON serialization too — this method is
    /// intended for commands whose primary output is structured data and which
    /// already produce JSON regardless of mode.
    /// </summary>
    void RenderJson<T>(T value, JsonTypeInfo<T> typeInfo);

    /// <summary>
    /// Runs a long-running operation while reporting progress. Text mode shows a
    /// Spectre progress bar; JSON mode runs the work silently and emits no
    /// intermediate updates (the caller is expected to render a final envelope).
    /// </summary>
    /// <param name="description">Stable label shown alongside the bar (e.g. "Downloading phi-4-mini").</param>
    /// <param name="work">Work delegate that drives the supplied <see cref="IProgressReporter"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task RenderProgressAsync(
        string description,
        Func<IProgressReporter, CancellationToken, Task> work,
        CancellationToken cancellationToken = default);
}
