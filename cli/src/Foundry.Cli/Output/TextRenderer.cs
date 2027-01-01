// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization.Metadata;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Spectre.Console;
using Spectre.Console.Rendering;
using SpectreColor = Spectre.Console.Color;

namespace Foundry.Cli.Output;

/// <summary>
/// Spectre.Console-backed <see cref="IOutputRenderer"/> for <c>--output text</c>.
/// Colour and glyph palette is the canonical status-line palette.
/// </summary>
/// <remarks>
/// <para>
/// Colour pairing rule: the leading status glyph carries the colour; the
/// <c>success:</c> / <c>error:</c> / <c>warning:</c> / <c>note:</c> label is
/// rendered <em>bold default-foreground</em>, never coloured. The message body
/// is also default foreground. This keeps lines calm — the colour signal lives
/// in one character at the left margin, exactly as designed.
/// </para>
/// <para>
/// Hex colours use the literal palette (<c>#16A34A</c>, etc.).
/// Spectre downgrades to the nearest 256-colour entry when the host terminal
/// can't render true colour.
/// </para>
/// </remarks>
public sealed class TextRenderer : IOutputRenderer
{
    // Status-line palette — kept as named constants so the table-rendering
    // path and capability-checkmark conventions can share one source of truth
    // when capability columns are added.
    internal static readonly SpectreColor SuccessColor = new(0x16, 0xA3, 0x4A);
    internal static readonly SpectreColor ErrorColor = new(0xDC, 0x26, 0x26);
    internal static readonly SpectreColor WarningColor = new(0xCA, 0x8A, 0x04);
    internal static readonly SpectreColor InfoColor = new(0x25, 0x63, 0xEB);
    internal static readonly SpectreColor DimColor = new(0x6B, 0x72, 0x80);
    internal static readonly SpectreColor AccentColor = new(0xC0, 0x26, 0xD3);
    internal static readonly SpectreColor HighlightColor = new(0x06, 0xB6, 0xD4);

    private static string? StyleToMarkup(CellStyle style) => style switch
    {
        CellStyle.Success => SuccessColor.ToMarkup(),
        CellStyle.Warning => WarningColor.ToMarkup(),
        CellStyle.Danger => ErrorColor.ToMarkup(),
        CellStyle.Info => InfoColor.ToMarkup(),
        CellStyle.Muted => DimColor.ToMarkup(),
        CellStyle.Accent => AccentColor.ToMarkup(),
        CellStyle.Highlight => HighlightColor.ToMarkup(),
        _ => null,
    };

    // Shared JsonRenderer used by RenderJson — text mode still emits JSON when
    // a command explicitly opts into RenderJson<T> (e.g. raw-data sub-commands
    // that never have a "pretty" representation).
    private readonly JsonRenderer _jsonFallback;

    private readonly IAnsiConsole _console;
    private readonly bool _useAsciiTable;

    /// <summary>Production constructor — uses the env-aware factory and stdout.</summary>
    public TextRenderer() : this(AnsiConsoleFactory.Create(), Console.Out, Console.IsOutputRedirected)
    {
    }

    /// <summary>
    /// DI/test constructor — accepts an explicit <see cref="IAnsiConsole"/>
    /// (e.g. Spectre's <c>TestConsole</c>) and a parallel <see cref="TextWriter"/>
    /// for the JSON fallback path.
    /// </summary>
    public TextRenderer(IAnsiConsole console, TextWriter jsonFallbackWriter)
        : this(console, jsonFallbackWriter, useAsciiTable: false)
    {
    }

    internal TextRenderer(IAnsiConsole console, TextWriter jsonFallbackWriter, bool useAsciiTable)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(jsonFallbackWriter);
        _console = console;
        _jsonFallback = new JsonRenderer(jsonFallbackWriter);
        _useAsciiTable = useAsciiTable;
    }

    /// <inheritdoc />
    public void RenderSuccess(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        WriteStatus(SuccessColor, "●", "success:", message);
    }

    /// <inheritdoc />
    public void RenderWarning(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        WriteStatus(WarningColor, "▲", "warning:", message);
    }

    /// <inheritdoc />
    public void RenderInfo(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        WriteStatus(InfoColor, "■", "note:", message);
    }

    /// <inheritdoc />
    public void RenderLegend(IReadOnlyList<LegendLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        foreach (var line in lines)
        {
            foreach (var segment in line.Segments)
            {
                var escaped = Markup.Escape(segment.Text);
                var styleMarkup = StyleToMarkup(segment.Style);
                if (styleMarkup is null)
                {
                    _console.Markup(escaped);
                }
                else
                {
                    _console.Markup($"[{styleMarkup}]{escaped}[/]");
                }
            }
            _console.WriteLine();
        }
    }

    /// <inheritdoc />
    public void RenderActionHeader(string action, string label, string? suffix = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(label);

        // Mirrors SpectreModelDownloadProgressReporter's header so commands
        // like `model load` get the same visual language as `model download`:
        //   ■ Loading model (qwen3.5-0.8b-generic-cpu:2, 1.2 GB)
        // The blue ■ glyph carries the colour, the action label is bold
        // default-fg, and the parenthesised detail is dim grey.
        var infoHex = InfoColor.ToMarkup();
        var dimHex = DimColor.ToMarkup();
        var sizeSuffix = string.IsNullOrWhiteSpace(suffix)
            ? string.Empty
            : $", {Markup.Escape(suffix!)}";
        _console.Markup($"[{infoHex}]■[/] [bold default]{Markup.Escape(action)} model[/] ");
        _console.MarkupLine($"[{dimHex}]({Markup.Escape(label)}{sizeSuffix})[/]");
    }

    /// <inheritdoc />
    public void RenderError(FoundryException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        // Cancellation is a clean exit — render nothing.
        if (exception.ErrorCode == ErrorCode.Cancelled)
        {
            return;
        }

        WriteStatus(ErrorColor, "●", "error:", exception.Message);

        if (!string.IsNullOrWhiteSpace(exception.Hint))
        {
            // Hints are secondary information (dim grey). We still prefix
            // with literal "Hint:" (bold default-fg) so the structure matches
            // the canonical two-line format.
            _console.Markup("[bold default]Hint:[/] ");
            _console.MarkupLine($"[#6B7280]{Markup.Escape(exception.Hint)}[/]");
        }
    }

    /// <inheritdoc />
    public void RenderTable<T>(IEnumerable<T> rows, IReadOnlyList<TableColumn<T>> columns)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(columns);

        // When stdout is redirected the consumer may not be decoding UTF-8
        // (e.g. cmd.exe `type`, GitHub web preview, scripts assuming the
        // local code page). Fall back to Spectre's pure-ASCII border so the
        // table glyphs survive without mojibake. `gh`, `cargo`, and `dotnet`
        // follow the same convention.
        var border = _useAsciiTable ? TableBorder.Ascii : TableBorder.Rounded;
        var table = new Table().Border(border);

        foreach (var col in columns)
        {
            // Headings are bold default-fg — no colour.
            table.AddColumn(new TableColumn(new Markup($"[bold]{Markup.Escape(col.Header)}[/]")));
        }

        foreach (var row in rows)
        {
            var rendered = new IRenderable[columns.Count];
            for (var i = 0; i < columns.Count; i++)
            {
                var col = columns[i];
                var text = col.Accessor(row) ?? string.Empty;
                // Always escape — TableColumn carries no markup, only semantic
                // CellStyle. Stray '[' from SDK/user data can never break Spectre.
                var escaped = Markup.Escape(text);
                var styleMarkup = col.StyleAccessor is null
                    ? null
                    : StyleToMarkup(col.StyleAccessor(row));
                rendered[i] = styleMarkup is null
                    ? new Markup(escaped)
                    : new Markup($"[{styleMarkup}]{escaped}[/]");
            }
            table.AddRow(rendered);
        }

        _console.Write(table);
    }

    /// <inheritdoc />
    public void RenderJson<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        // Even in text mode, RenderJson<T> means "the caller wants JSON" — we
        // honour that contract verbatim and skip Spectre styling entirely.
        _jsonFallback.RenderJson(value, typeInfo);
    }

    /// <inheritdoc />
    public Task RenderProgressAsync(
        string description,
        Func<IProgressReporter, CancellationToken, Task> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(work);

        return _console.Progress()
            .AutoClear(false)
            .HideCompleted(false)
            .StartAsync(async ctx =>
            {
                var task = ctx.AddTask(description, maxValue: 100d);
                var reporter = new SpectreProgressReporter(task);
                await work(reporter, cancellationToken).ConfigureAwait(false);
                if (!task.IsFinished)
                {
                    task.Value = 100d;
                }
            });
    }

    private void WriteStatus(SpectreColor glyphColor, string glyph, string label, string message)
    {
        // glyph: coloured, label: bold default-fg, body: default-fg.
        _console.Markup($"[{glyphColor.ToMarkup()}]{glyph}[/] [bold default]{label}[/] ");
        _console.MarkupLine(Markup.Escape(message));
    }

    private sealed class SpectreProgressReporter : IProgressReporter
    {
        private readonly ProgressTask _task;

        public SpectreProgressReporter(ProgressTask task)
        {
            _task = task;
        }

        public void Report(double percent, string? status = null)
        {
            // Clamp defensively — Spectre clips to MaxValue but we'd rather not
            // see "120%" leak through if the SDK overshoots.
            if (double.IsNaN(percent))
            {
                return;
            }
            _task.Value = Math.Clamp(percent, 0d, 100d);
            if (status is not null)
            {
                _task.Description = status;
            }
        }
    }
}
