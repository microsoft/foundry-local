// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Output;

/// <summary>
/// Reports incremental progress to the active <see cref="IOutputRenderer"/>.
/// Implementations are renderer-specific: <c>TextRenderer</c> drives a Spectre
/// progress bar; <c>JsonRenderer</c> drops updates on the floor (json mode never
/// emits intermediate progress — only the final result envelope).
/// </summary>
/// <remarks>
/// All values are advisory. <see cref="Report"/> is safe to call from any thread,
/// but renderers may coalesce or throttle updates.
/// </remarks>
public interface IProgressReporter
{
    /// <summary>
    /// Reports current progress as a percentage in [0, 100] with an optional
    /// status string (rendered alongside the bar in text mode).
    /// </summary>
    void Report(double percent, string? status = null);
}
