// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using Foundry.Cli.Prompts;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Foundry.Cli.Commands.Models;

/// <summary>
/// Builds the <c>foundry model</c> subcommand tree. Each leaf action resolves
/// services through the per-invocation DI factory supplied by <c>Program</c>
/// so output mode, cancellation, and disposal stay scoped to one CLI call.
/// </summary>
internal static class ModelCommandTree
{
    /// <summary>Allowed values for <c>--type</c> (lower-case, user-facing).</summary>
    public static readonly IReadOnlyList<string> TypeChoices =
        new[] { "chat", "speech", "embedding", "multimodal", "ranking", "decision" };

    /// <summary>Allowed values for <c>--device</c> (lower-case, user-facing).</summary>
    public static readonly IReadOnlyList<string> DeviceChoices = new[] { "cpu", "gpu", "npu" };

    /// <summary>SDK-supported BYOM task metadata values.</summary>
    public static readonly IReadOnlyList<string> RegistrationTaskChoices =
    [
        "coding",
        "chat-completion",
        "vision-language-chat",
        "automatic-speech-recognition",
        "embeddings",
        "ranking",
        "decision",
    ];

    public static Command Build(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        ArgumentNullException.ThrowIfNull(serviceFactory);

        var modelCommand = new Command("model", "Discover, inspect, download, register, load, and unload local models");

        // No-op default action: leaving this unset would make System.CommandLine
        // print the parser's "Required command was not provided" error and exit
        // with code 1 — wrong signal for `foundry model` with no subcommand. We
        // route through IOutputRenderer instead so the message respects the
        // global --output mode (text vs JSON-as-info).
        modelCommand.SetAction(parseResult =>
        {
            var outputMode = parseResult.GetValue(Program.OutputOption);
            using var sp = serviceFactory(outputMode);
            var renderer = sp.GetRequiredService<IOutputRenderer>();
            renderer.RenderInfo("Use 'foundry model --help' to see model commands.");
            return 0;
        });

        modelCommand.Add(BuildListCommand(serviceFactory));
        modelCommand.Add(BuildInfoCommand(serviceFactory));
        modelCommand.Add(BuildDownloadCommand(serviceFactory));
        modelCommand.Add(BuildLoadCommand(serviceFactory));
        modelCommand.Add(BuildUnloadCommand(serviceFactory));
        modelCommand.Add(BuildRegisterCommand(serviceFactory));
        modelCommand.Add(BuildUnregisterCommand(serviceFactory));
        return modelCommand;
    }

    internal static Command BuildListCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("list", "List catalog models with optional filters")
        {
            Aliases = { "ls" },
        };

        var deviceOption = new Option<string?>("--device")
        {
            Description = "Filter by device kind (cpu|gpu|npu).",
            HelpName = "kind",
        };
        deviceOption.AcceptOnlyFromAmong(DeviceChoices.ToArray());

        var typeOption = new Option<string?>("--type")
        {
            Description = "Filter by model task (chat|speech|embedding|multimodal|ranking|decision).",
            HelpName = "task",
        };
        typeOption.AcceptOnlyFromAmong(TypeChoices.ToArray());

        var cachedOption = new Option<bool>("--cached")
        {
            Description = "Show only models present in the local cache.",
        };

        var loadedOption = new Option<bool>("--loaded")
        {
            Description = "Show only models currently loaded in memory.",
        };

        var searchOption = new Option<string?>("--search")
        {
            Description = "Substring match against alias, display name, or model id (case-insensitive).",
            HelpName = "query",
        };

        var limitOption = new Option<int?>("--limit")
        {
            Description = "Limit the number of rows in the output (must be > 0).",
            HelpName = "n",
        };

        var variantsOption = new Option<bool>("--variants")
        {
            Description = "Show one row per device-optimized variant instead of one per model.",
        };

        var columnsOption = new Option<string?>("--columns")
        {
            Description = "Select comma-separated text table column names (case-insensitive), e.g. 'Model Name,Source'. JSON output is unchanged.",
            HelpName = "names",
        };

        command.Add(deviceOption);
        command.Add(typeOption);
        command.Add(cachedOption);
        command.Add(loadedOption);
        command.Add(searchOption);
        command.Add(limitOption);
        command.Add(variantsOption);
        command.Add(columnsOption);

        command.SetAction((parseResult, cancellationToken) => RunListAsync(
            parseResult,
            serviceFactory,
            deviceOption,
            typeOption,
            cachedOption,
            loadedOption,
            searchOption,
            limitOption,
            variantsOption,
            columnsOption,
            cancellationToken));

        return command;
    }

    private static async Task<int> RunListAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Option<string?> deviceOption,
        Option<string?> typeOption,
        Option<bool> cachedOption,
        Option<bool> loadedOption,
        Option<string?> searchOption,
        Option<int?> limitOption,
        Option<bool> variantsOption,
        Option<string?> columnsOption,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var device = ParseDevice(parseResult.GetValue(deviceOption));
        var type = ParseType(parseResult.GetValue(typeOption));
        var cachedOnly = parseResult.GetValue(cachedOption);
        var loadedOnly = parseResult.GetValue(loadedOption);
        var search = parseResult.GetValue(searchOption);
        var limit = parseResult.GetValue(limitOption);
        var verbose = parseResult.GetValue(Program.VerboseOption);
        var variants = parseResult.GetValue(variantsOption);
        var columns = parseResult.GetValue(columnsOption);

        // Validate --limit early so we exit with the canonical "invalid args"
        // code (2) instead of producing a surprising empty result.
        if (limit is <= 0)
        {
            await using var errSp = serviceFactory(outputMode);
            errSp.GetRequiredService<IOutputRenderer>().RenderError(
                new Foundry.Core.Errors.FoundryException(
                    Foundry.Core.Errors.ErrorCode.InvalidArgument,
                    "--limit must be a positive integer.",
                    hint: "Try '--limit 10'."));
            return 2;
        }

        var listColumns = !variants ? ModelDisplay.ColumnsFor(verbose, columns) : null;
        var variantColumns = variants ? ModelDisplay.GroupedVariantColumnsFor(verbose, columns) : null;

        await using var sp = serviceFactory(outputMode);
        var catalog = sp.GetRequiredService<IModelCatalogService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();

        if (variants)
        {
            // --cached on variants filters per-variant (each variant has its
            // own Cached flag); --loaded filters against the daemon's loaded ids.
            var allVariants = await catalog.ListVariantsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            HashSet<string>? loadedVariantIds = null;
            if (loadedOnly)
            {
                loadedVariantIds = BuildLoadedIdSet(await catalog.ListLoadedAsync(cancellationToken).ConfigureAwait(false));
            }
            else if (outputMode != OutputMode.Json)
            {
                // Best-effort: needed only for the loaded-first display sort
                // below. If the daemon can't report loaded models we still
                // render the table, just without the [Loaded] bump.
                try
                {
                    loadedVariantIds = BuildLoadedIdSet(
                        await catalog.ListLoadedAsync(cancellationToken).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                }
            }
            var filteredVariants = ApplyVariantFilters(
                allVariants,
                device,
                type,
                search,
                outputMode == OutputMode.Json ? limit : null,
                cachedOnly,
                loadedOnly ? loadedVariantIds : null);

            if (outputMode == OutputMode.Json)
            {
                var response = new ModelVariantsResponse { Variants = filteredVariants };
                renderer.RenderJson(response, ModelCommandsJsonContext.Default.ModelVariantsResponse);
            }
            else
            {
                // Surface loaded → cached → other so the actively useful rows
                // sit at the top, matching the default `model list` ordering.
                // --loaded / --cached narrow the set but the within-band sort
                // is still useful (e.g. loaded variants first under --cached).
                filteredVariants = ApplyLimit(SortVariantsByStatus(filteredVariants, loadedVariantIds), limit);

                // Text mode dedupes model-level cells across consecutive rows
                // so the alias only appears on the first variant of each
                // family — keeps the table scannable when models have many
                // variants. JSON keeps every cell populated.
                var grouped = ModelDisplay.GroupForDisplay(filteredVariants);
                renderer.RenderTable(grouped, variantColumns!);
                renderer.RenderLegend(ModelDisplay.VariantListLegend);
            }
            return 0;
        }

        var source = loadedOnly
            ? await catalog.ListLoadedAsync(cancellationToken).ConfigureAwait(false)
            : cachedOnly
            ? await catalog.ListCachedAsync(cancellationToken: cancellationToken).ConfigureAwait(false)
            : await catalog.ListAsync(cancellationToken).ConfigureAwait(false);

        var filtered = ApplyFilters(source, device, type, search, outputMode == OutputMode.Json ? limit : null);

        // Default list mode: surface loaded models first, then cached, then
        // the rest — matches dogfood feedback that the actively-useful rows
        // (currently in memory, or one `model load` away) should be visible
        // without scrolling. --loaded / --cached already constrain the set,
        // so re-sorting them is redundant.
        if (!loadedOnly && !cachedOnly && outputMode != OutputMode.Json)
        {
            HashSet<string>? loadedKeys = null;
            try
            {
                loadedKeys = BuildLoadedKeySet(
                    await catalog.ListLoadedAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Best-effort: if the daemon can't report loaded models we
                // fall back to "Cached first, then alpha" rather than failing
                // the entire `model list` call.
            }
            filtered = SortByStatus(filtered, loadedKeys);
        }
        if (outputMode != OutputMode.Json)
        {
            filtered = ApplyLimit(filtered, limit);
        }

        if (outputMode == OutputMode.Json)
        {
            var response = new ModelListResponse { Models = filtered };
            renderer.RenderJson(response, ModelCommandsJsonContext.Default.ModelListResponse);
        }
        else
        {
            renderer.RenderTable(filtered, listColumns!);
            renderer.RenderLegend(ModelDisplay.ModelListLegend);
        }

        return 0;
    }

    /// <summary>
    /// Pure filter pipeline — pulled out for unit-testability without spinning
    /// up the parser or the renderer. <paramref name="search"/> is a
    /// case-insensitive substring match across alias, display name, and id;
    /// <paramref name="limit"/> caps the result count when strictly positive
    /// (non-positive caps are ignored, matching the CLI's earlier validation).
    /// </summary>
    internal static IReadOnlyList<ModelListItem> ApplyFilters(
        IReadOnlyList<ModelListItem> source,
        DeviceKind? device,
        ModelType? type,
        string? search = null,
        int? limit = null)
    {
        var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var effectiveLimit = limit is > 0 ? limit : null;

        if (device is null && type is null && trimmedSearch is null && effectiveLimit is null)
        {
            return source;
        }

        var result = new List<ModelListItem>(source.Count);
        foreach (var item in source)
        {
            if (device is { } d && item.Device != d)
            {
                continue;
            }
            if (type is { } t && item.Type != t)
            {
                continue;
            }
            if (trimmedSearch is not null && !MatchesSearch(item, trimmedSearch))
            {
                continue;
            }
            result.Add(item);
            if (effectiveLimit is { } cap && result.Count >= cap)
            {
                break;
            }
        }
        return result;
    }

    private static bool MatchesSearch(ModelListItem item, string query) =>
        item.Alias.Contains(query, StringComparison.OrdinalIgnoreCase)
        || item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
        || item.Id.Contains(query, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Variant-row counterpart to <see cref="ApplyFilters"/>. <paramref name="cachedOnly"/>
    /// narrows to rows whose <see cref="ModelVariantRow.Cached"/> is true (this
    /// is per-variant, unlike the model-level <c>--cached</c> flag which uses
    /// the catalog's <c>GetCachedModels</c> shortcut). <paramref name="loadedVariantIds"/>
    /// narrows to rows whose variant id matches the daemon's loaded ids.
    /// </summary>
    internal static IReadOnlyList<ModelVariantRow> ApplyVariantFilters(
        IReadOnlyList<ModelVariantRow> source,
        DeviceKind? device,
        ModelType? type,
        string? search = null,
        int? limit = null,
        bool cachedOnly = false,
        IReadOnlySet<string>? loadedVariantIds = null)
    {
        var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var effectiveLimit = limit is > 0 ? limit : null;

        if (device is null && type is null && trimmedSearch is null && effectiveLimit is null && !cachedOnly && loadedVariantIds is null)
        {
            return source;
        }

        var result = new List<ModelVariantRow>(source.Count);
        foreach (var row in source)
        {
            if (cachedOnly && !row.Cached)
            {
                continue;
            }
            if (loadedVariantIds is not null && !loadedVariantIds.Contains(row.VariantId))
            {
                continue;
            }
            if (device is { } d && row.Device != d)
            {
                continue;
            }
            if (type is { } t && row.Type != t)
            {
                continue;
            }
            if (trimmedSearch is not null && !MatchesVariantSearch(row, trimmedSearch))
            {
                continue;
            }
            result.Add(row);
            if (effectiveLimit is { } cap && result.Count >= cap)
            {
                break;
            }
        }
        return result;
    }

    internal static IReadOnlyList<T> ApplyLimit<T>(IReadOnlyList<T> source, int? limit)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (limit is not > 0 || source.Count <= limit.Value)
        {
            return source;
        }

        var result = new List<T>(limit.Value);
        for (var i = 0; i < limit.Value; i++)
        {
            result.Add(source[i]);
        }
        return result;
    }

    internal static HashSet<string> BuildLoadedKeySet(IReadOnlyList<ModelListItem> loaded)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in loaded)
        {
            result.Add(item.Alias);
            result.Add(item.Id);
        }
        return result;
    }

    internal static HashSet<string> BuildLoadedIdSet(IReadOnlyList<ModelListItem> loaded)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in loaded)
        {
            result.Add(item.Id);
        }
        return result;
    }

    /// <summary>
    /// Stable sort that places loaded models first, then cached, then the
    /// rest. Within each status band rows are ordered by accelerator
    /// preference (<see cref="ModelVariantRanking"/>: NPU, then GPU, then CPU)
    /// and otherwise keep catalog order. Used to surface the most useful rows
    /// at the top of <c>model list</c> per dogfood feedback. JSON callers get
    /// the raw catalog order — machine consumers shouldn't have to depend on a
    /// presentation sort.
    /// </summary>
    internal static IReadOnlyList<ModelListItem> SortByStatus(
        IReadOnlyList<ModelListItem> items,
        IReadOnlyCollection<string>? loadedKeys)
    {
        ArgumentNullException.ThrowIfNull(items);

        static int Rank(ModelListItem m, IReadOnlyCollection<string>? keys)
        {
            if (keys is not null && (keys.Contains(m.Alias) || keys.Contains(m.Id)))
            {
                return 0;
            }
            return m.Cached ? 1 : 2;
        }

        return items
            .Select((item, index) => (item, index))
            .OrderBy(t => Rank(t.item, loadedKeys))
            .ThenBy(t => ModelVariantRanking.GetRank(t.item.Device, t.item.ExecutionProvider))
            .ThenBy(t => t.index)
            .Select(t => t.item)
            .ToList();
    }

    /// <summary>
    /// Stable sort that places loaded variants first, then cached, then the
    /// rest. Mirrors <see cref="SortByStatus"/> but operates on variant rows
    /// (one row per concrete variant id). Used by both <c>model list
    /// --variants</c> and <c>cache list --variants</c> to surface the actively
    /// useful rows at the top. Within each status band, variants sharing an
    /// alias stay together in catalog order. JSON output keeps catalog order.
    /// </summary>
    internal static IReadOnlyList<ModelVariantRow> SortVariantsByStatus(
        IReadOnlyList<ModelVariantRow> rows,
        IReadOnlyCollection<string>? loadedVariantIds)
    {
        ArgumentNullException.ThrowIfNull(rows);

        static int Rank(ModelVariantRow row, IReadOnlyCollection<string>? loadedIds)
        {
            if (row.Loaded == true || (loadedIds is not null && loadedIds.Contains(row.VariantId)))
            {
                return 0;
            }
            return row.Cached ? 1 : 2;
        }

        return rows
            .GroupBy(row => Rank(row, loadedVariantIds))
            .OrderBy(band => band.Key)
            .SelectMany(band => band.GroupBy(row => row.Alias, StringComparer.Ordinal)
                .SelectMany(group => group))
            .ToList();
    }

    private static bool MatchesVariantSearch(ModelVariantRow row, string query) =>
        row.Alias.Contains(query, StringComparison.OrdinalIgnoreCase)
        || row.VariantName.Contains(query, StringComparison.OrdinalIgnoreCase)
        || row.VariantId.Contains(query, StringComparison.OrdinalIgnoreCase)
        || (row.ExecutionProvider is { } ep && ep.Contains(query, StringComparison.OrdinalIgnoreCase));

    internal static DeviceKind? ParseDevice(string? value) => value?.ToLowerInvariant() switch
    {
        null => null,
        "cpu" => DeviceKind.Cpu,
        "gpu" => DeviceKind.Gpu,
        "npu" => DeviceKind.Npu,
        _ => null,
    };

    internal static ModelType? ParseType(string? value) => value?.ToLowerInvariant() switch
    {
        null => null,
        "chat" => ModelType.Chat,
        "speech" => ModelType.Speech,
        "embedding" => ModelType.Embedding,
        "multimodal" => ModelType.Multimodal,
        "ranking" => ModelType.Ranking,
        "decision" => ModelType.Decision,
        _ => null,
    };

    private static readonly string[] MultimodalInputModalities = { "text", "image" };

    internal static Command BuildInfoCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("info", "Show model details, variants, size, and hardware targets");

        // Optional positional: when omitted, text mode launches an interactive
        // picker; JSON mode treats it as an invalid-argument error (exit 2).
        var modelArgument = new Argument<string?>("model")
        {
            Description = "Model alias or id. If omitted, an interactive picker launches.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        command.Add(modelArgument);

        command.SetAction((parseResult, cancellationToken) => RunInfoAsync(
            parseResult,
            serviceFactory,
            modelArgument,
            cancellationToken));

        return command;
    }

    private static async Task<int> RunInfoAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Argument<string?> modelArgument,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var alias = parseResult.GetValue(modelArgument);

        await using var sp = serviceFactory(outputMode);
        var catalog = sp.GetRequiredService<IModelCatalogService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();

        if (string.IsNullOrWhiteSpace(alias))
        {
            // JSON mode is non-interactive by contract — fail fast with the
            // canonical "invalid args" envelope rather than blocking on stdin.
            if (outputMode == OutputMode.Json)
            {
                throw new FoundryException(
                    ErrorCode.InvalidArgument,
                    "Argument '<model>' is required in --output json mode.",
                    hint: "Pass a model alias explicitly, e.g. 'foundry model info phi-4-mini'.");
            }

            var prompts = sp.GetRequiredService<IPromptService>();
            alias = await PickModelAliasAsync(catalog, prompts, cancellationToken).ConfigureAwait(false);
        }

        var detail = await ModelResolution.ResolveOrSuggestAsync(
            catalog,
            sp.GetRequiredService<IPromptService>(),
            outputMode,
            alias,
            cancellationToken).ConfigureAwait(false);

        if (outputMode == OutputMode.Json)
        {
            renderer.RenderJson(
                new ModelInfoResponse
                {
                    Model = detail,
                    InputModalities = detail.Type == ModelType.Multimodal
                        ? MultimodalInputModalities
                        : null,
                },
                ModelCommandsJsonContext.Default.ModelInfoResponse);
            return 0;
        }

        // Text mode: summary table (model-level fields) + variants table.
        // The Alias row in the summary identifies the model — no separate
        // heading line needed. When the SDK reports zero variants, we
        // synthesize a self-row from the parent model so per-variant fields
        // (display name, id, device, size, cached) still appear somewhere.
        renderer.RenderTable(ModelDisplay.SummaryRows(detail), ModelDisplay.SummaryColumns);
        var variantRows = detail.Variants.Count > 0
            ? detail.Variants
            : new[] { ModelDisplay.SelfVariantFor(detail) };
        renderer.RenderTable(variantRows, ModelDisplay.VariantColumns);
        return 0;
    }

    /// <summary>
    /// Drives the <c>model info</c> picker: fetches all models + currently
    /// loaded models, sorts Loaded → Cached → Available, and returns the
    /// chosen alias. Pulled out for unit-testability against an in-memory
    /// <see cref="IModelCatalogService"/> + <c>TestPromptService</c>.
    /// </summary>
    internal static async Task<string> PickModelAliasAsync(
        IModelCatalogService catalog,
        IPromptService prompts,
        CancellationToken cancellationToken)
    {
        var all = await catalog.ListAsync(cancellationToken).ConfigureAwait(false);
        if (all.Count == 0)
        {
            throw new FoundryException(
                ErrorCode.ModelNotFound,
                "No models are available in the catalog.",
                hint: "Check your network connection and try again.");
        }

        IReadOnlyList<ModelListItem> loaded;
        try
        {
            loaded = await catalog.ListLoadedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Daemon not running is the common case for a fresh shell — picker
            // still works, just without the [Loaded] sort bump. Cancellation
            // is rethrown explicitly so Ctrl+C still aborts cleanly.
            loaded = Array.Empty<ModelListItem>();
        }

        var loadedAliases = new HashSet<string>(loaded.Select(m => m.Alias), StringComparer.OrdinalIgnoreCase);
        var ordered = all
            .Select(m => new ModelPickerEntry(m, PickerStatusFor(m, loadedAliases)))
            .OrderBy(e => (int)e.Status)
            .ThenBy(e => e.Item.Alias, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        ModelPickerEntry choice;
        try
        {
            choice = await prompts.SelectAsync("Select a model:", ordered, cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException ex)
        {
            // Spectre throws NotSupportedException when stdout/stdin isn't an
            // interactive TTY (piped, redirected, CI). Translate to the
            // canonical "argument required" error.
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "Argument '<model>' is required in non-interactive mode.",
                hint: "Run 'foundry model list' to see available models, then pass one explicitly.",
                innerException: ex);
        }
        return choice.Item.Alias;
    }

    private static PickerStatus PickerStatusFor(ModelListItem item, HashSet<string> loadedAliases) =>
        loadedAliases.Contains(item.Alias) ? PickerStatus.Loaded
        : item.Cached ? PickerStatus.Cached
        : PickerStatus.Available;

    /// <summary>Picker priority — lower sorts first.</summary>
    internal enum PickerStatus
    {
        Loaded = 0,
        Cached = 1,
        Available = 2,
    }

    /// <summary>
    /// Wrapper passed to <see cref="IPromptService.SelectAsync{T}"/>.
    /// Implements <see cref="IPickerLabel"/> so the Spectre picker can render
    /// each row with a coloured status glyph and a dim model-type column
    /// instead of plain <c>ToString</c> text.
    /// </summary>
    internal sealed class ModelPickerEntry : IPickerLabel
    {
        // Status-line palette — kept in sync with TextRenderer constants.
        private const string SuccessHex = "#16A34A";
        private const string MutedHex = "#6B7280";

        public ModelListItem Item { get; }
        public PickerStatus Status { get; }

        public ModelPickerEntry(ModelListItem item, PickerStatus status)
        {
            Item = item;
            Status = status;
        }

        /// <summary>
        /// Plain-text fallback used by <see cref="Foundry.Core.Prompts.TestPromptService"/>
        /// and any caller that stringifies the entry directly. The Spectre
        /// picker uses <see cref="ToMarkup"/> instead.
        /// </summary>
        public override string ToString() => Item.Alias;

        public string ToMarkup()
        {
            // Glyph carries the status colour: filled green dot = loaded,
            // hollow grey dot = cached, blank gap = available. Distinct
            // shapes (●/○/space) so the cue survives NO_COLOR sinks.
            var glyph = Status switch
            {
                PickerStatus.Loaded => $"[{SuccessHex}]●[/]",
                PickerStatus.Cached => $"[{MutedHex}]○[/]",
                _ => " ",
            };

            // Right-pad alias so type lines up across rows. 28 chars
            // accommodates the longest catalog aliases without truncating;
            // longer aliases simply push the type column one cell right.
            var alias = Markup.Escape(Item.Alias).PadRight(28);
            var type = $"[{MutedHex}]{ModelDisplay.FormatType(Item.Type)}[/]";

            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{glyph} {alias}  {type}");
        }
    }

    internal static Command BuildRegisterCommand(
        Func<OutputMode, ServiceProvider> serviceFactory,
        Func<bool>? interactiveTerminal = null)
    {
        var command = new Command("register", "Register a compatible ONNX Runtime GenAI model folder without copying its assets; not arbitrary model downloads");
        var pathArgument = new Argument<string>("path")
        {
            Description = "Compatible ONNX Runtime GenAI folder containing genai_config.json and its model assets.",
        };
        var modelIdArgument = new Argument<string>("model-id")
        {
            Description = "Canonical model ID in <name>:<version> form.",
        };
        var taskOption = new Option<string?>("--task")
        {
            Description = $"Required task metadata: {string.Join("|", RegistrationTaskChoices)}. Omit only to select in an interactive text terminal. Embeddings metadata does not enable 'foundry run' embeddings inference.",
            HelpName = "task",
        };
        taskOption.AcceptOnlyFromAmong(RegistrationTaskChoices.ToArray());
        var displayNameOption = new Option<string?>("--display-name")
        {
            Description = "Human-readable model name.",
            HelpName = "name",
        };
        var deviceOption = new Option<string?>("--device")
        {
            Description = "Optional device metadata (cpu|gpu|npu).",
            HelpName = "kind",
        };
        deviceOption.AcceptOnlyFromAmong(DeviceChoices.ToArray());
        var executionProviderOption = new Option<string?>("--execution-provider")
        {
            Description = "Optional ONNX Runtime execution provider metadata.",
            HelpName = "provider",
        };
        var contextLengthOption = new Option<int?>("--context-length")
        {
            Description = "Optional model context length in tokens.",
            HelpName = "tokens",
        };
        var supportsToolCallingOption = new Option<bool?>("--supports-tool-calling")
        {
            Description = "Tool-calling support metadata; true when passed without a value. Omit to answer an interactive text prompt; otherwise left unspecified.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var supportsReasoningOption = new Option<bool?>("--supports-reasoning")
        {
            Description = "Reasoning support metadata; true when passed without a value. Omit to answer an interactive text prompt; otherwise left unspecified.",
            Arity = ArgumentArity.ZeroOrOne,
        };

        command.Add(pathArgument);
        command.Add(modelIdArgument);
        command.Add(taskOption);
        command.Add(displayNameOption);
        command.Add(deviceOption);
        command.Add(executionProviderOption);
        command.Add(contextLengthOption);
        command.Add(supportsToolCallingOption);
        command.Add(supportsReasoningOption);
        command.SetAction((parseResult, cancellationToken) => RunRegisterAsync(
            parseResult,
            serviceFactory,
            pathArgument,
            modelIdArgument,
            taskOption,
            displayNameOption,
            deviceOption,
            executionProviderOption,
            contextLengthOption,
            supportsToolCallingOption,
            supportsReasoningOption,
            interactiveTerminal ?? IsInteractiveTerminal,
            cancellationToken));
        return command;
    }

    private static async Task<int> RunRegisterAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Argument<string> pathArgument,
        Argument<string> modelIdArgument,
        Option<string?> taskOption,
        Option<string?> displayNameOption,
        Option<string?> deviceOption,
        Option<string?> executionProviderOption,
        Option<int?> contextLengthOption,
        Option<bool?> supportsToolCallingOption,
        Option<bool?> supportsReasoningOption,
        Func<bool> interactiveTerminal,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        await using var sp = serviceFactory(outputMode);
        var contextLength = parseResult.GetValue(contextLengthOption);
        if (contextLength is <= 0)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "--context-length must be a positive integer.");
        }

        var modelPath = parseResult.GetValue(pathArgument)!;
        try
        {
            modelPath = Path.GetFullPath(modelPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FoundryException(ErrorCode.InvalidArgument, $"Invalid model directory '{modelPath}': {ex.Message}");
        }
        if (!Directory.Exists(modelPath))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Model directory '{modelPath}' does not exist.");
        }
        var configPath = Path.Combine(modelPath, "genai_config.json");
        if (!File.Exists(configPath))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Required model configuration '{configPath}' does not exist.");
        }

        var task = parseResult.GetValue(taskOption);
        if (string.IsNullOrWhiteSpace(task))
        {
            if (outputMode == OutputMode.Json || !interactiveTerminal())
            {
                throw new FoundryException(
                    ErrorCode.InvalidArgument,
                    "Option '--task' is required outside an interactive text terminal.",
                    hint: $"Choose one of: {string.Join(", ", RegistrationTaskChoices)}.");
            }
            task = await sp.GetRequiredService<IPromptService>().SelectAsync(
                "Select the model task:", RegistrationTaskChoices, cancellationToken).ConfigureAwait(false);
        }

        var supportsToolCalling = parseResult.GetValue(supportsToolCallingOption);
        var supportsReasoning = parseResult.GetValue(supportsReasoningOption);
        if (outputMode != OutputMode.Json && interactiveTerminal() &&
            (supportsToolCalling is null || supportsReasoning is null))
        {
            var prompts = sp.GetRequiredService<IPromptService>();
            supportsToolCalling ??= await prompts.SelectAsync<string>(
                "Does the model support tool calling?", ["No", "Yes"], cancellationToken).ConfigureAwait(false) == "Yes";
            supportsReasoning ??= await prompts.SelectAsync<string>(
                "Does the model support reasoning?", ["No", "Yes"], cancellationToken).ConfigureAwait(false) == "Yes";
        }

        var metadata = new ModelRegistrationMetadata(
            task,
            parseResult.GetValue(displayNameOption),
            parseResult.GetValue(deviceOption)?.ToUpperInvariant(),
            parseResult.GetValue(executionProviderOption),
            contextLength,
            supportsToolCalling,
            supportsReasoning);
        var registered = await sp.GetRequiredService<IModelCatalogService>().RegisterAsync(
            modelPath,
            parseResult.GetValue(modelIdArgument)!,
            metadata,
            cancellationToken).ConfigureAwait(false);
        var nextCommand = task switch
        {
            "embeddings" => $"foundry model info {registered.Id}",
            "automatic-speech-recognition" => $"foundry transcribe --model {registered.Id}",
            "ranking" => $"foundry rank {registered.Id} --question \"Best response?\" --answer \"First\" --answer \"Second\"",
            "decision" => $"foundry decide {registered.Id} --noul \"decision=Should this proceed?\"",
            _ => $"foundry run {registered.Id}",
        };
        var renderer = sp.GetRequiredService<IOutputRenderer>();
        if (outputMode == OutputMode.Json)
        {
            renderer.RenderJson(new ModelRegistrationResponse
            {
                Id = registered.Id,
                Alias = registered.Alias,
                Folder = modelPath,
                Task = task,
                NextCommand = nextCommand,
            }, ModelRegistrationJsonContext.Default.ModelRegistrationResponse);
        }
        else
        {
            renderer.RenderSuccess("Registered local model.");
            renderer.RenderInfo($"ID: {registered.Id}");
            renderer.RenderInfo($"Alias: {registered.Alias}");
            renderer.RenderInfo($"Folder: {modelPath}");
            renderer.RenderInfo($"Task: {task}");
            renderer.RenderInfo("Files were not copied; the original folder is retained and must remain available.");
            renderer.RenderInfo($"Next: {nextCommand}");
        }
        return 0;
    }

    private static bool IsInteractiveTerminal() => !Console.IsInputRedirected && !Console.IsOutputRedirected;

    internal static Command BuildUnregisterCommand(
        Func<OutputMode, ServiceProvider> serviceFactory,
        Func<bool>? interactiveTerminal = null)
    {
        var command = new Command("unregister", "Remove local registrations, preserving all files; an alias removes all matching IDs, an exact ID removes only that registration");
        var modelArgument = new Argument<string>("model")
        {
            Description = "Local alias (all registered versions/variants) or exact canonical ID (one registration). Bulk removal is not atomic; failures report confirmed progress. Files are preserved.",
        };
        var yesOption = new Option<bool>("--yes", "-y")
        {
            Description = "Confirm removing multiple registrations. Required for multi-ID aliases in scripts, JSON, or noninteractive terminals.",
        };
        command.Add(modelArgument);
        command.Add(yesOption);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var outputMode = parseResult.GetValue(Program.OutputOption);
            var aliasOrId = parseResult.GetValue(modelArgument)!;
            await using var sp = serviceFactory(outputMode);
            var catalog = sp.GetRequiredService<IModelCatalogService>();
            var renderer = sp.GetRequiredService<IOutputRenderer>();
            var variants = await catalog.ListVariantsAsync(includeCachePath: false, cancellationToken: cancellationToken).ConfigureAwait(false);
            var registrations = variants.Where(model => model.Source == "Local").ToArray();
            var exactMatch = registrations.FirstOrDefault(model =>
                string.Equals(model.VariantId, aliasOrId, StringComparison.Ordinal));
            var ids = exactMatch is not null
                ? new[] { exactMatch.VariantId }
                : registrations.Where(model => string.Equals(model.Alias, aliasOrId, StringComparison.OrdinalIgnoreCase))
                    .Select(model => model.VariantId).Distinct(StringComparer.Ordinal)
                    .OrderBy(id => id, StringComparer.Ordinal).ToArray();
            if (ids.Length == 0)
            {
                throw new FoundryException(ErrorCode.ModelNotFound,
                    $"No local registration matches '{aliasOrId}'.",
                    hint: "Pass a registered local alias or exact canonical model ID.");
            }
            if (ids.Length > 1 && !parseResult.GetValue(yesOption))
            {
                var matches = string.Join(", ", ids);
                if (outputMode == OutputMode.Json || !(interactiveTerminal ?? IsInteractiveTerminal)())
                {
                    throw new FoundryException(ErrorCode.InvalidArgument,
                        $"Alias '{aliasOrId}' matches multiple local registrations: {matches}.",
                        hint: "Pass --yes to remove all listed registrations, or pass an exact canonical model ID to remove only one. Files are preserved.");
                }
                renderer.RenderInfo($"Local registrations to remove: {matches}");
                if (!await sp.GetRequiredService<IPromptService>().ConfirmAsync(
                    "Remove all listed registrations? Model files will be preserved.", cancellationToken).ConfigureAwait(false))
                {
                    renderer.RenderInfo("Unregistration cancelled; no registrations were removed.");
                    return 0;
                }
            }
            if (ids.Length > 1)
            {
                var loaded = await catalog.ListLoadedAsync(cancellationToken).ConfigureAwait(false);
                var loadedIds = loaded.Where(model => model.Source == "Local")
                    .Select(model => model.Id).ToHashSet(StringComparer.Ordinal);
                var blockedIds = ids.Where(loadedIds.Contains).ToArray();
                if (blockedIds.Length > 0)
                {
                    throw new FoundryException(ErrorCode.InvalidArgument,
                        $"Cannot remove alias '{aliasOrId}': these local registrations are loaded: {string.Join(", ", blockedIds)}. No registrations were removed.",
                        "Use 'foundry model unload <exact-id>' for each loaded registration, then retry. " +
                        "If a Public/Local name conflict blocks unloading, use 'foundry server stop' (this interrupts other active sessions). Model files are preserved.");
                }
            }
            var removedIds = new List<string>();
            foreach (var id in ids)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await catalog.UnregisterAsync(id, cancellationToken).ConfigureAwait(false);
                    removedIds.Add(id);
                }
                catch (Exception exception)
                {
                    var error = ErrorClassifier.Classify(exception);
                    var notAttemptedIds = ids.Skip(removedIds.Count + 1).ToArray();
                    var recovery = "Check 'foundry model list --variants' before retrying the failed ID; its removal was not confirmed. " +
                        "Retry remaining registrations by exact ID. Model files and original folders were preserved.";
                    var hint = string.IsNullOrWhiteSpace(error.Hint) ? recovery : $"{error.Hint} {recovery}";
                    if (outputMode == OutputMode.Json)
                    {
                        renderer.RenderJson(new ModelUnregistrationFailureResponse
                        {
                            RemovedIds = removedIds,
                            FailedId = id,
                            NotAttemptedIds = notAttemptedIds,
                            Error = new ModelUnregistrationError
                            {
                                Code = error.ErrorCode.ToWireString(),
                                Message = error.Message,
                                Hint = hint,
                            },
                        }, ModelRegistrationJsonContext.Default.ModelUnregistrationFailureResponse);
                    }
                    else
                    {
                        renderer.RenderWarning("Unregistration did not complete; registrations are removed one at a time.");
                        renderer.RenderInfo($"Removed registration IDs: {(removedIds.Count == 0 ? "none" : string.Join(", ", removedIds))}");
                        renderer.RenderInfo($"Failed registration ID: {id} (removal not confirmed).");
                        renderer.RenderInfo($"Not attempted: {(notAttemptedIds.Length == 0 ? "none" : string.Join(", ", notAttemptedIds))}");
                        renderer.RenderError(error);
                        renderer.RenderInfo(hint);
                    }
                    return error.ExitCode;
                }
            }
            if (outputMode == OutputMode.Json)
            {
                renderer.RenderJson(new ModelUnregistrationResponse { RemovedIds = ids },
                    ModelRegistrationJsonContext.Default.ModelUnregistrationResponse);
            }
            else
            {
                renderer.RenderSuccess($"Removed registration IDs: {string.Join(", ", ids)}.");
                renderer.RenderInfo("Model files and original folders were preserved.");
            }
            return 0;
        });
        return command;
    }

    internal static Command BuildDownloadCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("download", "Download a model or variant into the local cache");

        var modelArgument = new Argument<string?>("model")
        {
            Description = "Model alias, variant id, or model id. If omitted, an interactive picker launches.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var forceOption = new Option<bool>("--force", "-f")
        {
            Description = "Re-download even if the model is already in the local cache.",
        };

        command.Add(modelArgument);
        command.Add(forceOption);

        command.SetAction((parseResult, cancellationToken) => RunDownloadAsync(
            parseResult,
            serviceFactory,
            modelArgument,
            forceOption,
            cancellationToken));

        return command;
    }

    private static async Task<int> RunDownloadAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Argument<string?> modelArgument,
        Option<bool> forceOption,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var requested = parseResult.GetValue(modelArgument);
        var force = parseResult.GetValue(forceOption);

        await using var sp = serviceFactory(outputMode);
        var catalog = sp.GetRequiredService<IModelCatalogService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();

        if (string.IsNullOrWhiteSpace(requested))
        {
            // JSON mode is non-interactive by contract — fail fast with the
            // canonical "invalid args" envelope rather than blocking on stdin.
            if (outputMode == OutputMode.Json)
            {
                throw new FoundryException(
                    ErrorCode.InvalidArgument,
                    "Argument '<model>' is required in --output json mode.",
                    hint: "Pass a model alias explicitly, e.g. 'foundry model download phi-4-mini'.");
            }

            var prompts = sp.GetRequiredService<IPromptService>();
            var picked = await PickVariantAsync(catalog, prompts, "Select a variant to download:", cancellationToken).ConfigureAwait(false);
            requested = picked;
        }

        // Resolve up-front so an unknown alias produces a clean
        // ModelNotFoundException (exit 3) instead of bubbling a raw SDK
        // failure from the download path. Fuzzy-suggestion ladder lives in
        // ModelResolution.ResolveOrSuggestAsync. We forward
        // detail.Id (canonical variant id) to subsequent SDK calls — matches
        // exactly what the catalog resolved, regardless of whether the user
        // typed an alias, a bare variant name, or a versioned variant id.
        var detail = await ModelResolution.ResolveOrSuggestAsync(
            catalog,
            sp.GetRequiredService<IPromptService>(),
            outputMode,
            requested,
            cancellationToken).ConfigureAwait(false);

        if (detail.Source == "Local")
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Local model '{detail.Id}' is registered from a local folder and cannot be downloaded.",
                hint: $"Use foundry model unregister \"{detail.Id}\" to remove the local registration; this does not delete the model folder.");
        }

        if (detail.Cached && !force)
        {
            renderer.RenderInfo($"Model '{detail.Id}' is already cached. Use --force to download it again.");
            return 0;
        }

        // FileSizeMb is best-effort: when null we still drive the reporter,
        // but the byte-aware columns (size/speed/ETA) collapse to a plain
        // percentage display.
        var totalBytes = detail.FileSizeMb is > 0
            ? (long?)detail.FileSizeMb!.Value * 1024L * 1024L
            : null;

        // Always target the resolved variant id (detail.Id) — gives the user
        // deterministic behaviour when they pass an alias OR a variant id, and
        // lines the progress widget header up with what we actually downloaded.
        var progressReporter = sp.GetRequiredService<IModelDownloadProgressReporter>();
        await progressReporter.TrackAsync(
            detail.Id,
            totalBytes,
            progress => catalog.DownloadAsync(detail.Id, progress, force, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        renderer.RenderSuccess($"Downloaded '{detail.Id}' to the local cache.");
        return 0;
    }

    /// <summary>
    /// Drives a variant-level picker for <c>model download</c> / <c>model load</c>:
    /// lists every device-optimized variant in the catalog (one row per
    /// variant), ordered Loaded → Cached → Available, and returns the chosen
    /// variant id. <paramref name="title"/> distinguishes the call site
    /// (download vs load) in the prompt header. Throws when the terminal is
    /// non-interactive — a clean "argument required" error is required
    /// rather than a stdin block.
    /// </summary>
    internal static async Task<string> PickVariantAsync(
        IModelCatalogService catalog,
        IPromptService prompts,
        string title,
        CancellationToken cancellationToken,
        Func<ModelVariantRow, bool>? filter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var variants = await catalog.ListVariantsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (filter is not null)
        {
            variants = variants.Where(filter).ToArray();
        }
        if (variants.Count == 0)
        {
            throw new FoundryException(
                ErrorCode.ModelNotFound,
                "No models are available in the catalog.",
                hint: "Check your network connection and try again.");
        }

        IReadOnlyList<ModelListItem> loaded;
        try
        {
            loaded = await catalog.ListLoadedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Daemon not running is the common case for a fresh shell — picker
            // still works, just without the [Loaded] sort bump.
            loaded = Array.Empty<ModelListItem>();
        }

        var loadedIds = new HashSet<string>(loaded.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);

        // Variant ids vary wildly in length (qwen2.5-coder-7b-instruct-trtrtx-gpu
        // is 36 chars; phi-4-cpu is 9). Pre-compute per-column widths from the
        // actual data so the picker columns line up regardless of catalog mix.
        var aliasWidth = variants.Max(v => v.Alias.Length);
        var variantWidth = variants.Max(v => v.VariantName.Length);
        var widths = new VariantPickerLayout(aliasWidth, variantWidth);

        // We intentionally include cached/loaded variants too — users may want
        // to switch which device-optimized variant they're using, and --force
        // re-download is handled inside DownloadAsync(force: true). For load,
        // selecting an already-loaded variant just exercises the SDK's
        // idempotent LoadAsync no-op path.
        var entries = variants
            .Select(v => new VariantPickerEntry(v, StatusFor(v, loadedIds), widths))
            .OrderBy(e => (int)e.Status)
            .ThenBy(e => e.Row.Alias, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Row.VariantId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        VariantPickerEntry choice;
        try
        {
            choice = await prompts.SelectAsync(title, entries, cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException ex)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "Argument '<model>' is required in non-interactive mode.",
                hint: "Run 'foundry model list --variants' to see available variants, then pass one explicitly.",
                innerException: ex);
        }

        return choice.Row.VariantId;
    }

    private static PickerStatus StatusFor(ModelVariantRow row, HashSet<string> loadedIds) =>
        loadedIds.Contains(row.VariantId) ? PickerStatus.Loaded
        : row.Cached ? PickerStatus.Cached
        : PickerStatus.Available;

    /// <summary>Pre-computed column widths shared across one picker invocation
    /// so every row's <see cref="VariantPickerEntry.ToMarkup"/> aligns with
    /// every other row, regardless of the longest alias / variant name in
    /// the catalog.</summary>
    internal sealed record VariantPickerLayout(int AliasWidth, int VariantWidth);

    /// <summary>
    /// Picker wrapper for <c>model download</c>: per-variant row with
    /// status glyph, alias, variant name, device, and size. Implements
    /// <see cref="IPickerLabel"/> so the Spectre renderer gets pre-escaped
    /// markup; <c>ToString</c> is the test-friendly fallback that returns
    /// the variant id (the value the picker resolves to).
    /// </summary>
    internal sealed class VariantPickerEntry : IPickerLabel
    {
        // Status-line palette — kept in sync with TextRenderer constants.
        private const string SuccessHex = "#16A34A";
        private const string MutedHex = "#6B7280";

        public ModelVariantRow Row { get; }
        public PickerStatus Status { get; }
        public VariantPickerLayout Widths { get; }

        public VariantPickerEntry(ModelVariantRow row, PickerStatus status, VariantPickerLayout widths)
        {
            ArgumentNullException.ThrowIfNull(row);
            ArgumentNullException.ThrowIfNull(widths);
            Row = row;
            Status = status;
            Widths = widths;
        }

        public override string ToString() => Row.VariantId;

        public string ToMarkup()
        {
            var glyph = Status switch
            {
                PickerStatus.Loaded => $"[{SuccessHex}]●[/]",
                PickerStatus.Cached => $"[{MutedHex}]○[/]",
                _ => " ",
            };

            // Pad to the data-driven widths computed for this picker
            // invocation. This keeps the four columns aligned even when one
            // variant id is much longer than the others.
            var alias = Markup.Escape(Row.Alias).PadRight(Widths.AliasWidth);
            var variant = Markup.Escape(Row.VariantName).PadRight(Widths.VariantWidth);
            var device = ModelDisplay.FormatDevice(Row.Device).PadRight(3);
            var size = ModelDisplay.FormatSize(Row.FileSizeMb);

            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{glyph} {alias}  [{MutedHex}]{variant}  {device}  {size}[/]");
        }
    }

    // ---- model load / model unload --------------------------------

    internal static Command BuildLoadCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("load", "Load a downloaded model into the local daemon");

        var modelArgument = new Argument<string?>("model")
        {
            Description = "Model alias, variant id, or model id. If omitted, an interactive picker launches.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        command.Add(modelArgument);

        command.SetAction((parseResult, cancellationToken) => RunLoadAsync(
            parseResult,
            serviceFactory,
            modelArgument,
            cancellationToken));

        return command;
    }

    private static async Task<int> RunLoadAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Argument<string?> modelArgument,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var requested = parseResult.GetValue(modelArgument);

        await using var sp = serviceFactory(outputMode);
        var catalog = sp.GetRequiredService<IModelCatalogService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();

        if (string.IsNullOrWhiteSpace(requested))
        {
            if (outputMode == OutputMode.Json)
            {
                throw new FoundryException(
                    ErrorCode.InvalidArgument,
                    "Argument '<model>' is required in --output json mode.",
                    hint: "Pass a model alias explicitly, e.g. 'foundry model load phi-4-mini'.");
            }

            var prompts = sp.GetRequiredService<IPromptService>();
            // Variant-level picker (mirrors `model download`) — load is a
            // per-variant operation, so picking by alias would obscure which
            // device-optimised build we're about to load.
            requested = await PickVariantAsync(catalog, prompts, "Select a variant to load:", cancellationToken).ConfigureAwait(false);
        }

        // Fuzzy-aware resolution mirrors info / download — gives the user a
        // friendly "Did you mean…?" path before bubbling MODEL_NOT_FOUND.
        // detail.Id is the canonical variant id we forward to SDK calls below.
        var detail = await ModelResolution.ResolveOrSuggestAsync(
            catalog,
            sp.GetRequiredService<IPromptService>(),
            outputMode,
            requested,
            cancellationToken).ConfigureAwait(false);

        // NOTE: an earlier iteration called for an estimated-RAM vs
        // available-memory probe with an "Continue anyway?" prompt above 80%.
        // Deferred per user direction — the system-memory plumbing isn't
        // landed yet and we don't want a partial gate here. Re-introduce when
        // diagnostics provides IPlatformService.GetMemoryInfo.

        // Skip the download progress bar when the resolved variant is
        // already on disk. After the daemon-side ModelMapper fix,
        // `detail.Cached` reflects the real on-disk state of the variant
        // we'll actually load (not the stale 6-hour SDK snapshot), so a
        // direct check is sufficient — no CLI cross-check needed.
        if (!detail.Cached)
        {
            // The download progress reporter prints its own "■ Downloading
            // model (X, Size)" header — no preamble line needed here.
            var totalBytes = detail.FileSizeMb is > 0
                ? (long?)detail.FileSizeMb!.Value * 1024L * 1024L
                : null;

            var progressReporter = sp.GetRequiredService<IModelDownloadProgressReporter>();
            await progressReporter.TrackAsync(
                detail.Id,
                totalBytes,
                progress => catalog.DownloadAsync(detail.Id, progress, force: false, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        // Mirror the download header so load gets the same visual language.
        // Size is informational here (the artefact is already on disk) and is
        // omitted when the catalog doesn't report one — matches the download
        // header's "no size suffix" behaviour to avoid showing "(id, —)".
        var loadSizeSuffix = detail.FileSizeMb is > 0
            ? ModelDisplay.FormatSize(detail.FileSizeMb)
            : null;
        renderer.RenderActionHeader("Loading", detail.Id, loadSizeSuffix);

        // SDK's IModel.LoadAsync is idempotent — already-loaded is a no-op,
        // so we don't pre-check IsLoadedAsync. Failures (insufficient memory,
        // EP missing, …) bubble as FoundryLocalException → ErrorClassifier.
        // Always target detail.Id (resolved variant) so the alias-vs-variant-id
        // input form doesn't change which variant ends up loaded.
        await catalog.LoadAsync(detail.Id, cancellationToken).ConfigureAwait(false);

        // Surface the resolved alias + device alongside the variant id so
        // users running `model load qwen2.5` immediately see which
        // device-optimised build ended up in memory (CPU/GPU/NPU).
        var deviceLabel = ModelDisplay.FormatDevice(detail.Device);
        renderer.RenderSuccess(
            $"Loaded '{detail.Alias}' ({deviceLabel} variant '{detail.Id}') into memory.");
        return 0;
    }

    internal static Command BuildUnloadCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("unload", "Unload a model from memory in the running daemon");

        var modelArgument = new Argument<string?>("model")
        {
            Description = "Model alias, variant id, or model id. If omitted, an interactive picker launches over loaded models.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        command.Add(modelArgument);

        command.SetAction((parseResult, cancellationToken) => RunUnloadAsync(
            parseResult,
            serviceFactory,
            modelArgument,
            cancellationToken));

        return command;
    }

    private static async Task<int> RunUnloadAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Argument<string?> modelArgument,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var requested = parseResult.GetValue(modelArgument);

        await using var sp = serviceFactory(outputMode);
        var catalog = sp.GetRequiredService<IModelCatalogService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();

        // Picker path: short-circuits the resolver because we already have
        // the exact loaded variant id from the SDK. Routing through
        // ResolveOrSuggestAsync would re-translate via the alias, and the
        // alias's "default" variant may differ from the one actually loaded.
        if (string.IsNullOrWhiteSpace(requested))
        {
            if (outputMode == OutputMode.Json)
            {
                throw new FoundryException(
                    ErrorCode.InvalidArgument,
                    "Argument '<model>' is required in --output json mode.",
                    hint: "Pass a model alias explicitly, e.g. 'foundry model unload phi-4-mini'.");
            }

            var prompts = sp.GetRequiredService<IPromptService>();
            var pickedId = await PickLoadedVariantIdAsync(catalog, prompts, cancellationToken).ConfigureAwait(false);
            if (pickedId is null)
            {
                // No loaded models is not an error — render a friendly note
                // and exit cleanly so a polling script doesn't have to special-
                // case "nothing to do".
                renderer.RenderInfo("No models are currently loaded.");
                return 0;
            }

            await catalog.UnloadAsync(pickedId, cancellationToken).ConfigureAwait(false);
            renderer.RenderSuccess($"Unloaded '{pickedId}' from memory.");
            return 0;
        }

        // Typed-arg path: prefer a currently-loaded variant whose alias or
        // variant id matches the user's input. Falls back to the default
        // resolver (which may pick a non-loaded variant — that's fine, the
        // SDK's UnloadAsync is idempotent and a no-op on already-unloaded).
        var loadedTarget = await TryFindLoadedTargetAsync(catalog, requested, cancellationToken).ConfigureAwait(false);
        if (loadedTarget is not null)
        {
            await catalog.UnloadAsync(loadedTarget, cancellationToken).ConfigureAwait(false);
            renderer.RenderSuccess($"Unloaded '{loadedTarget}' from memory.");
            return 0;
        }

        // No loaded variant matched; resolve through the standard ladder so
        // unknown aliases still get fuzzy "did you mean?" suggestions.
        var detail = await ModelResolution.ResolveOrSuggestAsync(
            catalog,
            sp.GetRequiredService<IPromptService>(),
            outputMode,
            requested,
            cancellationToken).ConfigureAwait(false);

        await catalog.UnloadAsync(detail.Id, cancellationToken).ConfigureAwait(false);
        renderer.RenderSuccess($"Unloaded '{detail.Id}' from memory.");
        return 0;
    }

    /// <summary>
    /// Finds a currently-loaded variant whose alias or variant id matches
    /// <paramref name="requested"/> (case-insensitive). Used by
    /// <c>model unload</c> so aliases resolve to the loaded variant rather
    /// than the SDK's default variant.
    /// <para>
    /// Resolution order is deterministic so the picker can't unload an
    /// unintended variant when several are loaded for the same alias
    /// (e.g. CPU + GPU): exact <c>Id</c> match wins; otherwise alias matches
    /// are tie-broken by device preference (GPU &gt; NPU &gt; CPU &gt;
    /// Unknown), then by ordinal id for stability.
    /// </para>
    /// Returns <c>null</c> when nothing is loaded or nothing matches;
    /// <c>ListLoadedAsync</c> failures (e.g. the daemon being down) are
    /// swallowed so the caller can fall back to the idempotent unload path
    /// rather than surfacing a transient runtime error for a no-op request.
    /// </summary>
    private static async Task<string?> TryFindLoadedTargetAsync(
        IModelCatalogService catalog,
        string requested,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ModelListItem> loaded;
        try
        {
            loaded = await catalog.ListLoadedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }

        // Pass 1: exact variant-id match — unambiguous, always wins.
        foreach (var m in loaded)
        {
            if (string.Equals(m.Id, requested, StringComparison.OrdinalIgnoreCase))
            {
                return m.Id;
            }
        }

        // Pass 2: alias match with deterministic tie-break. Sorting candidates
        // (rather than picking the first one that walks past) means catalog
        // ordering can't sneak in a CPU result when a GPU variant is also
        // loaded.
        ModelListItem? best = null;
        foreach (var m in loaded)
        {
            if (!string.Equals(m.Alias, requested, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (best is null || CompareUnloadPreference(m, best) < 0)
            {
                best = m;
            }
        }
        return best?.Id;
    }

    /// <summary>
    /// Lower value wins. Prefers GPU &gt; NPU &gt; CPU &gt; Unknown; ties
    /// fall back to ordinal id comparison so the order is stable across runs.
    /// </summary>
    private static int CompareUnloadPreference(ModelListItem a, ModelListItem b)
    {
        var byDevice = DeviceRank(a.Device).CompareTo(DeviceRank(b.Device));
        return byDevice != 0
            ? byDevice
            : string.Compare(a.Id, b.Id, StringComparison.Ordinal);
    }

    private static int DeviceRank(DeviceKind device) => device switch
    {
        DeviceKind.Gpu => 0,
        DeviceKind.Npu => 1,
        DeviceKind.Cpu => 2,
        _ => 3,
    };

    /// <summary>
    /// Picker for <c>model unload</c>: scoped to currently-loaded variants.
    /// Returns the loaded variant id (not alias) so the
    /// caller can unload the exact variant the SDK reported as loaded —
    /// alias-based resolution can otherwise pick a different cached variant.
    /// Returns <c>null</c> when no models are loaded so the caller can render
    /// a friendly "nothing to do" note instead of throwing.
    /// </summary>
    internal static async Task<string?> PickLoadedVariantIdAsync(
        IModelCatalogService catalog,
        IPromptService prompts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(prompts);

        var loaded = await catalog.ListLoadedAsync(cancellationToken).ConfigureAwait(false);
        if (loaded.Count == 0)
        {
            return null;
        }

        // Use LoadedVariantPickerEntry (not ModelPickerEntry) so the user
        // can disambiguate when the same alias has multiple loaded variants
        // (e.g. CPU + GPU): the row shows alias + variant id so the picker
        // never collapses two distinct loaded entries to the same label.
        var ordered = loaded
            .Select(m => new LoadedVariantPickerEntry(m))
            .OrderBy(e => e.Item.Alias, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Item.Id, StringComparer.Ordinal)
            .ToArray();

        LoadedVariantPickerEntry choice;
        try
        {
            choice = await prompts.SelectAsync("Select a model to unload:", ordered, cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException ex)
        {
            // Mirrors PickModelAliasAsync — Spectre throws when stdin/stdout
            // isn't a TTY (CI, piped). Translate to the canonical
            // "argument required" error so script authors get a clean signal.
            // Hint points at `model load` rather than `list --cached` because
            // unload only acts on loaded models, not merely cached ones.
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "Argument '<model>' is required in non-interactive mode.",
                hint: "Load a model first with 'foundry model load <model>', then pass its alias to unload.",
                innerException: ex);
        }
        return choice.Item.Id;
    }

    /// <summary>
    /// Picker row for <c>model unload</c>: renders the alias plus the
    /// canonical variant id so two loaded variants of the same alias
    /// (e.g. <c>phi-4-mini</c> on CPU and GPU) are visually distinct.
    /// </summary>
    internal sealed class LoadedVariantPickerEntry : IPickerLabel
    {
        private const string SuccessHex = "#16A34A";
        private const string MutedHex = "#6B7280";

        public ModelListItem Item { get; }

        public LoadedVariantPickerEntry(ModelListItem item)
        {
            Item = item;
        }

        public override string ToString() => $"{Item.Alias} ({Item.Id})";

        public string ToMarkup()
        {
            // Filled green dot mirrors the loaded glyph in ModelPickerEntry
            // so the visual language stays consistent across pickers.
            var alias = Markup.Escape(Item.Alias).PadRight(28);
            var id = $"[{MutedHex}]{Markup.Escape(Item.Id)}[/]";
            return $"[{SuccessHex}]●[/] {alias}  {id}";
        }
    }
}
