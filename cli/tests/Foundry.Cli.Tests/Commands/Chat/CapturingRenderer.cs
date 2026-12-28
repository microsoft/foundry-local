// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization.Metadata;
using Foundry.Core.Errors;
using Foundry.Core.Output;

namespace Foundry.Cli.Tests.Commands.Chat;

/// <summary>
/// Captures every <see cref="IOutputRenderer"/> call so chat / slash
/// command tests can assert exactly what the user would have seen without
/// involving Spectre.Console at all.
/// </summary>
internal sealed class CapturingRenderer : IOutputRenderer
{
    public List<string> Successes { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> Infos { get; } = new();
    public List<FoundryException> Errors { get; } = new();
    public List<(string Action, string Label, string? Suffix)> ActionHeaders { get; } = new();
    public List<IReadOnlyList<LegendLine>> Legends { get; } = new();
    public List<int> TableRowCounts { get; } = new();

    /// <summary>
    /// Materialised rows from every <see cref="RenderTable"/> call, with column
    /// values keyed by header. Tests assert against this rather than parsing
    /// Spectre output.
    /// </summary>
    public List<List<IReadOnlyDictionary<string, string>>> Tables { get; } = new();

    public void RenderSuccess(string message) => Successes.Add(message);
    public void RenderError(FoundryException exception) => Errors.Add(exception);
    public void RenderWarning(string message) => Warnings.Add(message);
    public void RenderInfo(string message) => Infos.Add(message);
    public void RenderLegend(IReadOnlyList<LegendLine> lines) => Legends.Add(lines);
    public void RenderActionHeader(string action, string label, string? suffix = null) =>
        ActionHeaders.Add((action, label, suffix));

    public void RenderTable<T>(IEnumerable<T> rows, IReadOnlyList<TableColumn<T>> columns)
    {
        var materialised = new List<IReadOnlyDictionary<string, string>>();
        foreach (var row in rows)
        {
            var cells = new Dictionary<string, string>(columns.Count);
            foreach (var col in columns)
            {
                cells[col.Header] = col.Accessor(row);
            }
            materialised.Add(cells);
        }
        Tables.Add(materialised);
        TableRowCounts.Add(materialised.Count);
    }

    public void RenderJson<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        // Not exercised by chat tests.
    }

    public Task RenderProgressAsync(
        string description,
        Func<IProgressReporter, CancellationToken, Task> work,
        CancellationToken cancellationToken = default) =>
        work(new NullProgress(), cancellationToken);

    private sealed class NullProgress : IProgressReporter
    {
        public void Report(double percent, string? status = null) { }
    }
}
