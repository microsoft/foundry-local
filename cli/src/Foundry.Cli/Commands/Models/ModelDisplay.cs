// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Models;

/// <summary>
/// Column factories and palette helpers for <c>model list</c> (and friends).
/// Centralised here so the colour conventions live in exactly one place — the
/// command handler stays as glue.
/// </summary>
/// <remarks>
/// <para>
/// Most text columns (Model Name, Size, License, …) render without colour.
/// Model-list classification columns (Type, Device, Execution Provider) may
/// use semantic colour to make repeated categories easier to scan, while
/// boolean columns (Tools, Cached) pair colour with distinct status glyphs.
/// </para>
/// <para>
/// The status glyph convention shared across the CLI is: ● in
/// <see cref="CellStyle.Success"/> green for "yes", ○ in
/// <see cref="CellStyle.Danger"/> red for "no", and a muted middle dot for
/// "unknown". The glyphs are distinct shapes (filled vs hollow) so the
/// yes/no signal still reads correctly when colour is disabled (NO_COLOR or
/// non-TTY sinks). JSON output is unaffected — only the text renderer
/// applies styling.
/// </para>
/// </remarks>
internal static class ModelDisplay
{
    /// <summary>Filled circle glyph for "yes" / true.</summary>
    internal const string YesGlyph = "●";

    /// <summary>Hollow circle glyph for "no" / false. Visually distinct from
    /// <see cref="YesGlyph"/> even when colour is disabled (FOUNDRYLOCAL_NO_COLOR
    /// or non-TTY sinks) so the boolean signal stays accessible.</summary>
    internal const string NoGlyph = "○";

    /// <summary>Muted "unknown / not applicable" marker.</summary>
    internal const string UnknownGlyph = "·";

    public static IReadOnlyList<LegendLine> ModelListLegend { get; } = new[]
    {
        LegendLine.FromSegments(
            Muted("Type: "),
            new LegendSegment("Chat", TypeStyle(ModelType.Chat)), Muted(" / "),
            new LegendSegment("Multimodal", TypeStyle(ModelType.Multimodal)), Muted(" / "),
            new LegendSegment("Speech", TypeStyle(ModelType.Speech)), Muted(" / "),
            new LegendSegment("Embedding", TypeStyle(ModelType.Embedding)), Muted(" / "),
            new LegendSegment("Ranking", TypeStyle(ModelType.Ranking)), Muted(" / "),
            new LegendSegment("Decision", TypeStyle(ModelType.Decision)),
            Muted(" = model task.")),
        LegendLine.FromSegments(
            Muted("Device: "),
            new LegendSegment("NPU", DeviceStyle(DeviceKind.Npu)), Muted(" / "),
            new LegendSegment("GPU", DeviceStyle(DeviceKind.Gpu)), Muted(" / "),
            new LegendSegment("CPU", DeviceStyle(DeviceKind.Cpu)),
            Muted(" = default hardware target selected for this machine.")),
        LegendLine.FromSegments(
            Muted("Tools: supports tool calling; the model can request API calls or app actions instead of only returning text.")),
        LegendLine.FromSegments(
            Muted("Cached: model files are already downloaded on this machine.")),
        LegendLine.FromSegments(
            Muted("Use --variants for every hardware-specific variant, provider, size, and cache state.")),
    };

    public static IReadOnlyList<LegendLine> VariantListLegend { get; } = new[]
    {
        LegendLine.FromSegments(
            Muted("Device: "),
            new LegendSegment("NPU", DeviceStyle(DeviceKind.Npu)), Muted(" / "),
            new LegendSegment("GPU", DeviceStyle(DeviceKind.Gpu)), Muted(" / "),
            new LegendSegment("CPU", DeviceStyle(DeviceKind.Cpu)),
            Muted(" = exact hardware target for this variant.")),
        LegendLine.FromSegments(
            Muted("Execution Provider: runtime backend used by this variant.")),
        LegendLine.FromSegments(
            Muted("Cached: this specific variant is downloaded on this machine.")),
    };

    /// <summary>Default columns for <c>model list</c>.</summary>
    /// <remarks>
    /// Model list columns excluding <c>Est. RAM / Mem% / Fit</c> — those depend on
    /// system-memory probing that lands with the diagnostics phase.
    /// </remarks>
    public static IReadOnlyList<TableColumn<ModelListItem>> DefaultColumns { get; } = new[]
    {
        new TableColumn<ModelListItem>("Model Name", m => m.Alias),
        new TableColumn<ModelListItem>("Source", m => m.Source),
        new TableColumn<ModelListItem>("Type", m => FormatType(m.Type), m => TypeStyle(m.Type)),
        new TableColumn<ModelListItem>("Size", m => FormatSize(m.FileSizeMb)),
        new TableColumn<ModelListItem>("Device", m => FormatDevice(m.Device), m => DeviceStyle(m.Device)),
        new TableColumn<ModelListItem>("Tools", m => StatusGlyphFor(m.SupportsToolCalling), m => StatusStyleFor(m.SupportsToolCalling)),
        new TableColumn<ModelListItem>("Cached", m => StatusGlyphFor(m.Cached), m => StatusStyleFor(m.Cached)),
    };

    private static LegendSegment Muted(string text) => new(text, CellStyle.Muted);

    /// <summary>
    /// Wrapper used for the text-mode variant table: <see cref="IsFirstInGroup"/>
    /// is true for the first variant of each model family. Model-level columns
    /// (Model Name, Type, License) blank themselves on subsequent rows so the
    /// alias doesn't repeat down the table.
    /// </summary>
    public sealed class VariantDisplayRow
    {
        public ModelVariantRow Row { get; }
        public bool IsFirstInGroup { get; }

        public VariantDisplayRow(ModelVariantRow row, bool isFirstInGroup)
        {
            ArgumentNullException.ThrowIfNull(row);
            Row = row;
            IsFirstInGroup = isFirstInGroup;
        }
    }

    /// <summary>
    /// Marks the first row of each <em>consecutive</em> alias-and-source run in
    /// <paramref name="rows"/> so the text renderer can blank out repeated
    /// model-level cells. Assumes the input is already grouped by alias within
    /// each status band by <see cref="ModelCommandTree.SortVariantsByStatus"/>. JSON
    /// output bypasses this — machine consumers expect rectangular data.
    /// </summary>
    public static IReadOnlyList<VariantDisplayRow> GroupForDisplay(IReadOnlyList<ModelVariantRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var result = new List<VariantDisplayRow>(rows.Count);
        string? previousAlias = null;
        string? previousSource = null;
        foreach (var row in rows)
        {
            var first = !string.Equals(row.Alias, previousAlias, StringComparison.Ordinal)
                || !string.Equals(row.Source, previousSource, StringComparison.Ordinal);
            result.Add(new VariantDisplayRow(row, first));
            previousAlias = row.Alias;
            previousSource = row.Source;
        }
        return result;
    }

    /// <summary>Default text-mode columns for <c>model list --variants</c> with model-level deduping.</summary>
    public static IReadOnlyList<TableColumn<VariantDisplayRow>> DefaultGroupedVariantColumns { get; } = new[]
    {
        new TableColumn<VariantDisplayRow>("Model Name", v => v.IsFirstInGroup ? v.Row.Alias : string.Empty),
        new TableColumn<VariantDisplayRow>("Source", v => v.IsFirstInGroup ? v.Row.Source : string.Empty),
        new TableColumn<VariantDisplayRow>("Variant", v => v.Row.VariantName),
        new TableColumn<VariantDisplayRow>("Type", v => v.IsFirstInGroup ? FormatType(v.Row.Type) : string.Empty, v => v.IsFirstInGroup ? TypeStyle(v.Row.Type) : CellStyle.Default),
        new TableColumn<VariantDisplayRow>("Device", v => FormatDevice(v.Row.Device), v => DeviceStyle(v.Row.Device)),
        new TableColumn<VariantDisplayRow>("Execution Provider", v => v.Row.ExecutionProvider ?? "—", v => ExecutionProviderStyle(v.Row.ExecutionProvider)),
        new TableColumn<VariantDisplayRow>("Size", v => FormatSize(v.Row.FileSizeMb)),
        new TableColumn<VariantDisplayRow>("Cached", v => StatusGlyphFor(v.Row.Cached), v => StatusStyleFor(v.Row.Cached)),
    };

    /// <summary>Verbose-mode grouped columns. License is model-level → deduped; Variant ID stays per-row.</summary>
    public static IReadOnlyList<TableColumn<VariantDisplayRow>> VerboseGroupedVariantColumns { get; } = new[]
    {
        new TableColumn<VariantDisplayRow>("License", v => v.IsFirstInGroup ? (v.Row.License ?? "—") : string.Empty),
        new TableColumn<VariantDisplayRow>("Variant ID", v => v.Row.VariantId),
    };

    /// <summary>Builds the grouped column list for the requested verbosity.</summary>
    public static IReadOnlyList<TableColumn<VariantDisplayRow>> GroupedVariantColumnsFor(bool verbose, string? columns = null)
    {
        if (!verbose && columns is null)
        {
            return DefaultGroupedVariantColumns;
        }

        var combined = new List<TableColumn<VariantDisplayRow>>(DefaultGroupedVariantColumns.Count + VerboseGroupedVariantColumns.Count);
        combined.AddRange(DefaultGroupedVariantColumns);
        combined.AddRange(VerboseGroupedVariantColumns);
        return SelectColumns(combined, columns);
    }

    /// <summary>Verbose-mode columns appended to <see cref="DefaultColumns"/>.</summary>
    public static IReadOnlyList<TableColumn<ModelListItem>> VerboseColumns { get; } = new[]
    {
        new TableColumn<ModelListItem>("License", m => m.License ?? "—"),
        new TableColumn<ModelListItem>("Display Name", m => m.DisplayName),
        new TableColumn<ModelListItem>("Model ID", m => m.Id),
    };

    /// <summary>Builds the ordered column list for the requested verbosity.</summary>
    public static IReadOnlyList<TableColumn<ModelListItem>> ColumnsFor(bool verbose, string? columns = null)
    {
        if (!verbose && columns is null)
        {
            return DefaultColumns;
        }

        var combined = new List<TableColumn<ModelListItem>>(DefaultColumns.Count + VerboseColumns.Count);
        combined.AddRange(DefaultColumns);
        combined.AddRange(VerboseColumns);
        return SelectColumns(combined, columns);
    }

    private static IReadOnlyList<TableColumn<T>> SelectColumns<T>(IReadOnlyList<TableColumn<T>> available, string? selection)
    {
        if (selection is null)
        {
            return available;
        }

        var selected = new List<TableColumn<T>>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in selection.Split(',', StringSplitOptions.TrimEntries))
        {
            var column = available.FirstOrDefault(column => string.Equals(column.Header, name, StringComparison.OrdinalIgnoreCase));
            if (column is null || !seen.Add(name))
            {
                throw new FoundryException(
                    ErrorCode.InvalidArgument,
                    $"Unknown, empty, or duplicate column '{name}'.",
                    hint: $"Choose comma-separated column names from: {string.Join(", ", available.Select(column => column.Header))}.");
            }
            selected.Add(column);
        }
        return selected;
    }

    public static string FormatType(ModelType type) => type switch
    {
        ModelType.Chat => "Chat",
        ModelType.Speech => "Speech",
        ModelType.Embedding => "Embedding",
        ModelType.Multimodal => "Multimodal",
        ModelType.Ranking => "Ranking",
        ModelType.Decision => "Decision",
        _ => "Other",
    };

    public static string FormatDevice(DeviceKind device) => device switch
    {
        DeviceKind.Cpu => "CPU",
        DeviceKind.Gpu => "GPU",
        DeviceKind.Npu => "NPU",
        _ => "—",
    };

    public static CellStyle TypeStyle(ModelType type) => type switch
    {
        ModelType.Chat => CellStyle.Success,
        ModelType.Multimodal => CellStyle.Highlight,
        ModelType.Speech => CellStyle.Accent,
        ModelType.Embedding => CellStyle.Info,
        ModelType.Ranking => CellStyle.Info,
        ModelType.Decision => CellStyle.Highlight,
        _ => CellStyle.Muted,
    };

    public static CellStyle DeviceStyle(DeviceKind device) => device switch
    {
        DeviceKind.Npu => CellStyle.Accent,
        DeviceKind.Gpu => CellStyle.Success,
        DeviceKind.Cpu => CellStyle.Muted,
        _ => CellStyle.Muted,
    };

    public static CellStyle ExecutionProviderStyle(string? executionProvider)
    {
        if (string.IsNullOrWhiteSpace(executionProvider))
        {
            return CellStyle.Muted;
        }

        return executionProvider switch
        {
            var ep when ep.Contains("QNN", StringComparison.OrdinalIgnoreCase) => CellStyle.Accent,
            var ep when ep.Contains("CUDA", StringComparison.OrdinalIgnoreCase) => CellStyle.Success,
            var ep when ep.Contains("CPU", StringComparison.OrdinalIgnoreCase) => CellStyle.Muted,
            var ep when ep.Contains("WebGpu", StringComparison.OrdinalIgnoreCase) => CellStyle.Success,
            _ => CellStyle.Info,
        };
    }

    public static string FormatSize(int? sizeMb)
    {
        if (sizeMb is null or <= 0)
        {
            return "—";
        }
        // Always invariant: CLI output / tests / scripts must be locale-stable
        // (a German shell would otherwise see "2,0 GB" and break grep'ing).
        return sizeMb >= 1024
            ? FormattableString.Invariant($"{sizeMb.Value / 1024.0:0.0} GB")
            : FormattableString.Invariant($"{sizeMb.Value} MB");
    }

    /// <summary>
    /// Glyph for a definite boolean — filled circle for true, hollow for
    /// false, muted dot for unknown/null. Distinct shapes (not just distinct
    /// colours) so the signal survives NO_COLOR / piped sinks.
    /// </summary>
    internal static string StatusGlyphFor(bool? supports) => supports switch
    {
        true => YesGlyph,
        false => NoGlyph,
        _ => UnknownGlyph,
    };

    internal static string StatusGlyphFor(bool value) => value ? YesGlyph : NoGlyph;

    /// <summary>
    /// Colour mapping for the shared status glyph: green for true, red for
    /// false, muted grey for unknown.
    /// </summary>
    internal static CellStyle StatusStyleFor(bool? supports) => supports switch
    {
        true => CellStyle.Success,
        false => CellStyle.Danger,
        _ => CellStyle.Muted,
    };

    internal static CellStyle StatusStyleFor(bool value) =>
        value ? CellStyle.Success : CellStyle.Danger;

    /// <summary>Two-column "Field / Value" rows for the <c>model info</c> summary table.</summary>
    public static IReadOnlyList<TableColumn<KeyValuePair<string, string>>> SummaryColumns { get; } = new[]
    {
        new TableColumn<KeyValuePair<string, string>>("Field", kv => kv.Key),
        new TableColumn<KeyValuePair<string, string>>("Value", kv => kv.Value),
    };

    /// <summary>Variant table columns for <c>model info</c>. Variant-specific
    /// fields (display name, model id, device, size, cached) live here rather
    /// than in the model-level summary because each variant carries its own.</summary>
    public static IReadOnlyList<TableColumn<ModelVariantInfo>> VariantColumns { get; } = new[]
    {
        new TableColumn<ModelVariantInfo>("Variant", v => v.DisplayName),
        new TableColumn<ModelVariantInfo>("Model ID", v => v.Id),
        new TableColumn<ModelVariantInfo>("Device", v => FormatDevice(v.Device)),
        new TableColumn<ModelVariantInfo>("Execution Provider", v => v.ExecutionProvider ?? "—"),
        new TableColumn<ModelVariantInfo>("Size", v => FormatSize(v.FileSizeMb)),
        new TableColumn<ModelVariantInfo>("Cached", v => StatusGlyphFor(v.Cached), v => StatusStyleFor(v.Cached)),
    };

    /// <summary>
    /// Builds the ordered "Field / Value" rows shown above the variant table.
    /// Only model-level fields appear here — per-variant fields (display name,
    /// id, device, size, cached) belong in the variant table.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, string>> SummaryRows(ModelDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);

        var rows = new List<KeyValuePair<string, string>>(8)
        {
            new("Alias", detail.Alias),
            new("Source", detail.Source),
            new("Type", FormatType(detail.Type)),
        };

        if (detail.Source == "Local" && !string.IsNullOrWhiteSpace(detail.ModelPath))
        {
            rows.Add(new("Model Path", detail.ModelPath));
        }
        if (!string.IsNullOrWhiteSpace(detail.Publisher))
        {
            rows.Add(new("Publisher", detail.Publisher!));
        }
        if (!string.IsNullOrWhiteSpace(detail.License))
        {
            rows.Add(new("License", detail.License!));
        }
        if (!string.IsNullOrWhiteSpace(detail.Capabilities))
        {
            rows.Add(new("Capabilities", detail.Capabilities!));
        }
        if (detail.ContextLength is > 0)
        {
            rows.Add(new("Context Length", detail.ContextLength.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        if (detail.SupportsToolCalling is { } tools)
        {
            rows.Add(new("Tools", tools ? "Yes" : "No"));
        }
        if (detail.Type == ModelType.Multimodal)
        {
            rows.Add(new("Vision", "Yes"));
        }
        return rows;
    }

    /// <summary>
    /// Synthesizes a single <see cref="ModelVariantInfo"/> row from a parent
    /// model when the SDK reports zero variants — so the variant table is
    /// never empty and per-variant fields still surface in <c>model info</c>.
    /// </summary>
    public static ModelVariantInfo SelfVariantFor(ModelDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        return new ModelVariantInfo
        {
            Id = detail.Id,
            DisplayName = detail.DisplayName,
            Device = detail.Device,
            ExecutionProvider = null,
            FileSizeMb = detail.FileSizeMb,
            Cached = detail.Cached,
        };
    }
}
