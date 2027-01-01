// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using Foundry.Core.Errors;
using Foundry.Core.LocalIndex;
using Foundry.Core.Output;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using NSubstitute;

namespace Foundry.Core.Tests.LocalIndex;

[Trait("Category", "Unit")]
public sealed class LocalIndexServiceTests
{
    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("rebuild")]
    [InlineData("search")]
    public async Task Operation_ColdModelShowsPreparationAndForwardsDownloadProgress(string operation)
    {
        using var fixture = new Fixture();
        var source = Path.Combine(fixture.Source, "doc.txt");
        await File.WriteAllTextAsync(source, "original document");
        if (operation != "create")
        {
            await fixture.CreateAsync();
            await File.WriteAllTextAsync(source, "changed document");
        }
        fixture.Catalog.ClearReceivedCalls();
        var detail = new ModelDetail
        {
            Id = "embedding-cpu:1",
            Alias = "embedding",
            DisplayName = "Embedding",
            Type = ModelType.Embedding,
            Cached = false,
        };
        fixture.Catalog.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(detail);
        var renderer = Substitute.For<IOutputRenderer>();
        var reporter = Substitute.For<IModelDownloadProgressReporter>();
        var downloadProgress = Substitute.For<IProgress<double>>();
        reporter.TrackAsync(Arg.Any<string>(), Arg.Any<long?>(),
                Arg.Any<Func<IProgress<double>, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => ((Func<IProgress<double>, Task>)call[2])(downloadProgress));
        var service = new LocalIndexService(fixture.Catalog, fixture.Embedding, reporter, renderer);
        fixture.Catalog.DownloadAsync(Arg.Any<string>(), Arg.Any<IProgress<double>?>(),
                Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                renderer.Received().RenderActionHeader("Preparing", Arg.Any<string>(), Arg.Any<string?>());
                Assert.Same(downloadProgress, call[1]);
                ((IProgress<double>)call[1]).Report(50);
                return Task.CompletedTask;
            });

        switch (operation)
        {
            case "create":
                await service.CreateAsync(fixture.Storage,
                    new IndexCreateOptions("docs", fixture.Source, "embedding"), Substitute.For<IProgressReporter>());
                break;
            case "update":
                await service.UpdateAsync(fixture.Storage, "docs", progress: Substitute.For<IProgressReporter>());
                break;
            case "rebuild":
                await service.RebuildAsync(fixture.Storage, "docs", new IndexRebuildOptions(), Substitute.For<IProgressReporter>());
                break;
            default:
                await service.SearchAsync(fixture.Storage, "docs", "query");
                break;
        }

        await reporter.Received(1).TrackAsync("embedding-cpu:1", Arg.Any<long?>(),
            Arg.Any<Func<IProgress<double>, Task>>(), Arg.Any<CancellationToken>());
        downloadProgress.Received(1).Report(50);
        await fixture.Catalog.Received(1).DownloadAsync("embedding-cpu:1",
            Arg.Any<IProgress<double>?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await fixture.Catalog.Received(1).LoadAsync("embedding-cpu:1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Create_ColdModelJsonRendererForwardsSilentDownloadCallbackWithoutIntermediateOutput()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "doc.txt"), "document");
        fixture.Catalog.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new ModelDetail
        {
            Id = "embedding-cpu:1",
            Alias = "embedding",
            DisplayName = "Embedding",
            Type = ModelType.Embedding,
            Cached = false,
        });
        using var output = new StringWriter();
        var service = new LocalIndexService(fixture.Catalog, fixture.Embedding,
            renderer: new JsonRenderer(output));
        fixture.Catalog.DownloadAsync(Arg.Any<string>(), Arg.Any<IProgress<double>?>(),
                Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var callback = Assert.IsAssignableFrom<IProgress<double>>(call[1]);
                callback.Report(50);
                return Task.CompletedTask;
            });

        var result = await service.CreateAsync(fixture.Storage,
            new IndexCreateOptions("docs", fixture.Source, "embedding"));

        Assert.Equal(1, result.EmbeddedPassages);
        Assert.Equal("", output.ToString());
    }

    [Theory]
    [InlineData("private/**")]
    [InlineData("**/private/**")]
    [InlineData("private\\**")]
    public async Task Update_SavedExcludeSkipsUnreadablePrivateDirectoryButTraversesSelectedDescendants(string exclude)
    {
        using var fixture = new Fixture();
        var privateDirectory = Directory.CreateDirectory(Path.Combine(fixture.Source, "private"));
        await File.WriteAllTextAsync(Path.Combine(privateDirectory.FullName, "secret.md"), "secret");
        var selected = Directory.CreateDirectory(Path.Combine(fixture.Source, "guides", "nested"));
        await File.WriteAllTextAsync(Path.Combine(selected.FullName, "keep.md"), "original");
        await fixture.Service.CreateAsync(fixture.Storage,
            new IndexCreateOptions("docs", fixture.Source, "embedding", Include: ["**/*.md"], Exclude: [exclude]));
        await File.WriteAllTextAsync(Path.Combine(selected.FullName, "keep.md"), "changed selected document");
        string? originalAcl = null;
        UnixFileMode originalMode = default;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                originalAcl = privateDirectory.GetAccessControl()
                    .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
                var denied = privateDirectory.GetAccessControl();
                using var identity = WindowsIdentity.GetCurrent();
                denied.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ListDirectory,
                    AccessControlType.Deny));
                privateDirectory.SetAccessControl(denied);
            }
            else
            {
                originalMode = File.GetUnixFileMode(privateDirectory.FullName);
                File.SetUnixFileMode(privateDirectory.FullName, UnixFileMode.None);
            }
            if (OperatingSystem.IsWindows())
            {
                Assert.Throws<UnauthorizedAccessException>(() =>
                    Directory.GetFileSystemEntries(privateDirectory.FullName));
            }
            else
            {
                try
                {
                    Directory.GetFileSystemEntries(privateDirectory.FullName);
                    // Elevated Unix users can bypass mode bits; this host cannot exercise the regression.
                    return;
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            var preview = await LocalIndexService.PreviewUpdateAsync(fixture.Storage, "docs");
            var updated = await fixture.Service.UpdateAsync(fixture.Storage, "docs");

            Assert.Equal(1, preview.ChangedFiles);
            Assert.Equal(1, preview.PlannedPassages);
            Assert.Equal(1, updated.Files);
            Assert.Equal(1, updated.EmbeddedPassages);
        }
        finally
        {
            if (OperatingSystem.IsWindows() && originalAcl is not null)
            {
                var restored = new DirectorySecurity();
                restored.SetSecurityDescriptorSddlForm(originalAcl, AccessControlSections.Access);
                privateDirectory.SetAccessControl(restored);
            }
            else if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(privateDirectory.FullName, originalMode);
            }
        }
    }

    [Fact]
    public void Chunking_PreservesUnicodeAndLineLocationsWithoutExceedingByteBudget()
    {
        var text = "first line\n" + string.Concat(Enumerable.Repeat("\U0001F600", 400)) + "\nlast line";

        var chunks = TextChunker.Split(text, 1024);

        Assert.Equal(3, chunks.Count);
        Assert.Equal("first line", chunks[0].Text);
        Assert.Equal(1, chunks[0].StartLine);
        Assert.Equal(1, chunks[0].EndLine);
        Assert.Equal(2, chunks[1].StartLine);
        Assert.Equal(2, chunks[2].StartLine);
        Assert.Equal(3, chunks[2].EndLine);
        Assert.EndsWith("\nlast line", chunks[2].Text, StringComparison.Ordinal);
        var strict = new UTF8Encoding(false, true);
        Assert.All(chunks, chunk => Assert.InRange(strict.GetByteCount(chunk.Text), 1, 1024));
        Assert.Equal(text, string.Join('\n', chunks.Select(chunk => chunk.Text)).Replace("\U0001F600\n\U0001F600", "\U0001F600\U0001F600", StringComparison.Ordinal));
    }

    [Fact]
    public void Chunking_OverlapDoesNotRepeatOldLineBoundariesOrSplitUnicode()
    {
        var chunks = TextChunker.Split("first\n" + string.Concat(Enumerable.Repeat("\U0001F600", 4)) + "\nlast", 16, 4);

        Assert.Equal(3, chunks.Count);
        Assert.All(chunks, chunk => Assert.InRange(new UTF8Encoding(false, true).GetByteCount(chunk.Text), 1, 16));
        Assert.Equal("first", chunks[0].Text);
        Assert.Equal("rst\n" + string.Concat(Enumerable.Repeat("\U0001F600", 3)), chunks[1].Text);
        Assert.Equal("\U0001F600\U0001F600\nlast", chunks[2].Text);
        Assert.Equal(1, chunks[1].StartLine);
        Assert.Equal(2, chunks[1].EndLine);
        Assert.Equal(2, chunks[2].StartLine);
        Assert.Equal(3, chunks[2].EndLine);
    }

    [Theory]
    [InlineData(4, 0)]
    [InlineData(8, 7)]
    public void Chunking_RejectsExcessivePassagesBeforeAllocatingAnUnboundedPlan(int size, int overlap)
    {
        var error = Assert.Throws<FoundryException>(() => TextChunker.Split(new string('a', 80008), size, overlap));

        Assert.Equal(ErrorCode.InvalidArgument, error.ErrorCode);
        Assert.Contains("10,000", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Chunking_LargeBlankPrefixAtMaximumOverlapCompletesWithoutLosingTrailingContent(bool hasContent)
    {
        const string trailingContent = "meaningful trailing content";
        var text = new string(' ', 4 * 1024 * 1024) + "\n" + (hasContent ? trailingContent : "");
        // A safety guard, not a microbenchmark: empty overlapping windows must not rescan gigabytes.
        using var cancellation = new CancellationTokenSource();
        cancellation.CancelAfter(TimeSpan.FromSeconds(8));

        var chunks = TextChunker.Split(text, 65536, 65535, cancellation.Token);

        if (!hasContent)
        {
            Assert.Empty(chunks);
            return;
        }
        Assert.NotEmpty(chunks);
        Assert.All(chunks, chunk =>
        {
            Assert.EndsWith(trailingContent, chunk.Text, StringComparison.Ordinal);
            Assert.InRange(chunk.StartLine, 1, 2);
            Assert.Equal(2, chunk.EndLine);
            Assert.Equal(chunk.EndLine, chunk.StartLine + chunk.Text.Count(c => c == '\n'));
            Assert.InRange(Encoding.UTF8.GetByteCount(chunk.Text), 1, 65536);
        });
    }

    [Fact]
    public async Task Create_UnixIndexIsPrivateToOwner()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "doc.txt"), "document");

        await fixture.CreateAsync();

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(fixture.IndexPath));
    }

    [Theory]
    [InlineData(false, UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(false, UnixFileMode.UserRead)]
    [InlineData(true, UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(true, UnixFileMode.UserRead)]
    public async Task Save_UnixUpdateAndRebuildPreserveRestrictiveAccessBits(bool rebuild, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        using var fixture = new Fixture();
        var sourcePath = Path.Combine(fixture.Source, "doc.txt");
        await File.WriteAllTextAsync(sourcePath, "original document");
        await fixture.CreateAsync();
        File.SetUnixFileMode(fixture.IndexPath, mode);
        var before = await File.ReadAllTextAsync(fixture.IndexPath);
        await File.WriteAllTextAsync(sourcePath, "changed document");
        fixture.Embedding.ClearReceivedCalls();

        var result = rebuild
            ? await fixture.Service.RebuildAsync(fixture.Storage, "docs", new IndexRebuildOptions())
            : await fixture.Service.UpdateAsync(fixture.Storage, "docs");

        Assert.Equal(1, result.EmbeddedPassages);
        Assert.NotEmpty(fixture.Embedding.ReceivedCalls());
        Assert.NotEqual(before, await File.ReadAllTextAsync(fixture.IndexPath));
        Assert.Equal(mode, File.GetUnixFileMode(fixture.IndexPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_WindowsUpdateAndRebuildPreserveRestrictedAccessControl(bool rebuild)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        using var fixture = new Fixture();
        var sourcePath = Path.Combine(fixture.Source, "doc.txt");
        await File.WriteAllTextAsync(sourcePath, "original document");
        await fixture.CreateAsync();
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        var file = new FileInfo(fixture.IndexPath);
        file.SetAccessControl(security);
        var before = file.GetAccessControl(AccessControlSections.Access)
            .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        await File.WriteAllTextAsync(sourcePath, "changed document");

        var result = rebuild
            ? await fixture.Service.RebuildAsync(fixture.Storage, "docs", new IndexRebuildOptions())
            : await fixture.Service.UpdateAsync(fixture.Storage, "docs");

        Assert.Equal(1, result.EmbeddedPassages);
        Assert.Equal(before, new FileInfo(fixture.IndexPath).GetAccessControl(AccessControlSections.Access)
            .GetSecurityDescriptorSddlForm(AccessControlSections.Access));
    }

    [Fact]
    public async Task Create_BatchesRespectInputByteBudgetAndSkipExcludedLargeFiles()
    {
        using var fixture = new Fixture();
        for (var i = 0; i < 5; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(fixture.Source, $"doc-{i}.txt"), new string('a', 4096));
        }
        await using (var stream = File.Create(Path.Combine(fixture.Source, "large.txt")))
        {
            stream.SetLength(4 * 1024 * 1024 + 1);
        }

        var result = await fixture.Service.CreateAsync(fixture.Storage,
            new IndexCreateOptions("docs", fixture.Source, "embedding", ChunkBytes: 4096,
                Exclude: ["large.txt"], BatchSize: 128));

        Assert.Equal(5, result.Files);
        Assert.Equal(1, result.SkippedFiles);
        Assert.Equal(new[] { 4, 1 }, fixture.Embedding.ReceivedCalls()
            .Select(call => ((IReadOnlyList<string>)call.GetArguments()[1]!).Count));
    }

    [Theory]
    [InlineData("count")]
    [InlineData("dimensions")]
    [InlineData("cancel")]
    public async Task Rebuild_FailedBatchPreservesOriginalCollectionAndSettings(string failure)
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "doc.txt"), new string('a', 40));
        await fixture.CreateAsync();
        var before = await File.ReadAllBytesAsync(fixture.IndexPath);
        fixture.Embedding.GenerateAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => failure switch
            {
                "count" => new EmbeddingResult("embedding-cpu:1", [[1f, 0f]], 1, 1),
                "dimensions" => new EmbeddingResult("embedding-cpu:1", [[1f, 0f], [1f]], 1, 1),
                _ => throw new OperationCanceledException(),
            });

        if (failure == "cancel")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                fixture.Service.RebuildAsync(fixture.Storage, "docs", new IndexRebuildOptions(ChunkBytes: 20)));
        }
        else
        {
            await Assert.ThrowsAsync<FoundryException>(() =>
                fixture.Service.RebuildAsync(fixture.Storage, "docs", new IndexRebuildOptions(ChunkBytes: 20)));
        }
        Assert.Equal(before, await File.ReadAllBytesAsync(fixture.IndexPath));
        Assert.Empty(Directory.EnumerateFiles(fixture.Storage, "*.tmp"));
    }

    [Fact]
    public async Task Search_LegacyStorageUsesOriginalDefaultsWithoutRewritingUnchangedUpdate()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "doc.txt"), "original document");
        await fixture.CreateAsync();
        var stored = JsonNode.Parse(await File.ReadAllTextAsync(fixture.IndexPath))!.AsObject();
        stored["format"] = 1;
        foreach (var field in new[] { "chunkBytes", "overlapBytes", "include", "exclude" })
        {
            stored.Remove(field);
        }
        await File.WriteAllTextAsync(fixture.IndexPath, stored.ToJsonString());
        var before = await File.ReadAllBytesAsync(fixture.IndexPath);

        var result = await fixture.Service.SearchAsync(fixture.Storage, "docs", "query");
        fixture.Catalog.ClearReceivedCalls();
        fixture.Embedding.ClearReceivedCalls();
        var updated = await fixture.Service.UpdateAsync(fixture.Storage, "docs");

        Assert.Single(result.Matches);
        Assert.Equal(0, updated.EmbeddedPassages);
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        Assert.Equal(before, await File.ReadAllBytesAsync(fixture.IndexPath));
    }

    [Fact]
    public async Task Search_EqualScoresAndLineNumbersPreservePassageOrderWhenTopKReplacesCandidates()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "aa.txt"),
            new string('A', 1024) + new string('B', 1024) + new string('C', 1024));
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "zz.txt"), "Z");
        fixture.Embedding.GenerateAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => new EmbeddingResult("embedding-cpu:1", ((IReadOnlyList<string>)call[1])
                .Select(text => text is "query" or "Z" ? new[] { 1f, 0f } : new[] { 1f, 1f }).ToArray(), 1, 1));
        await fixture.CreateAsync();

        var result = await fixture.Service.SearchAsync(fixture.Storage, "docs", "query", top: 3);

        Assert.Equal(new[] { "Z", new string('A', 1024), new string('B', 1024) }, result.Matches.Select(match => match.Text));
    }

    [Fact]
    public async Task Search_BoundedTopKMatchesExhaustiveCosineRankingIncludingTies()
    {
        using var fixture = new Fixture();
        for (var i = 0; i < 100; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(fixture.Source, $"doc-{i:D3}.txt"), i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        fixture.Embedding.GenerateAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => new EmbeddingResult("embedding-cpu:1",
                ((IReadOnlyList<string>)call[1]).Select(text => text == "query" ? new[] { 1f, 0f } :
                    new[] { (float)(int.Parse(text, System.Globalization.CultureInfo.InvariantCulture) % 13 - 6), 2f }).ToArray(), 1, 1));
        await fixture.CreateAsync();
        var expected = Enumerable.Range(0, 100).Select(i =>
        {
            var x = i % 13 - 6;
            return (Path: $"doc-{i:D3}.txt", Score: x / Math.Sqrt(x * x + 4d));
        }).Where(item => item.Score >= 0.1).OrderByDescending(item => item.Score)
            .ThenBy(item => item.Path, StringComparer.Ordinal).Take(7).ToArray();

        var result = await fixture.Service.SearchAsync(fixture.Storage, "docs", "query",
            new IndexSearchOptions(Top: 7, MinScore: 0.1));

        Assert.Equal(expected.Select(item => item.Path), result.Matches.Select(match => match.Path));
        Assert.Equal(expected.Select(item => item.Score), result.Matches.Select(match => match.Score));
    }

    [Fact]
    public async Task Create_BatchesPassagesAcrossFilesWithoutChangingTheirOrder()
    {
        using var fixture = new Fixture();
        for (var i = 0; i < 17; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(fixture.Source, $"doc-{i:D2}.txt"), $"document {i}");
        }

        var created = await fixture.CreateAsync();

        Assert.Equal(17, created.EmbeddedPassages);
        var calls = fixture.Embedding.ReceivedCalls().ToArray();
        Assert.Equal(3, calls.Length);
        Assert.Equal(new[] { 8, 8, 1 },
            calls.Select(call => ((IReadOnlyList<string>)call.GetArguments()[1]!).Count));
        Assert.Equal(Enumerable.Range(0, 17).Select(i => $"document {i}"),
            calls.SelectMany(call => (IReadOnlyList<string>)call.GetArguments()[1]!));
        var result = await fixture.Service.SearchAsync(fixture.Storage, "docs", "query", top: 3);
        Assert.Equal(new[] { "doc-00.txt", "doc-01.txt", "doc-02.txt" }, result.Matches.Select(match => match.Path));
    }

    [Fact]
    public async Task Create_HiddenAndUnsupportedEntriesAreSkippedAndCrLfLocationsAreNormalized()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "visible.txt"), "first\r\nsecond\r\n");
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, ".hidden.txt"), "private");
        Directory.CreateDirectory(Path.Combine(fixture.Source, ".private"));
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, ".private", "secret.md"), "private");
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "data.csv"), "not text input");

        var created = await fixture.CreateAsync();
        var search = await fixture.Service.SearchAsync(fixture.Storage, "docs", "query");

        Assert.Equal(1, created.Files);
        Assert.Equal(3, created.SkippedFiles);
        var match = Assert.Single(search.Matches);
        Assert.Equal("first\nsecond", match.Text);
        Assert.Equal(1, match.StartLine);
        Assert.Equal(2, match.EndLine);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_InvalidTextFailsBeforeAnyModelOperations(bool binary)
    {
        using var fixture = new Fixture();
        await File.WriteAllBytesAsync(Path.Combine(fixture.Source, "bad.txt"), binary ? [65, 0, 66] : [0xFF, 0xFE, 0x41]);

        var error = await Assert.ThrowsAsync<FoundryException>(() => fixture.CreateAsync());

        Assert.Equal(ErrorCode.InvalidArgument, error.ErrorCode);
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        Assert.Empty(fixture.Embedding.ReceivedCalls());
    }

    [Fact]
    public async Task Create_LargeFileFailsBeforeAnyModelOperations()
    {
        using var fixture = new Fixture();
        await using (var stream = File.Create(Path.Combine(fixture.Source, "large.txt")))
        {
            stream.SetLength(4 * 1024 * 1024 + 1);
        }

        var error = await Assert.ThrowsAsync<FoundryException>(() => fixture.CreateAsync());

        Assert.Equal(ErrorCode.InvalidArgument, error.ErrorCode);
        Assert.Empty(fixture.Catalog.ReceivedCalls());
    }

    [Fact]
    public async Task Create_TotalSourceBudgetFailsBeforeModelOperations()
    {
        using var fixture = new Fixture();
        var content = new byte[4 * 1024 * 1024];
        Array.Fill(content, (byte)'a');
        for (var i = 0; i < 9; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(fixture.Source, $"document-{i}.txt"), content);
        }

        var error = await Assert.ThrowsAsync<FoundryException>(() => fixture.CreateAsync());

        Assert.Equal(ErrorCode.InvalidArgument, error.ErrorCode);
        Assert.Contains("total input limit", error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Catalog.ReceivedCalls());
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("dimensions")]
    [InlineData("zero")]
    [InlineData("nonfinite")]
    [InlineData("cancel")]
    public async Task Update_InvalidOrCancelledEmbeddingPreservesPreviousIndex(string failure)
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "doc.md"), "original document");
        await fixture.CreateAsync();
        var before = await File.ReadAllBytesAsync(fixture.IndexPath);
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "doc.md"), "changed document");
        fixture.Embedding.GenerateAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => failure switch
            {
                "identity" => new EmbeddingResult("other-model", [[1f, 0f]], 1, 1),
                "dimensions" => new EmbeddingResult("embedding-cpu:1", [[1f, 0f, 0f]], 1, 1),
                "zero" => new EmbeddingResult("embedding-cpu:1", [[0f, 0f]], 1, 1),
                "nonfinite" => new EmbeddingResult("embedding-cpu:1", [[float.NaN, 0f]], 1, 1),
                _ => throw new OperationCanceledException(),
            });

        if (failure == "cancel")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.UpdateAsync(fixture.Storage, "docs"));
        }
        else
        {
            var error = await Assert.ThrowsAsync<FoundryException>(() => fixture.Service.UpdateAsync(fixture.Storage, "docs"));
            Assert.Equal(ErrorCode.InternalError, error.ErrorCode);
        }

        Assert.Equal(before, await File.ReadAllBytesAsync(fixture.IndexPath));
        Assert.Empty(Directory.EnumerateFiles(fixture.Storage, "*.tmp"));
        fixture.ResetEmbeddings();
        var match = Assert.Single((await fixture.Service.SearchAsync(fixture.Storage, "docs", "query")).Matches);
        Assert.Equal("original document", match.Text);
    }

    [Fact]
    public async Task Search_DimensionMismatchFailsWithoutChangingIndex()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "doc.txt"), "document");
        await fixture.CreateAsync();
        fixture.Embedding.GenerateAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new EmbeddingResult("embedding-cpu:1", [[1f]], 1, 1));

        var error = await Assert.ThrowsAsync<FoundryException>(() =>
            fixture.Service.SearchAsync(fixture.Storage, "docs", "query"));

        Assert.Equal(ErrorCode.InternalError, error.ErrorCode);
    }

    [Fact]
    public async Task Search_ChangedCanonicalResolutionFailsBeforeInference()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "doc.txt"), "document");
        await fixture.CreateAsync();
        fixture.Embedding.ClearReceivedCalls();
        fixture.Catalog.GetAsync("embedding-cpu:1", Arg.Any<CancellationToken>())
            .Returns(new ModelDetail { Id = "different-cpu:2", Alias = "embedding", DisplayName = "Embedding", Type = ModelType.Embedding, Cached = true });

        var error = await Assert.ThrowsAsync<FoundryException>(() =>
            fixture.Service.SearchAsync(fixture.Storage, "docs", "query"));

        Assert.Equal(ErrorCode.InvalidArgument, error.ErrorCode);
        Assert.Empty(fixture.Embedding.ReceivedCalls());
    }

    [Theory]
    [InlineData("format")]
    [InlineData("dimensions")]
    [InlineData("path")]
    [InlineData("prefix")]
    [InlineData("json")]
    [InlineData("chunk")]
    [InlineData("overlap")]
    [InlineData("filter")]
    public async Task Search_CorruptIndexFailsBeforeModelOperations(string corruption)
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "doc.txt"), "document");
        await fixture.CreateAsync();
        var json = JsonNode.Parse(await File.ReadAllTextAsync(fixture.IndexPath))!;
        switch (corruption)
        {
            case "format":
                json["format"] = 123;
                break;
            case "dimensions":
                json["dimensions"] = 3;
                break;
            case "path":
                json["files"]![0]!["path"] = "../outside.txt";
                break;
            case "prefix":
                json["queryPrefix"] = new string('x', 257);
                break;
            case "chunk":
                json["chunkBytes"] = 0;
                break;
            case "overlap":
                json["overlapBytes"] = 1024;
                break;
            case "filter":
                json["include"] = new JsonArray("../outside/*.md");
                break;
        }
        await File.WriteAllTextAsync(fixture.IndexPath, corruption == "json" ? "{invalid" : json.ToJsonString());
        fixture.Catalog.ClearReceivedCalls();
        fixture.Embedding.ClearReceivedCalls();

        var error = await Assert.ThrowsAsync<FoundryException>(() =>
            fixture.Service.SearchAsync(fixture.Storage, "docs", "query"));

        Assert.Equal(ErrorCode.FileIoError, error.ErrorCode);
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        Assert.Empty(fixture.Embedding.ReceivedCalls());
    }

    [Fact]
    public async Task Update_LockedIndexFailsWithoutModelOperations()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "doc.txt"), "document");
        await fixture.CreateAsync();
        fixture.Catalog.ClearReceivedCalls();
        fixture.Embedding.ClearReceivedCalls();
        using var heldLock = new FileStream(fixture.IndexPath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var error = await Assert.ThrowsAsync<FoundryException>(() =>
            fixture.Service.UpdateAsync(fixture.Storage, "docs"));

        Assert.Equal(ErrorCode.FileIoError, error.ErrorCode);
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        Assert.Empty(fixture.Embedding.ReceivedCalls());
    }

    [Fact]
    public async Task Update_MissingSourceDirectoryDoesNotPruneExistingIndex()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(Path.Combine(fixture.Source, "doc.txt"), "document");
        await fixture.CreateAsync();
        var before = await File.ReadAllBytesAsync(fixture.IndexPath);
        Directory.Move(fixture.Source, fixture.Source + "-moved");

        var error = await Assert.ThrowsAsync<FoundryException>(() =>
            fixture.Service.UpdateAsync(fixture.Storage, "docs", prune: true));

        Assert.Equal(ErrorCode.FileIoError, error.ErrorCode);
        Assert.Equal(before, await File.ReadAllBytesAsync(fixture.IndexPath));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task Update_PruneWithMissingSourceIsDirectoryRejectsIndexWithoutMutationOrModelCalls(
        int format, bool directorySource)
    {
        using var fixture = new Fixture();
        var sourcePath = Path.Combine(fixture.Source, "doc.txt");
        await File.WriteAllTextAsync(sourcePath, "document");
        await fixture.Service.CreateAsync(fixture.Storage,
            new IndexCreateOptions("docs", directorySource ? fixture.Source : sourcePath, "embedding"));
        var stored = JsonNode.Parse(await File.ReadAllTextAsync(fixture.IndexPath))!.AsObject();
        stored["format"] = format;
        Assert.True(stored.Remove("sourceIsDirectory"));
        await File.WriteAllTextAsync(fixture.IndexPath, stored.ToJsonString());
        var malformedBytes = await File.ReadAllBytesAsync(fixture.IndexPath);
        fixture.Catalog.ClearReceivedCalls();
        fixture.Embedding.ClearReceivedCalls();

        var error = await Assert.ThrowsAsync<FoundryException>(() =>
            fixture.Service.UpdateAsync(fixture.Storage, "docs", prune: true));

        Assert.Equal(ErrorCode.FileIoError, error.ErrorCode);
        Assert.Equal(malformedBytes, await File.ReadAllBytesAsync(fixture.IndexPath));
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        Assert.Empty(fixture.Embedding.ReceivedCalls());
    }

    [Fact]
    public async Task Update_PruneAllFilesKeepsAnEmptySearchableIndexWithoutStartingModel()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Source, "doc.txt");
        await File.WriteAllTextAsync(path, "document");
        await fixture.CreateAsync();
        File.Delete(path);
        fixture.Catalog.ClearReceivedCalls();
        fixture.Embedding.ClearReceivedCalls();

        var updated = await fixture.Service.UpdateAsync(fixture.Storage, "docs", prune: true);
        var searched = await fixture.Service.SearchAsync(fixture.Storage, "docs", "query");

        Assert.Equal(0, updated.Passages);
        Assert.Equal(1, updated.PrunedFiles);
        Assert.Empty(searched.Matches);
        Assert.Empty(fixture.Catalog.ReceivedCalls());
        Assert.Empty(fixture.Embedding.ReceivedCalls());
    }

    [Fact]
    public async Task Create_CancelledBeforeStartDoesNotCreateStorageOrCallModel()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Service.CreateAsync(fixture.Storage,
                new IndexCreateOptions("docs", fixture.Source, "embedding"), cancellationToken: cancellation.Token));

        Assert.False(Directory.Exists(fixture.Storage));
        Assert.Empty(fixture.Catalog.ReceivedCalls());
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "foundry-index-core-" + Guid.NewGuid().ToString("N"));
        public string Source => Path.Combine(_root, "source");
        public string Storage => Path.Combine(_root, "indexes");
        public string IndexPath => Path.Combine(Storage, "docs.json");
        public IModelCatalogService Catalog { get; } = Substitute.For<IModelCatalogService>();
        public IEmbeddingService Embedding { get; } = Substitute.For<IEmbeddingService>();
        public LocalIndexService Service { get; }

        public Fixture()
        {
            Directory.CreateDirectory(Source);
            var detail = new ModelDetail { Id = "embedding-cpu:1", Alias = "embedding", DisplayName = "Embedding", Type = ModelType.Embedding, Cached = true };
            Catalog.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(detail);
            ResetEmbeddings();
            Service = new LocalIndexService(Catalog, Embedding);
        }

        public Task<IndexBuildResult> CreateAsync() =>
            Service.CreateAsync(Storage, new IndexCreateOptions("docs", Source, "embedding"));

        public void ResetEmbeddings() =>
            Embedding.GenerateAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
                .Returns(call => new EmbeddingResult("embedding-cpu:1",
                    ((IReadOnlyList<string>)call[1]).Select(_ => new[] { 1f, 0f }).ToArray(), 1, 1));

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
