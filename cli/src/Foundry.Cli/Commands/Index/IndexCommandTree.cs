// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using Foundry.Core.Errors;
using Foundry.Core.LocalIndex;
using Foundry.Core.Output;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Cli.Commands.Index;

internal static class IndexCommandTree
{
    internal static Command Build(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("index", "Create, search, update, and rebuild local document indexes");
        var directory = new Option<string>("--index-dir")
        {
            Description = "Index storage directory. Contains source text and vectors in plain text.",
            DefaultValueFactory = _ => Path.Combine(Directory.GetCurrentDirectory(), ".foundry", "indexes"),
            Recursive = true,
            HelpName = "directory",
        };
        command.Add(directory);
        command.Add(BuildCreate(serviceFactory, directory));
        command.Add(BuildUpdate(serviceFactory, directory));
        command.Add(BuildRebuild(serviceFactory, directory));
        command.Add(BuildSearch(serviceFactory, directory));
        return command;
    }

    private static Command BuildCreate(Func<OutputMode, ServiceProvider> serviceFactory, Option<string> directory)
    {
        var command = new Command("create", "Create a named document index; fail if it already exists");
        var name = new Argument<string>("name") { Description = "User-chosen index name, such as docs." };
        var source = new Option<string>("--source") { Required = true, HelpName = "path", Description = "UTF-8 text/Markdown file or directory." };
        var model = new Option<string>("--model", "-m") { Required = true, HelpName = "model", Description = "Embedding model alias or exact variant id." };
        var documentPrefix = new Option<string>("--document-prefix") { HelpName = "text", DefaultValueFactory = _ => "", Description = "Model-specific document prefix, saved with the index." };
        var queryPrefix = new Option<string>("--query-prefix") { HelpName = "text", DefaultValueFactory = _ => "", Description = "Model-specific query prefix, saved with the index." };
        var chunkBytes = new Option<int>("--chunk-bytes") { HelpName = "bytes", DefaultValueFactory = _ => 1024, Description = "UTF-8 input budget including prefixes (4-65536 bytes, not tokens), saved with the index." };
        var overlapBytes = new Option<int>("--overlap-bytes") { HelpName = "bytes", DefaultValueFactory = _ => 0, Description = "Maximum UTF-8 bytes shared by adjacent passages; must be smaller than the document budget after its prefix." };
        var include = BuildPatterns("--include", "Only select matching relative paths. Repeat for additional globs.");
        var exclude = BuildPatterns("--exclude", "Exclude matching relative paths. Repeat for additional globs.");
        var batchSize = BuildBatchSize();
        var executionProvider = new Option<string?>("--execution-provider") { HelpName = "descriptor", Description = "Select an existing embedding variant by discovered provider descriptor; exact variant IDs remain pinned." };
        command.Add(name);
        command.Add(source);
        command.Add(model);
        command.Add(documentPrefix);
        command.Add(queryPrefix);
        command.Add(chunkBytes);
        command.Add(overlapBytes);
        command.Add(include);
        command.Add(exclude);
        command.Add(batchSize);
        command.Add(executionProvider);
        command.SetAction(async (parse, ct) =>
        {
            var mode = parse.GetValue(Program.OutputOption);
            await using var sp = serviceFactory(mode);
            var renderer = sp.GetRequiredService<IOutputRenderer>();
            var result = await sp.GetRequiredService<LocalIndexService>().CreateAsync(
                parse.GetValue(directory)!,
                new IndexCreateOptions(parse.GetValue(name)!, parse.GetValue(source)!, parse.GetValue(model)!,
                    parse.GetValue(documentPrefix)!, parse.GetValue(queryPrefix)!,
                    parse.GetValue(chunkBytes), parse.GetValue(overlapBytes),
                    parse.GetValue(include), parse.GetValue(exclude), parse.GetValue(batchSize), parse.GetValue(executionProvider)),
                cancellationToken: ct).ConfigureAwait(false);
            RenderBuild(renderer, mode, result);
            return 0;
        });
        return command;
    }

    private static Command BuildUpdate(Func<OutputMode, ServiceProvider> serviceFactory, Option<string> directory)
    {
        var command = new Command("update", "Add new and refresh changed files using saved settings; reuse unchanged files");
        var name = new Argument<string>("name") { Description = "Name of an existing document index." };
        var prune = new Option<bool>("--prune") { Description = "Remove passages from missing or excluded files; otherwise retain them." };
        var dryRun = new Option<bool>("--dry-run") { Description = "Preview file changes and embedding work without modifying the collection or starting a model." };
        var batchSize = BuildBatchSize();
        command.Add(name);
        command.Add(prune);
        command.Add(dryRun);
        command.Add(batchSize);
        command.SetAction(async (parse, ct) =>
        {
            var mode = parse.GetValue(Program.OutputOption);
            await using var sp = serviceFactory(mode);
            var renderer = sp.GetRequiredService<IOutputRenderer>();
            if (parse.GetValue(dryRun))
            {
                var preview = await LocalIndexService.PreviewUpdateAsync(
                    parse.GetValue(directory)!, parse.GetValue(name)!, parse.GetValue(prune), ct).ConfigureAwait(false);
                if (mode == OutputMode.Json)
                {
                    renderer.RenderJson(preview, IndexCommandJsonContext.Default.IndexUpdatePreview);
                }
                else
                {
                    renderer.RenderInfo($"Dry run: {preview.AddedFiles} added, {preview.ChangedFiles} changed, " +
                        $"{preview.UnchangedFiles} unchanged, {preview.MissingFiles} missing/excluded; " +
                        $"{preview.PlannedPassages} passages would be embedded. No changes saved.");
                    renderer.RenderTable(preview.Changes,
                    [
                        new TableColumn<IndexFileChange>("Source", change => change.Path),
                        new TableColumn<IndexFileChange>("Action", change => change.Status),
                        new TableColumn<IndexFileChange>("Passages", change => change.Passages.ToString(CultureInfo.InvariantCulture)),
                    ]);
                }
                return 0;
            }
            var result = await sp.GetRequiredService<LocalIndexService>().UpdateAsync(
                parse.GetValue(directory)!, parse.GetValue(name)!,
                new IndexUpdateOptions(parse.GetValue(prune), parse.GetValue(batchSize)),
                cancellationToken: ct).ConfigureAwait(false);
            RenderBuild(renderer, mode, result);
            return 0;
        });
        return command;
    }

    private static Command BuildRebuild(Func<OutputMode, ServiceProvider> serviceFactory, Option<string> directory)
    {
        var command = new Command("rebuild", "Atomically re-embed current sources; replace settings and remove missing or excluded files");
        var name = new Argument<string>("name") { Description = "Name of an existing document index." };
        var chunkBytes = new Option<int?>("--chunk-bytes") { HelpName = "bytes", Description = "Replacement UTF-8 input budget; omitted values retain saved settings." };
        var overlapBytes = new Option<int?>("--overlap-bytes") { HelpName = "bytes", Description = "Replacement maximum UTF-8 passage overlap." };
        var include = BuildPatterns("--include", "Replacement include globs. Repeat for additional patterns.");
        var exclude = BuildPatterns("--exclude", "Replacement exclude globs. Repeat for additional patterns.");
        var clearFilters = new Option<bool>("--clear-filters") { Description = "Clear saved include/exclude globs before applying any replacements." };
        var model = new Option<string?>("--model", "-m") { HelpName = "model", Description = "Replacement embedding model; otherwise reuse the saved exact variant." };
        var documentPrefix = new Option<string?>("--document-prefix") { HelpName = "text", Description = "Replacement document prefix." };
        var queryPrefix = new Option<string?>("--query-prefix") { HelpName = "text", Description = "Replacement query prefix." };
        var batchSize = BuildBatchSize();
        var executionProvider = new Option<string?>("--execution-provider") { HelpName = "descriptor", Description = "Select an existing variant; pass --model with an alias when changing providers." };
        command.Add(name);
        command.Add(chunkBytes);
        command.Add(overlapBytes);
        command.Add(include);
        command.Add(exclude);
        command.Add(clearFilters);
        command.Add(model);
        command.Add(documentPrefix);
        command.Add(queryPrefix);
        command.Add(batchSize);
        command.Add(executionProvider);
        command.SetAction(async (parse, ct) =>
        {
            var mode = parse.GetValue(Program.OutputOption);
            await using var sp = serviceFactory(mode);
            var renderer = sp.GetRequiredService<IOutputRenderer>();
            var includePatterns = parse.GetValue(include);
            var excludePatterns = parse.GetValue(exclude);
            var result = await sp.GetRequiredService<LocalIndexService>().RebuildAsync(
                parse.GetValue(directory)!, parse.GetValue(name)!,
                new IndexRebuildOptions(parse.GetValue(chunkBytes), parse.GetValue(overlapBytes),
                    includePatterns is { Length: > 0 } ? includePatterns : parse.GetValue(clearFilters) ? [] : null,
                    excludePatterns is { Length: > 0 } ? excludePatterns : parse.GetValue(clearFilters) ? [] : null,
                    parse.GetValue(model), parse.GetValue(documentPrefix), parse.GetValue(queryPrefix),
                    parse.GetValue(batchSize), parse.GetValue(executionProvider)), cancellationToken: ct).ConfigureAwait(false);
            RenderBuild(renderer, mode, result);
            return 0;
        });
        return command;
    }

    private static Option<int> BuildBatchSize()
    {
        var option = new Option<int>("--batch-size")
        {
            HelpName = "count",
            DefaultValueFactory = _ => 8,
            Description = "Maximum passages per embedding request (1-128); batches also respect a 16 KiB input budget.",
        };
        option.Validators.Add(result =>
        {
            if (result.GetValueOrDefault<int>() is < 1 or > 128)
            {
                result.AddError("--batch-size must be between 1 and 128.");
            }
        });
        return option;
    }

    private static Option<string[]> BuildPatterns(string name, string description) => new(name)
    {
        HelpName = "glob",
        Description = description,
        Arity = ArgumentArity.OneOrMore,
        AllowMultipleArgumentsPerToken = false,
    };

    private static Command BuildSearch(Func<OutputMode, ServiceProvider> serviceFactory, Option<string> directory)
    {
        var command = new Command("search", "Retrieve relevant passages without generating an answer");
        var name = new Argument<string>("name") { Description = "Name of an existing document index." };
        var query = new Argument<string>("query") { Description = "Quoted search query." };
        var top = new Option<int>("--top") { HelpName = "count", DefaultValueFactory = _ => 5, Description = "Maximum matches (1-100)." };
        var minScore = new Option<double?>("--min-score") { HelpName = "score", Description = "Minimum cosine similarity (-1 to 1); no threshold by default." };
        var path = new Option<string?>("--path") { HelpName = "relative-path", Description = "Restrict search to a file or subtree relative to the saved source; not a glob." };
        command.Add(name);
        command.Add(query);
        command.Add(top);
        command.Add(minScore);
        command.Add(path);
        command.SetAction(async (parse, ct) =>
        {
            var inputTokens = new HashSet<Token>(parse.GetResult(name)!.Tokens, ReferenceEqualityComparer.Instance);
            inputTokens.UnionWith(parse.GetResult(query)?.Tokens ?? []);
            foreach (var token in parse.Tokens)
            {
                if (token.Type == TokenType.DoubleDash)
                {
                    break;
                }
                if (token.Value.Length > 1 && token.Value[0] == '-' && inputTokens.Contains(token))
                {
                    throw new FoundryException(ErrorCode.InvalidArgument,
                        $"Unknown option '{token.Value}'. Put a literal hyphen-prefixed query after '--'.");
                }
            }
            var mode = parse.GetValue(Program.OutputOption);
            await using var sp = serviceFactory(mode);
            var result = await sp.GetRequiredService<LocalIndexService>().SearchAsync(
                parse.GetValue(directory)!, parse.GetValue(name)!, parse.GetValue(query)!,
                new IndexSearchOptions(parse.GetValue(top), parse.GetValue(minScore), parse.GetValue(path)), ct).ConfigureAwait(false);
            var renderer = sp.GetRequiredService<IOutputRenderer>();
            if (mode == OutputMode.Json)
            {
                renderer.RenderJson(result, IndexCommandJsonContext.Default.IndexSearchResult);
            }
            else if (result.Matches.Count == 0)
            {
                renderer.RenderInfo($"No passages matched the search in index '{result.Name}'.");
            }
            else
            {
                renderer.RenderTable(result.Matches,
                [
                    new TableColumn<IndexMatch>("Source", match => $"{match.Path}:{match.StartLine}-{match.EndLine}"),
                    new TableColumn<IndexMatch>("Cosine", match => match.Score.ToString("F3", CultureInfo.InvariantCulture)),
                    new TableColumn<IndexMatch>("Passage", match => match.Text),
                ]);
            }
            return 0;
        });
        return command;
    }

    private static void RenderBuild(IOutputRenderer renderer, OutputMode mode, IndexBuildResult result)
    {
        if (mode == OutputMode.Json)
        {
            renderer.RenderJson(result, IndexCommandJsonContext.Default.IndexBuildResult);
            return;
        }
        renderer.RenderSuccess($"Index '{result.Name}': {result.Files} files, {result.Passages} passages; " +
            $"{result.EmbeddedPassages} embedded, {result.UnchangedFiles} unchanged files. Saved to '{result.IndexPath}'.");
        if (result.MissingFiles > result.PrunedFiles)
        {
            var directory = Path.GetDirectoryName(result.IndexPath)!;
            var quoted = "'" + (OperatingSystem.IsWindows()
                ? directory.Replace("'", "''", StringComparison.Ordinal)
                : directory.Replace("'", "'\"'\"'", StringComparison.Ordinal)) + "'";
            renderer.RenderWarning($"{result.MissingFiles} missing or excluded files retained. " +
                $"To remove them, run: foundry index update {result.Name} --index-dir {quoted} --prune");
        }
        if (result.PrunedFiles > 0)
        {
            renderer.RenderInfo($"{result.PrunedFiles} missing or excluded files pruned.");
        }
        if (result.SkippedFiles > 0)
        {
            renderer.RenderInfo($"{result.SkippedFiles} unsupported, excluded, hidden, linked, or Git-ignored entries skipped.");
        }
    }
}
