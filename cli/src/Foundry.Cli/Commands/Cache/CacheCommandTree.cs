// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using Foundry.Cli.Commands.Models;
using Foundry.Core.Config;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Core.Text;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Cli.Commands.Cache;

internal static class CacheCommandTree
{
    private const int FuzzyMaxDistance = 3;

    public static Command Build(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        ArgumentNullException.ThrowIfNull(serviceFactory);

        var command = new Command("cache", "Inspect models available on disk and manage downloaded cache entries");
        command.SetAction(parseResult =>
        {
            var outputMode = parseResult.GetValue(Program.OutputOption);
            using var sp = serviceFactory(outputMode);
            sp.GetRequiredService<IOutputRenderer>().RenderInfo("Use 'foundry cache --help' to see cache commands.");
            return 0;
        });

        command.Add(BuildListCommand(serviceFactory));
        command.Add(BuildLocationCommand(serviceFactory));
        command.Add(BuildCdCommand(serviceFactory));
        command.Add(BuildRemoveCommand(serviceFactory));
        return command;
    }

    private static Command BuildListCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("list", "List cached models and variants")
        {
            Aliases = { "ls" },
        };

        var deviceOption = new Option<string?>("--device")
        {
            Description = "Filter by device kind (cpu|gpu|npu).",
            HelpName = "kind",
        };
        deviceOption.AcceptOnlyFromAmong(ModelCommandTree.DeviceChoices.ToArray());

        var typeOption = new Option<string?>("--type")
        {
            Description = "Filter by model task (chat|speech|embedding).",
            HelpName = "task",
        };
        typeOption.AcceptOnlyFromAmong(ModelCommandTree.TypeChoices.ToArray());

        var searchOption = new Option<string?>("--search")
        {
            Description = "Substring match against alias, display name, model id, variant, or execution provider.",
            HelpName = "query",
        };

        var limitOption = new Option<int?>("--limit")
        {
            Description = "Limit the number of rows in the output (must be > 0).",
            HelpName = "n",
        };

        var variantsOption = new Option<bool>("--variants")
        {
            Description = "Show one row per cached device-optimized variant.",
        };

        command.Add(deviceOption);
        command.Add(typeOption);
        command.Add(searchOption);
        command.Add(limitOption);
        command.Add(variantsOption);

        command.SetAction((parseResult, ct) => RunListAsync(
            parseResult,
            serviceFactory,
            deviceOption,
            typeOption,
            searchOption,
            limitOption,
            variantsOption,
            ct));
        return command;
    }

    private static async Task<int> RunListAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Option<string?> deviceOption,
        Option<string?> typeOption,
        Option<string?> searchOption,
        Option<int?> limitOption,
        Option<bool> variantsOption,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var device = ModelCommandTree.ParseDevice(parseResult.GetValue(deviceOption));
        var type = ModelCommandTree.ParseType(parseResult.GetValue(typeOption));
        var search = parseResult.GetValue(searchOption);
        var limit = parseResult.GetValue(limitOption);
        var verbose = parseResult.GetValue(Program.VerboseOption);
        var variants = parseResult.GetValue(variantsOption);

        if (limit is <= 0)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "--limit must be a positive integer.",
                hint: "Try '--limit 10'.");
        }

        await using var sp = serviceFactory(outputMode);
        var catalog = sp.GetRequiredService<IModelCatalogService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();
        var server = sp.GetRequiredService<IServerService>();
        var serverStatus = await server.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        var loaded = serverStatus.Running
            ? await catalog.ListLoadedAsync(cancellationToken).ConfigureAwait(false)
            : Array.Empty<ModelListItem>();
        var loadedKeys = serverStatus.Running ? ModelCommandTree.BuildLoadedKeySet(loaded) : null;
        var loadedIds = serverStatus.Running ? ModelCommandTree.BuildLoadedIdSet(loaded) : null;

        if (variants)
        {
            var allVariants = await catalog.ListVariantsAsync(includeCachePath: verbose, cancellationToken: cancellationToken).ConfigureAwait(false);
            IReadOnlyList<ModelVariantRow> filteredVariants = ModelCommandTree.ApplyVariantFilters(
                    allVariants,
                    device,
                    type,
                    search,
                    outputMode == OutputMode.Json ? limit : null,
                    cachedOnly: true)
                .Select(v => WithLoaded(v, loadedIds?.Contains(v.VariantId)))
                .ToList();

            // Surface loaded variants at the top of the cached view — mirrors
            // the default cache-list ordering. JSON preserves filter order so
            // scripted consumers stay stable.
            if (outputMode != OutputMode.Json)
            {
                filteredVariants = ModelCommandTree.SortVariantsByStatus(filteredVariants, loadedIds);
                filteredVariants = ModelCommandTree.ApplyLimit(filteredVariants, limit);
            }

            if (outputMode == OutputMode.Json)
            {
                renderer.RenderJson(
                    new CacheVariantListResponse { Variants = filteredVariants },
                    CacheCommandsJsonContext.Default.CacheVariantListResponse);
            }
            else if (filteredVariants.Count == 0)
            {
                renderer.RenderInfo("No cached variants matched.");
            }
            else
            {
                renderer.RenderTable(filteredVariants, VariantColumnsFor(verbose));
            }
            return 0;
        }

        var cached = await catalog.ListCachedAsync(includeCachePath: verbose, cancellationToken: cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ModelListItem> filtered = ModelCommandTree.ApplyFilters(cached, device, type, search, outputMode == OutputMode.Json ? limit : null)
            .Select(m => WithLoaded(m, loadedKeys is null ? null : loadedKeys.Contains(m.Alias) || loadedKeys.Contains(m.Id)))
            .ToList();

        // Surface loaded rows at the top — they're the actively in-use
        // entries the user most often acts on (e.g. `model unload`). Stable
        // sort preserves catalog order within each band. JSON output keeps
        // the original order so scripts depending on `cached` keep working.
        if (outputMode != OutputMode.Json)
        {
            filtered = filtered
                .Select((item, index) => (item, index))
                .OrderByDescending(t => t.item.Loaded == true)
                .ThenBy(t => t.index)
                .Select(t => t.item)
                .ToList();
            filtered = ModelCommandTree.ApplyLimit(filtered, limit);
        }

        if (outputMode == OutputMode.Json)
        {
            renderer.RenderJson(new CacheListResponse { Models = filtered }, CacheCommandsJsonContext.Default.CacheListResponse);
        }
        else if (filtered.Count == 0)
        {
            renderer.RenderInfo("No cached models matched.");
        }
        else
        {
            renderer.RenderTable(filtered, ColumnsFor(verbose));
        }
        return 0;
    }

    private static readonly IReadOnlyList<TableColumn<ModelListItem>> CacheColumns = new[]
    {
        new TableColumn<ModelListItem>("Alias", m => m.Alias),
        new TableColumn<ModelListItem>("Source", m => m.Source),
        new TableColumn<ModelListItem>("Size", m => ModelDisplay.FormatSize(m.FileSizeMb)),
        new TableColumn<ModelListItem>("Device", m => ModelDisplay.FormatDevice(m.Device)),
        new TableColumn<ModelListItem>("Loaded", m => ModelDisplay.StatusGlyphFor(m.Loaded), m => ModelDisplay.StatusStyleFor(m.Loaded)),
    };

    private static readonly IReadOnlyList<TableColumn<ModelListItem>> VerboseCacheColumns = new[]
    {
        new TableColumn<ModelListItem>("Path", m => m.CachePath ?? "—"),
    };

    private static IReadOnlyList<TableColumn<ModelListItem>> ColumnsFor(bool verbose)
    {
        if (!verbose)
        {
            return CacheColumns;
        }

        var columns = new List<TableColumn<ModelListItem>>(CacheColumns.Count + VerboseCacheColumns.Count);
        columns.AddRange(CacheColumns);
        columns.AddRange(VerboseCacheColumns);
        return columns;
    }

    private static readonly IReadOnlyList<TableColumn<ModelVariantRow>> CacheVariantColumns = new[]
    {
        new TableColumn<ModelVariantRow>("Alias", v => v.Alias),
        new TableColumn<ModelVariantRow>("Source", v => v.Source),
        new TableColumn<ModelVariantRow>("Variant", v => v.VariantName),
        new TableColumn<ModelVariantRow>("Type", v => ModelDisplay.FormatType(v.Type)),
        new TableColumn<ModelVariantRow>("Device", v => ModelDisplay.FormatDevice(v.Device)),
        new TableColumn<ModelVariantRow>("Execution Provider", v => v.ExecutionProvider ?? "—"),
        new TableColumn<ModelVariantRow>("Size", v => ModelDisplay.FormatSize(v.FileSizeMb)),
        new TableColumn<ModelVariantRow>("Loaded", v => ModelDisplay.StatusGlyphFor(v.Loaded), v => ModelDisplay.StatusStyleFor(v.Loaded)),
    };

    private static readonly IReadOnlyList<TableColumn<ModelVariantRow>> VerboseCacheVariantColumns = new[]
    {
        new TableColumn<ModelVariantRow>("Variant ID", v => v.VariantId),
        new TableColumn<ModelVariantRow>("Path", v => v.CachePath ?? "—"),
    };

    private static IReadOnlyList<TableColumn<ModelVariantRow>> VariantColumnsFor(bool verbose)
    {
        if (!verbose)
        {
            return CacheVariantColumns;
        }

        var columns = new List<TableColumn<ModelVariantRow>>(CacheVariantColumns.Count + VerboseCacheVariantColumns.Count);
        columns.AddRange(CacheVariantColumns);
        columns.AddRange(VerboseCacheVariantColumns);
        return columns;
    }

    internal static ModelListItem WithLoaded(ModelListItem item, bool? loaded) => new()
    {
        Alias = item.Alias,
        Source = item.Source,
        Id = item.Id,
        DisplayName = item.DisplayName,
        Type = item.Type,
        Device = item.Device,
        ExecutionProvider = item.ExecutionProvider,
        FileSizeMb = item.FileSizeMb,
        Cached = item.Cached,
        Loaded = loaded,
        CachePath = item.CachePath,
        License = item.License,
        SupportsToolCalling = item.SupportsToolCalling,
    };

    internal static ModelVariantRow WithLoaded(ModelVariantRow item, bool? loaded) => new()
    {
        Alias = item.Alias,
        Source = item.Source,
        VariantName = item.VariantName,
        VariantId = item.VariantId,
        Type = item.Type,
        Device = item.Device,
        ExecutionProvider = item.ExecutionProvider,
        FileSizeMb = item.FileSizeMb,
        Cached = item.Cached,
        Loaded = loaded,
        CachePath = item.CachePath,
        License = item.License,
    };

    private static Command BuildLocationCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("location", "Show the active model cache directory");
        command.SetAction(parseResult =>
        {
            var outputMode = parseResult.GetValue(Program.OutputOption);
            using var sp = serviceFactory(outputMode);
            var config = sp.GetRequiredService<IConfigService>();
            var paths = sp.GetRequiredService<IConfigPathProvider>();
            var renderer = sp.GetRequiredService<IOutputRenderer>();
            var path = CacheDirectoryService.GetEffectiveCacheDirectory(config, paths);
            var userSet = CacheDirectoryService.IsUserSet(config);

            if (outputMode == OutputMode.Json)
            {
                renderer.RenderJson(
                    new CacheLocationResponse { Path = path, UserSet = userSet },
                    CacheCommandsJsonContext.Default.CacheLocationResponse);
            }
            else
            {
                renderer.RenderInfo(path);
            }
            return 0;
        });
        return command;
    }

    private static Command BuildCdCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("cd", "Set the model cache directory");
        var pathArgument = new Argument<string>("path")
        {
            Description = "Existing writable directory to use for the model cache.",
        };
        var forceOption = new Option<bool>("--force", "-f")
        {
            Description = "Apply without an interactive restart confirmation.",
        };
        command.Add(pathArgument);
        command.Add(forceOption);
        command.SetAction((parseResult, ct) => RunCdAsync(parseResult, serviceFactory, pathArgument, forceOption, ct));
        return command;
    }

    private static async Task<int> RunCdAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Argument<string> pathArgument,
        Option<bool> forceOption,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var path = parseResult.GetValue(pathArgument)
            ?? throw new FoundryException(ErrorCode.InvalidArgument, "Cache directory path is required.");
        var force = parseResult.GetValue(forceOption);

        await using var sp = serviceFactory(outputMode);
        var config = sp.GetRequiredService<IConfigService>();
        var server = sp.GetRequiredService<IServerService>();
        var paths = sp.GetRequiredService<IConfigPathProvider>();
        var prompts = sp.GetRequiredService<IPromptService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();

        await CacheDirectoryService.ApplyChangeAsync(
            config, server, paths, prompts, renderer, outputMode, path, force, cancellationToken).ConfigureAwait(false);

        var message = $"Cache directory set to '{Path.GetFullPath(path)}'.";
        if (outputMode == OutputMode.Json)
        {
            renderer.RenderJson(new CacheMutationResponse { Success = true, Message = message }, CacheCommandsJsonContext.Default.CacheMutationResponse);
        }
        else
        {
            renderer.RenderSuccess(message);
        }
        return 0;
    }

    private static Command BuildRemoveCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("remove", "Remove one cached model, or all cached models when no model is supplied")
        {
            Aliases = { "rm", "clear" },
        };
        var modelArgument = new Argument<string?>("model")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Model alias, model id, or variant id to remove from cache.",
        };
        var forceOption = new Option<bool>("--force", "-f")
        {
            Description = "Remove without confirmation.",
        };
        command.Add(modelArgument);
        command.Add(forceOption);
        command.SetAction((parseResult, ct) => RunRemoveAsync(parseResult, serviceFactory, modelArgument, forceOption, ct));
        return command;
    }

    private static async Task<int> RunRemoveAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Argument<string?> modelArgument,
        Option<bool> forceOption,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var requested = parseResult.GetValue(modelArgument);
        var force = parseResult.GetValue(forceOption);

        if (requested is not null && string.IsNullOrWhiteSpace(requested))
        {
            throw new FoundryException(ErrorCode.InvalidArgument, "Model name cannot be empty.",
                hint: "Omit the argument to remove all cached models.");
        }

        if (outputMode == OutputMode.Json && requested is null && !force)
        {
            throw new FoundryException(ErrorCode.InvalidArgument, "Removing all cached models in JSON mode requires --force.");
        }

        await using var sp = serviceFactory(outputMode);
        var catalog = sp.GetRequiredService<IModelCatalogService>();
        var prompts = sp.GetRequiredService<IPromptService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();
        var cached = await catalog.ListCachedAsync(includeCachePath: false, cancellationToken: cancellationToken).ConfigureAwait(false);

        IReadOnlyList<ModelListItem> targets = requested is null
            ? cached.Where(model => model.Source == "Public").ToArray()
            : new[] { await ResolveCachedTargetAsync(catalog, prompts, outputMode, cached, requested, cancellationToken).ConfigureAwait(false) };

        if (targets.Count == 0)
        {
            const string noCachedMessage = "No cached models to remove.";
            if (outputMode == OutputMode.Json)
            {
                renderer.RenderJson(new CacheMutationResponse { Success = true, Message = noCachedMessage }, CacheCommandsJsonContext.Default.CacheMutationResponse);
            }
            else
            {
                renderer.RenderInfo(noCachedMessage);
            }
            return 0;
        }

        if (!force && outputMode != OutputMode.Json)
        {
            var noun = targets.Count == 1 ? targets[0].Alias : $"{targets.Count} cached models";
            var confirmed = await prompts.ConfirmAsync($"Remove {noun} from the cache?", cancellationToken).ConfigureAwait(false);
            if (!confirmed)
            {
                throw new FoundryException(ErrorCode.Cancelled, "Cache removal cancelled.");
            }
        }

        foreach (var target in targets)
        {
            await catalog.RemoveFromCacheAsync(target.Id, cancellationToken).ConfigureAwait(false);
        }

        var message = targets.Count == 1
            ? $"Removed '{targets[0].Alias}' from the cache."
            : $"Removed {targets.Count} models from the cache.";
        if (outputMode == OutputMode.Json)
        {
            renderer.RenderJson(new CacheMutationResponse { Success = true, Message = message }, CacheCommandsJsonContext.Default.CacheMutationResponse);
        }
        else
        {
            renderer.RenderSuccess(message);
        }
        return 0;
    }

    private static async Task<ModelListItem> ResolveCachedTargetAsync(
        IModelCatalogService catalog,
        IPromptService prompts,
        OutputMode outputMode,
        IReadOnlyList<ModelListItem> cached,
        string requested,
        CancellationToken cancellationToken)
    {
        var direct = cached.FirstOrDefault(m =>
            string.Equals(m.Alias, requested, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.Id, requested, StringComparison.OrdinalIgnoreCase));
        if (direct is not null)
        {
            return direct;
        }

        var detail = await catalog.GetAsync(requested, cancellationToken).ConfigureAwait(false);
        if (detail is not null)
        {
            // detail.Cached uses authoritative exact-variant membership
            // (ICatalog.GetCachedModelsAsync). When the user types a specific
            // variant id (e.g. `qwen2.5-0.5b-instruct-cuda-gpu`) that isn't
            // exposed as a top-level row in `cached` because the parent alias
            // picked a different SelectedVariant for display, honour the
            // request anyway — the daemon will re-resolve the same variant.
            if (detail.Cached)
            {
                return new ModelListItem
                {
                    Alias = requested,
                    Id = detail.Id,
                    DisplayName = detail.DisplayName,
                    Type = detail.Type,
                    Device = detail.Device,
                    FileSizeMb = detail.FileSizeMb,
                    Cached = true,
                    License = detail.License,
                    SupportsToolCalling = detail.SupportsToolCalling,
                };
            }

            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Model '{requested}' is not cached.",
                hint: "Run 'foundry cache list' to see cached models.");
        }

        var candidates = FuzzyMatcher.FindClose(
            requested,
            cached.Select(m => m.Alias),
            maxDistance: FuzzyMaxDistance,
            maxResults: 3);
        if (candidates.Count == 0 || outputMode == OutputMode.Json)
        {
            throw new ModelNotFoundException(
                requested,
                candidates.Count == 0 ? "Run 'foundry cache list' to see cached models." : $"Did you mean: {string.Join(", ", candidates)}?");
        }

        string? chosen;
        if (candidates.Count == 1)
        {
            var ok = await prompts.ConfirmAsync($"Did you mean '{candidates[0]}'?", cancellationToken).ConfigureAwait(false);
            chosen = ok ? candidates[0] : null;
        }
        else
        {
            chosen = await prompts.SelectAsync(
                "Did you mean one of these cached models?",
                candidates,
                cancellationToken).ConfigureAwait(false);
        }

        if (chosen is null)
        {
            throw new ModelNotFoundException(requested);
        }

        return cached.First(m => string.Equals(m.Alias, chosen, StringComparison.OrdinalIgnoreCase));
    }
}
