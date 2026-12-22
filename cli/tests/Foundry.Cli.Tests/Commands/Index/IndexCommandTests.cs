// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.LocalIndex;
using Foundry.Core.Output;
using Foundry.Core.Platform;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Index;

// Current-directory changes exercise persisted source resolution and the default
// index directory. Do not run these alongside other process-global state tests.
[CollectionDefinition(nameof(IndexCommandCollection), DisableParallelization = true)]
public sealed class IndexCommandCollection;

[Collection(nameof(IndexCommandCollection))]
[Trait("Category", "Unit")]
public sealed class IndexCommandTests
{
    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("rebuild")]
    [InlineData("search")]
    public async Task Operation_ColdModelTextModeShowsDownloadBeforeIndexingWithoutNestedWidgets(string operation)
    {
        using var fixture = new IndexFixture();
        await fixture.WriteAsync("fruit.txt", "apple handbook");
        if (operation != "create")
        {
            using var created = Success(await fixture.CreateAsync());
            await fixture.WriteAsync("fruit.txt", "apple updated handbook");
        }
        fixture.Catalog.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new ModelDetail
        {
            Id = "embedding-cpu:1",
            Alias = "embedding",
            DisplayName = "Embedding",
            Type = ModelType.Embedding,
            Cached = false,
        });
        fixture.Catalog.DownloadAsync(Arg.Any<string>(), Arg.Any<IProgress<double>?>(),
            Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            Assert.IsAssignableFrom<IProgress<double>>(call[1]).Report(50);
            return Task.CompletedTask;
        });
        var args = operation == "create"
            ? new[] { "index", operation, "handbook", "--source", fixture.Source, "--model", "embedding" }
            : operation == "search"
                ? new[] { "index", operation, "handbook", "apple" }
                : new[] { "index", operation, "handbook" };

        var result = await fixture.InvokeAsync([.. args, "--index-dir", fixture.IndexDirectory]);

        Assert.Equal(0, result.Code);
        Assert.Contains("Preparing model", result.Output, StringComparison.Ordinal);
        Assert.Contains("Downloading model", result.Output, StringComparison.Ordinal);
        if (operation != "search")
        {
            Assert.True(result.Output.IndexOf("Downloading model", StringComparison.Ordinal) <
                result.Output.IndexOf("success:", StringComparison.Ordinal), result.Output);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_UnknownHyphenQueryRequiresEndOfOptions(bool literal)
    {
        using var fixture = new IndexFixture();
        await fixture.WriteAsync("fruit.txt", "apple handbook");
        using var created = Success(await fixture.CreateAsync());
        fixture.ClearCalls();

        var result = await fixture.InvokeAsync(
            ["index", "search", "handbook", "--index-dir", fixture.IndexDirectory, "--output", "json",
                .. literal ? new[] { "--", "--tpo" } : new[] { "--tpo" }]);

        if (literal)
        {
            using var searched = Success(result);
            Assert.Equal("--tpo", searched.RootElement.GetProperty("query").GetString());
            Assert.Equal(new[] { "--tpo" }, fixture.Inputs);
        }
        else
        {
            Assert.Equal(2, result.Code);
            Assert.Contains("--tpo", result.Output, StringComparison.Ordinal);
            Assert.Empty(fixture.Catalog.ReceivedCalls());
            Assert.Empty(fixture.Embedding.ReceivedCalls());
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(129)]
    public async Task Update_DryRunRejectsOutOfRangeBatchSizeExactlyLikeExecution(int batchSize)
    {
        using var fixture = new IndexFixture();
        await fixture.WriteAsync("fruit.txt", "apple handbook");
        using var created = Success(await fixture.CreateAsync());
        var before = await File.ReadAllBytesAsync(Path.Combine(fixture.IndexDirectory, "handbook.json"));
        fixture.ClearCalls();
        var value = batchSize.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var execution = await fixture.UpdateAsync("--batch-size", value);
        var preview = await fixture.UpdateAsync("--dry-run", "--batch-size", value);

        Assert.Equal(2, execution.Code);
        Assert.Contains("--batch-size must be between 1 and 128.", execution.Output, StringComparison.Ordinal);
        Assert.Equal(execution.Code, preview.Code);
        Assert.Equal(execution.Output, preview.Output);
        Assert.Equal(before, await File.ReadAllBytesAsync(Path.Combine(fixture.IndexDirectory, "handbook.json")));
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        Assert.Empty(fixture.Embedding.ReceivedCalls());
    }

    [Fact]
    public async Task Update_MissingFileHintTargetsQuotedCustomDirectoryNotSameNamedDefaultIndex()
    {
        using var fixture = new IndexFixture();
        var source = await fixture.WriteAsync("fruit.txt", "apple handbook");
        var custom = Path.Combine(fixture.Root, "custom index's $cache`dir");
        using var defaultCreated = Success(await fixture.InvokeFromAsync(fixture.Root,
            ["index", "create", "handbook", "--source", fixture.Source, "--model", "embedding", "--output", "json"]));
        using var customCreated = Success(await fixture.InvokeAsync(
            ["index", "create", "handbook", "--source", fixture.Source, "--model", "embedding",
                "--index-dir", custom, "--output", "json"]));
        var defaultPath = Path.Combine(fixture.Root, ".foundry", "indexes", "handbook.json");
        var defaultBefore = await File.ReadAllBytesAsync(defaultPath);
        File.Delete(source);

        var result = await fixture.InvokeFromAsync(fixture.Root,
            ["index", "update", "handbook", "--index-dir", custom]);

        Assert.Equal(0, result.Code);
        var quotedDirectory = OperatingSystem.IsWindows()
            ? "'" + custom.Replace("'", "''", StringComparison.Ordinal) + "'"
            : "'" + custom.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
        Assert.Contains($"foundry index update handbook --index-dir {quotedDirectory} --prune",
            result.Output, StringComparison.Ordinal);
        Assert.Equal(defaultBefore, await File.ReadAllBytesAsync(defaultPath));
        using var pruned = Success(await fixture.InvokeFromAsync(fixture.Root,
            ["index", "update", "handbook", "--index-dir", custom, "--prune", "--output", "json"]));
        Assert.Equal(1, pruned.RootElement.GetProperty("prunedFiles").GetInt32());
        Assert.Equal(defaultBefore, await File.ReadAllBytesAsync(defaultPath));
    }

    [Fact]
    public async Task Create_ProviderSelectionPinsVariantForUpdatesAndExplicitRebuild()
    {
        using var fixture = new IndexFixture();
        await fixture.WriteAsync("fruit.txt", "apple handbook");
        const string variant = "embedding-accelerator:1";
        fixture.EmbeddingModelId = variant;
        fixture.Catalog.ListVariantsAsync(false, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ModelVariantRow
            {
                Alias = "embedding", VariantId = variant, VariantName = "Accelerator", Source = "Public",
                Type = ModelType.Embedding, ExecutionProvider = "Vendor.Accelerator-v2", Cached = true,
            },
        });
        fixture.Catalog.GetAsync(variant, Arg.Any<CancellationToken>()).Returns(new ModelDetail
        {
            Alias = "embedding",
            Id = variant,
            DisplayName = "Accelerator",
            Source = "Public",
            Type = ModelType.Embedding,
            Cached = true,
        });

        using var created = Success(await fixture.CreateAsync("--execution-provider", "vendor.accelerator-V2"));

        Assert.Equal(variant, created.RootElement.GetProperty("model").GetString());
        fixture.ClearCalls();
        using var updated = Success(await fixture.UpdateAsync());
        Assert.Equal(variant, updated.RootElement.GetProperty("model").GetString());
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        using var rebuilt = Success(await fixture.InvokeAsync(
            ["index", "rebuild", "handbook", "--execution-provider", "Vendor.Accelerator-v2",
                "--index-dir", fixture.IndexDirectory, "--output", "json"]));
        Assert.Equal(variant, rebuilt.RootElement.GetProperty("model").GetString());
        await fixture.Embedding.Received(1).GenerateAsync(variant, Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());
        var before = await File.ReadAllBytesAsync(Path.Combine(fixture.IndexDirectory, "handbook.json"));
        fixture.ClearCalls();
        var incompatible = await fixture.InvokeAsync(
            ["index", "rebuild", "handbook", "--execution-provider", "Other.Provider",
                "--index-dir", fixture.IndexDirectory, "--output", "json"]);
        Assert.Equal(2, incompatible.Code);
        Assert.Empty(fixture.Embedding.ReceivedCalls());
        await fixture.Catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Equal(before, await File.ReadAllBytesAsync(Path.Combine(fixture.IndexDirectory, "handbook.json")));
    }

    [Fact]
    public async Task Search_ThresholdAndPathFiltersReturnOnlyRelevantSelectedPassages()
    {
        using var fixture = new IndexFixture();
        await fixture.WriteAsync("fruit.txt", "apple handbook");
        await fixture.WriteAsync("guides/fruit.md", "apple guide");
        await fixture.WriteAsync("guides/vegetables.md", "carrot handbook");
        using var created = Success(await fixture.CreateAsync());

        using var searched = Success(await fixture.InvokeAsync(
            ["index", "search", "handbook", "apple", "--min-score", "0.9", "--path", "guides",
                "--index-dir", fixture.IndexDirectory, "--output", "json"]));

        AssertMatch(Assert.Single(searched.RootElement.GetProperty("matches").EnumerateArray()),
            "guides/fruit.md", 1, 1, "apple guide");
        fixture.ClearCalls();
        using var empty = Success(await fixture.InvokeAsync(
            ["index", "search", "handbook", "apple", "--path", "nonexistent",
                "--index-dir", fixture.IndexDirectory, "--output", "json"]));
        Assert.Empty(empty.RootElement.GetProperty("matches").EnumerateArray());
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        Assert.Empty(fixture.Embedding.ReceivedCalls());
    }

    [Fact]
    public async Task Create_FiltersPersistAndDryRunDoesNotModifyIndexOrCallModel()
    {
        using var fixture = new IndexFixture();
        await fixture.WriteAsync("fruit.txt", "apple handbook");
        await fixture.WriteAsync("guides/fruit.md", "apple guide");
        await fixture.WriteAsync("guides/private.md", "carrot secret");
        using var created = Success(await fixture.CreateAsync("--include", "**/*.md", "--exclude", "**/private.md"));
        Assert.Equal(1, created.RootElement.GetProperty("files").GetInt32());
        var indexPath = Path.Combine(fixture.IndexDirectory, "handbook.json");
        var before = await File.ReadAllBytesAsync(indexPath);
        await fixture.WriteAsync("guides/fruit.md", "carrot revised");
        await fixture.WriteAsync("guides/new.md", "apple addition");
        await fixture.WriteAsync("new.txt", "apple excluded");
        fixture.ClearCalls();

        using var preview = Success(await fixture.UpdateAsync("--dry-run", "--prune"));

        Assert.Equal(1, preview.RootElement.GetProperty("addedFiles").GetInt32());
        Assert.Equal(1, preview.RootElement.GetProperty("changedFiles").GetInt32());
        Assert.Equal(2, preview.RootElement.GetProperty("plannedPassages").GetInt32());
        Assert.Equal(before, await File.ReadAllBytesAsync(indexPath));
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        Assert.Empty(fixture.Embedding.ReceivedCalls());
        using var updated = Success(await fixture.UpdateAsync("--batch-size", "1"));
        Assert.Equal(2, updated.RootElement.GetProperty("files").GetInt32());
        Assert.Equal(2, fixture.Embedding.ReceivedCalls().Count());
    }

    [Fact]
    public async Task Rebuild_ChangesPersistedChunkingAndReembedsUnchangedFiles()
    {
        using var fixture = new IndexFixture();
        await fixture.WriteAsync("fruit.txt", "apple first line\napple second line\napple third line");
        using var created = Success(await fixture.CreateAsync("--chunk-bytes", "32", "--overlap-bytes", "8"));
        var indexPath = Path.Combine(fixture.IndexDirectory, "handbook.json");
        fixture.ClearCalls();

        using var rebuilt = Success(await fixture.InvokeAsync(
            ["index", "rebuild", "handbook", "--chunk-bytes", "64", "--overlap-bytes", "0",
                "--index-dir", fixture.IndexDirectory, "--output", "json"]));

        Assert.Equal(1, rebuilt.RootElement.GetProperty("embeddedPassages").GetInt32());
        using var stored = JsonDocument.Parse(await File.ReadAllTextAsync(indexPath));
        Assert.Equal(64, stored.RootElement.GetProperty("chunkBytes").GetInt32());
        Assert.Equal(0, stored.RootElement.GetProperty("overlapBytes").GetInt32());
        fixture.ClearCalls();
        using var updated = Success(await fixture.UpdateAsync());
        Assert.Equal(0, updated.RootElement.GetProperty("embeddedPassages").GetInt32());
        Assert.Empty(fixture.Embedding.ReceivedCalls());
    }

    [Theory]
    [InlineData("--chunk-bytes", "3")]
    [InlineData("--overlap-bytes", "1024")]
    [InlineData("--batch-size", "0")]
    [InlineData("--include", "../outside/*.md")]
    public async Task Create_InvalidBuildOptionsFailBeforeModelOperations(string option, string value)
    {
        using var fixture = new IndexFixture();
        await fixture.WriteAsync("fruit.txt", "apple handbook");

        var result = await fixture.CreateAsync(option, value);

        Assert.Equal(2, result.Code);
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        Assert.Empty(fixture.Embedding.ReceivedCalls());
    }

    [Fact]
    public async Task Create_SeparateInvocations_SearchesPersistedIndexWithRankedSourceLocations()
    {
        using var fixture = new IndexFixture();
        await fixture.WriteAsync("fruit.txt", "apple handbook\nKeep apples cool.");
        await fixture.WriteAsync("guides/vegetables.md", "carrot handbook");
        await fixture.WriteAsync("water.markdown", "ocean handbook");
        await fixture.WriteAsync("ignored.csv", "apple should not be indexed");
        var defaultIndexDirectory = Path.Combine(fixture.Root, ".foundry", "indexes");

        var created = await fixture.InvokeFromAsync(fixture.Root,
            ["index", "create", "handbook", "--source", "documents", "--model", "embedding", "--output", "json"]);

        using (var json = Success(created))
        {
            AssertSummary(json.RootElement, fixture, defaultIndexDirectory,
                files: 3, passages: 3, embedded: 3, unchanged: 0, missing: 0, pruned: 0);
        }
        Assert.True(File.Exists(Path.Combine(defaultIndexDirectory, "handbook.json")));

        // The source was relative at creation; neither search nor update may
        // reinterpret it relative to this invocation's working directory.
        var elsewhere = Directory.CreateDirectory(Path.Combine(fixture.Root, "elsewhere")).FullName;
        var searched = await fixture.InvokeFromAsync(elsewhere,
            ["index", "--index-dir", defaultIndexDirectory, "search", "handbook", "apple", "--top", "2", "--output", "json"]);
        using (var json = Success(searched))
        {
            var result = json.RootElement;
            Assert.Equal("handbook", result.GetProperty("name").GetString());
            Assert.Equal("embedding-cpu:1", result.GetProperty("model").GetString());
            Assert.Equal("apple", result.GetProperty("query").GetString());
            var matches = result.GetProperty("matches");
            Assert.Equal(2, matches.GetArrayLength());
            AssertMatch(matches[0], "fruit.txt", 1, 2, "apple handbook\nKeep apples cool.");
            AssertMatch(matches[1], "guides/vegetables.md", 1, 1, "carrot handbook");
            Assert.InRange(matches[0].GetProperty("score").GetDouble(), 0.999, 1.001);
            Assert.InRange(matches[1].GetProperty("score").GetDouble(), 0.599, 0.601);
        }

        fixture.ClearCalls();
        using var updated = Success(await fixture.InvokeFromAsync(elsewhere,
            ["index", "update", "handbook", "--index-dir", defaultIndexDirectory, "--output", "json"]));
        AssertSummary(updated.RootElement, fixture, defaultIndexDirectory,
            files: 3, passages: 3, embedded: 0, unchanged: 3, missing: 0, pruned: 0);
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        Assert.Empty(fixture.Embedding.ReceivedCalls());
    }

    [Fact]
    public async Task Update_UnchangedFiles_DoesNotConsultCatalogOrGenerateEmbeddings()
    {
        using var fixture = new IndexFixture();
        await fixture.WriteAsync("fruit.txt", "apple handbook");
        using var created = Success(await fixture.CreateAsync());
        fixture.ClearCalls();

        using var updated = Success(await fixture.UpdateAsync());

        AssertSummary(updated.RootElement, fixture, fixture.IndexDirectory,
            files: 1, passages: 1, embedded: 0, unchanged: 1, missing: 0, pruned: 0);
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        Assert.Empty(fixture.Embedding.ReceivedCalls());
    }

    [Fact]
    public async Task Update_ChangedAndMissingFiles_ReembedsChangesAndRetainsMissingUntilPruned()
    {
        using var fixture = new IndexFixture();
        await fixture.WriteAsync("edited.txt", "ocean old edition");
        await fixture.WriteAsync("removed.md", "carrot retained edition");
        using var created = Success(await fixture.CreateAsync());
        await fixture.WriteAsync("edited.txt", "apple revised edition with new content");
        File.Delete(Path.Combine(fixture.Source, "removed.md"));
        fixture.ClearCalls();

        using (var updated = Success(await fixture.UpdateAsync()))
        {
            Assert.Equal(1, updated.RootElement.GetProperty("embeddedPassages").GetInt32());
            Assert.Equal(1, updated.RootElement.GetProperty("missingFiles").GetInt32());
            Assert.Equal(0, updated.RootElement.GetProperty("prunedFiles").GetInt32());
        }
        Assert.Equal(new[] { "apple revised edition with new content" }, fixture.Inputs);
        using (var searched = Success(await fixture.SearchAsync("apple")))
        {
            var matches = searched.RootElement.GetProperty("matches");
            Assert.Equal(2, matches.GetArrayLength());
            AssertMatch(matches[0], "edited.txt", 1, 1, "apple revised edition with new content");
            Assert.Contains(matches.EnumerateArray(), match => match.GetProperty("path").GetString() == "removed.md");
            Assert.DoesNotContain(matches.EnumerateArray(), match => match.GetProperty("text").GetString()!.Contains("old edition"));
        }

        fixture.ClearCalls();
        using (var pruned = Success(await fixture.UpdateAsync("--prune")))
        {
            Assert.Equal(1, pruned.RootElement.GetProperty("prunedFiles").GetInt32());
            Assert.Equal(0, pruned.RootElement.GetProperty("embeddedPassages").GetInt32());
        }
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        Assert.Empty(fixture.Embedding.ReceivedCalls());
        using var afterPrune = Success(await fixture.SearchAsync("carrot"));
        AssertMatch(Assert.Single(afterPrune.RootElement.GetProperty("matches").EnumerateArray()),
            "edited.txt", 1, 1, "apple revised edition with new content");
    }

    [Fact]
    public async Task Create_ExistingIndex_RejectsOverwriteAndPreservesSearchableContent()
    {
        using var fixture = new IndexFixture();
        await fixture.WriteAsync("fruit.txt", "apple original edition");
        using var created = Success(await fixture.CreateAsync());
        await fixture.WriteAsync("fruit.txt", "ocean replacement edition");
        fixture.ClearCalls();

        var duplicate = await fixture.CreateAsync();

        Assert.NotEqual(0, duplicate.Code);
        using (var error = JsonDocument.Parse(duplicate.Output))
        {
            Assert.Contains("exist", duplicate.Output, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        Assert.Empty(fixture.Embedding.ReceivedCalls());
        Assert.True(File.Exists(Path.Combine(fixture.IndexDirectory, "handbook.json")));
        using var searched = Success(await fixture.SearchAsync("apple"));
        AssertMatch(Assert.Single(searched.RootElement.GetProperty("matches").EnumerateArray()),
            "fruit.txt", 1, 1, "apple original edition");
    }

    [Fact]
    public async Task Create_WrongModel_RejectsBeforeDownloadLoadOrEmbedding()
    {
        foreach (var type in new[] { ModelType.Chat, ModelType.Speech, ModelType.Multimodal })
        {
            using var fixture = new IndexFixture(type);
            await fixture.WriteAsync("fruit.txt", "apple handbook");

            var result = await fixture.CreateAsync();

            Assert.Equal(2, result.Code);
            Assert.Contains("embedding model", result.Output, StringComparison.OrdinalIgnoreCase);
            await fixture.Catalog.DidNotReceive().DownloadAsync(
                Arg.Any<string>(), Arg.Any<IProgress<double>?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
            await fixture.Catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
            Assert.Empty(fixture.Embedding.ReceivedCalls());
            Assert.False(File.Exists(Path.Combine(fixture.IndexDirectory, "handbook.json")));
        }
    }

    [Fact]
    public async Task Index_InvalidNameEmptyQueryNonpositiveTopOrMissingModel_FailsBeforeCatalog()
    {
        using var fixture = new IndexFixture();
        await fixture.WriteAsync("fruit.txt", "apple handbook");
        using var created = Success(await fixture.CreateAsync());
        fixture.ClearCalls();
        var invalidCommands = new List<string[]>();
        foreach (var name in new[] { "../escape", "..", "-unsafe", "_unsafe", "two words", "café", "a/b", @"a\b" })
        {
            invalidCommands.Add(["index", "create", name, "--source", fixture.Source, "--model", "embedding"]);
            invalidCommands.Add(["index", "search", name, "apple"]);
            invalidCommands.Add(["index", "update", name]);
        }
        invalidCommands.Add(["index", "search", "handbook", ""]);
        invalidCommands.Add(["index", "search", "handbook", "   "]);
        invalidCommands.Add(["index", "search", "handbook", "apple", "--top", "0"]);
        invalidCommands.Add(["index", "search", "handbook", "apple", "--top", "-1"]);
        invalidCommands.Add(["index", "create", "another", "--source", fixture.Source]);

        foreach (var command in invalidCommands)
        {
            var result = await fixture.InvokeAsync([.. command, "--index-dir", fixture.IndexDirectory, "--output", "json"]);

            Assert.Equal(2, result.Code);
            using var error = JsonDocument.Parse(result.Output);
            Assert.Contains("INVALID_ARGUMENT", result.Output);
        }
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        Assert.Empty(fixture.Embedding.ReceivedCalls());
    }

    [Fact]
    public async Task Index_StoredPrefixes_ReusesDocumentPrefixOnUpdateAndQueryPrefixOnSearch()
    {
        using var fixture = new IndexFixture();
        await fixture.WriteAsync("fruit.txt", "apple original");

        using var created = Success(await fixture.CreateAsync("--document-prefix", "passage: ", "--query-prefix", "query: "));

        Assert.Equal(new[] { "passage: apple original" }, fixture.Inputs);
        fixture.ClearCalls();
        await fixture.WriteAsync("fruit.txt", "carrot updated document");
        using var updated = Success(await fixture.UpdateAsync());
        Assert.Equal(new[] { "passage: carrot updated document" }, fixture.Inputs);
        fixture.ClearCalls();

        using var searched = Success(await fixture.SearchAsync("carrot"));

        Assert.Equal(new[] { "query: carrot" }, fixture.Inputs);
        AssertMatch(Assert.Single(searched.RootElement.GetProperty("matches").EnumerateArray()),
            "fruit.txt", 1, 1, "carrot updated document");
        Assert.Equal("carrot", searched.RootElement.GetProperty("query").GetString());
        await fixture.Embedding.Received(1).GenerateAsync("embedding-cpu:1",
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Index_TextOutput_ShowsHumanSummaryAndPassageSourceInsteadOfRawVectors()
    {
        using var fixture = new IndexFixture();
        var source = await fixture.WriteAsync("fruit.txt", "apple handbook");

        var created = await fixture.InvokeAsync(
            ["index", "create", "handbook", "--source", source, "--model", "embedding", "--index-dir", fixture.IndexDirectory]);
        var searched = await fixture.InvokeAsync(
            ["index", "search", "handbook", "apple", "--index-dir", fixture.IndexDirectory]);

        Assert.Equal(0, created.Code);
        Assert.Contains("handbook", created.Output);
        Assert.Contains("passage", created.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, searched.Code);
        Assert.Contains("fruit.txt", searched.Output);
        Assert.Contains("apple handbook", searched.Output);
        Assert.DoesNotContain("[10", searched.Output);
        Assert.DoesNotContain("10, 0", searched.Output);
        using var json = Success(await fixture.SearchAsync("apple"));
        AssertMatch(Assert.Single(json.RootElement.GetProperty("matches").EnumerateArray()),
            "fruit.txt", 1, 1, "apple handbook");
    }

    private static JsonDocument Success((int Code, string Output) result)
    {
        Assert.True(result.Code == 0, $"Expected success, got {result.Code}: {result.Output}");
        // Parsing the entire output also rejects progress chatter or multiple
        // envelopes accidentally emitted alongside the command result.
        return JsonDocument.Parse(result.Output);
    }

    private static void AssertSummary(JsonElement result, IndexFixture fixture, string indexDirectory,
        int files, int passages, int embedded, int unchanged, int missing, int pruned)
    {
        Assert.Equal("handbook", result.GetProperty("name").GetString());
        Assert.Equal("embedding-cpu:1", result.GetProperty("model").GetString());
        Assert.Equal(fixture.Source, result.GetProperty("source").GetString());
        Assert.Equal(Path.Combine(indexDirectory, "handbook.json"), result.GetProperty("indexPath").GetString());
        Assert.Equal(files, result.GetProperty("files").GetInt32());
        Assert.Equal(passages, result.GetProperty("passages").GetInt32());
        Assert.Equal(embedded, result.GetProperty("embeddedPassages").GetInt32());
        Assert.Equal(unchanged, result.GetProperty("unchangedFiles").GetInt32());
        Assert.Equal(missing, result.GetProperty("missingFiles").GetInt32());
        Assert.Equal(pruned, result.GetProperty("prunedFiles").GetInt32());
    }

    private static void AssertMatch(JsonElement match, string path, int startLine, int endLine, string text)
    {
        Assert.Equal(path, match.GetProperty("path").GetString()!.Replace('\\', '/'));
        Assert.Equal(startLine, match.GetProperty("startLine").GetInt32());
        Assert.Equal(endLine, match.GetProperty("endLine").GetInt32());
        Assert.Equal(text, match.GetProperty("text").GetString());
    }

    private sealed class IndexFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "foundry-index-tests", Guid.NewGuid().ToString("N"));
        public string Source => Path.Combine(Root, "documents");
        public string IndexDirectory => Path.Combine(Root, "indexes");
        public IModelCatalogService Catalog { get; } = Substitute.For<IModelCatalogService>();
        public IEmbeddingService Embedding { get; } = Substitute.For<IEmbeddingService>();
        public List<string> Inputs { get; } = [];
        public string EmbeddingModelId { get; set; } = "embedding-cpu:1";

        public IndexFixture(ModelType type = ModelType.Embedding)
        {
            Directory.CreateDirectory(Source);
            var model = new ModelDetail
            {
                Id = "embedding-cpu:1",
                Alias = "embedding",
                DisplayName = "Embedding",
                Type = type,
                Cached = true,
                Source = "Public",
            };
            Catalog.GetAsync("embedding", Arg.Any<CancellationToken>()).Returns(model);
            Catalog.GetAsync("embedding-cpu:1", Arg.Any<CancellationToken>()).Returns(model);
            Embedding.GenerateAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    Assert.Equal(EmbeddingModelId, (string)call[0]);
                    var input = (IReadOnlyList<string>)call[1];
                    Inputs.AddRange(input);
                    var vectors = input.Select(text =>
                        text.Contains("apple", StringComparison.OrdinalIgnoreCase) ? new[] { 10f, 0f } :
                        text.Contains("carrot", StringComparison.OrdinalIgnoreCase) ? new[] { 6f, 8f } :
                        new[] { 0f, 2f }).ToArray();
                    return new EmbeddingResult(EmbeddingModelId, vectors, input.Count, input.Count);
                });
        }

        public async Task<string> WriteAsync(string relativePath, string text)
        {
            var path = Path.Combine(Source, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, text, new System.Text.UTF8Encoding(false, true));
            return path;
        }

        public Task<(int Code, string Output)> CreateAsync(params string[] options) => InvokeAsync(
            ["index", "create", "handbook", "--source", Source, "--model", "embedding",
                "--index-dir", IndexDirectory, .. options, "--output", "json"]);

        public Task<(int Code, string Output)> UpdateAsync(params string[] options) => InvokeAsync(
            ["index", "update", "handbook", "--index-dir", IndexDirectory, .. options, "--output", "json"]);

        public Task<(int Code, string Output)> SearchAsync(string query) => InvokeAsync(
            ["index", "search", "handbook", query, "--index-dir", IndexDirectory, "--output", "json"]);

        public async Task<(int Code, string Output)> InvokeFromAsync(string directory, string[] args)
        {
            var original = Directory.GetCurrentDirectory();
            try
            {
                Directory.SetCurrentDirectory(directory);
                return await InvokeAsync(args);
            }
            finally
            {
                Directory.SetCurrentDirectory(original);
            }
        }

        public async Task<(int Code, string Output)> InvokeAsync(string[] args)
        {
            using var output = new StringWriter();
            using var console = new TestConsole().Width(1024).Interactive();
            Func<OutputMode, ServiceProvider> factory = mode =>
            {
                var services = new ServiceCollection();
                services.AddSingleton(Catalog);
                services.AddSingleton(Embedding);
                services.AddSingleton<IModelDownloadProgressReporter>(mode == OutputMode.Json
                    ? new NullModelDownloadProgressReporter()
                    : new Foundry.Cli.Sdk.SpectreModelDownloadProgressReporter(console, Substitute.For<INoiseSuppressor>()));
                services.AddSingleton<LocalIndexService>();
                services.AddSingleton<IPromptService>(new TestPromptService());
                services.AddSingleton<IOutputRenderer>(mode == OutputMode.Json
                    ? new JsonRenderer(output)
                    : new Foundry.Cli.Output.TextRenderer(console, output));
                return services.BuildServiceProvider();
            };
            var code = await Program.InvokeAsync(args, errorWriter: output, rootCommand: Program.BuildRootCommand(factory));
            return (code, output + console.Output);
        }

        public void ClearCalls()
        {
            Catalog.ClearReceivedCalls();
            Embedding.ClearReceivedCalls();
            Inputs.Clear();
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
