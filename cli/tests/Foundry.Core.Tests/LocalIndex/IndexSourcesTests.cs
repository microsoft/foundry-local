// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using Foundry.Core.Errors;
using Foundry.Core.LocalIndex;

namespace Foundry.Core.Tests.LocalIndex;

[Collection(nameof(IndexSourcesGitCollection))]
public sealed class IndexSourcesTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("private/*.txt")]
    [InlineData("private/*/secret.md")]
    public async Task Read_PartialExcludesStillTraverseDirectoriesContainingSelectedFiles(string exclude)
    {
        var root = Path.Combine(Path.GetTempPath(), "foundry-index-filter-" + Guid.NewGuid().ToString("N"));
        try
        {
            var nested = Directory.CreateDirectory(Path.Combine(root, "private", "nested")).FullName;
            await File.WriteAllTextAsync(Path.Combine(nested, "keep.md"), "selected");
            await File.WriteAllTextAsync(Path.Combine(nested, "secret.md"), "excluded for one pattern");
            await File.WriteAllTextAsync(Path.Combine(root, "private", "ignored.txt"), "excluded for one pattern");

            var scan = await IndexSources.ReadAsync(root, directory: true,
                new IndexPathFilter(["**/keep.md"], [exclude]));

            Assert.Equal(Path.Combine("private", "nested", "keep.md"), Assert.Single(scan.Files).Path);
        }
        finally
        {
            DeleteRepository(root);
        }
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_ReusesGitAcrossDirectoriesAndPreservesIgnoreRules(bool nestedSource)
    {
        var root = Path.Combine(Path.GetTempPath(), "foundry-index-git-" + Guid.NewGuid().ToString("N"));
        var previousTrace = Environment.GetEnvironmentVariable("GIT_TRACE");
        try
        {
            Directory.CreateDirectory(root);
            await GitAsync(root, ["init", "--quiet"]);
            var source = nestedSource ? Directory.CreateDirectory(Path.Combine(root, "documents")).FullName : root;
            await File.WriteAllTextAsync(Path.Combine(source, ".gitignore"), "ignored/\ntracked.md\n");
            await File.WriteAllTextAsync(Path.Combine(source, "tracked.md"), "ignored even when tracked");
            await GitAsync(root, ["add", "--force", "--", Path.Combine(source, "tracked.md")]);
            Directory.CreateDirectory(Path.Combine(source, "ignored"));
            await File.WriteAllBytesAsync(Path.Combine(source, "ignored", "binary.md"), [0]);
            var expected = new List<string>();
            for (var i = 0; i < 3; i++)
            {
                var directory = Directory.CreateDirectory(Path.Combine(source, $"chapter {i}-\u00e9")).FullName;
                await File.WriteAllTextAsync(Path.Combine(directory, ".gitignore"), "*.md\n!keep*.md\n");
                await File.WriteAllTextAsync(Path.Combine(directory, "excluded.md"), "ignored");
                for (var j = 0; j < 80; j++)
                {
                    var name = $"keep-{j:D3}-{new string('a', 60)}.md";
                    var path = Path.Combine(directory, name);
                    await File.WriteAllTextAsync(path, "document");
                    expected.Add(Path.GetRelativePath(source, path));
                }
                Directory.CreateDirectory(Path.Combine(directory, "empty"));
            }
            var tracePath = Path.Combine(root, "git.trace");
            Environment.SetEnvironmentVariable("GIT_TRACE", tracePath);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            var scan = await IndexSources.ReadAsync(source, directory: true, timeout.Token);

            Assert.Equal(expected.Order(StringComparer.Ordinal), scan.Files.Select(file => file.Path));
            var trace = await File.ReadAllLinesAsync(tracePath);
            Assert.Single(trace, line => line.Contains("built-in:", StringComparison.Ordinal)
                && line.Contains("check-ignore", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_TRACE", previousTrace);
            DeleteRepository(root);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Read_SingleFileHonorsGitIgnoreRules()
    {
        var root = Path.Combine(Path.GetTempPath(), "foundry-index-git-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            await GitAsync(root, ["init", "--quiet"]);
            await File.WriteAllTextAsync(Path.Combine(root, ".gitignore"), "ignored.md\n");
            var ignored = Path.Combine(root, "ignored.md");
            var visible = Path.Combine(root, "visible.md");
            await File.WriteAllTextAsync(ignored, "ignored");
            await File.WriteAllTextAsync(visible, "visible");

            Assert.Empty((await IndexSources.ReadAsync(ignored, directory: false)).Files);
            Assert.Equal("visible.md", Assert.Single(
                (await IndexSources.ReadAsync(visible, directory: false)).Files).Path);
        }
        finally
        {
            DeleteRepository(root);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Read_CancellationStopsAnActiveGitScan()
    {
        var root = Path.Combine(Path.GetTempPath(), "foundry-index-git-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            await GitAsync(root, ["init", "--quiet"]);
            for (var i = 0; i < 240; i++)
            {
                await File.WriteAllTextAsync(Path.Combine(root, $"document-{i:D3}.md"), "document");
            }
            using var cancellation = new CancellationTokenSource();

            var scan = IndexSources.ReadAsync(root, directory: true, cancellation.Token);
            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            DeleteRepository(root);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Read_GitFailureIsReportedWithoutHanging()
    {
        var root = Path.Combine(Path.GetTempPath(), "foundry-index-git-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            await GitAsync(root, ["init", "--quiet"]);
            await File.WriteAllTextAsync(Path.Combine(root, ".git", "config"), "[invalid");
            await File.WriteAllTextAsync(Path.Combine(root, "document.md"), "document");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var exception = await Assert.ThrowsAsync<FoundryException>(() =>
                IndexSources.ReadAsync(root, directory: true, timeout.Token));

            Assert.Equal(ErrorCode.FileIoError, exception.ErrorCode);
            Assert.Contains("ignore rules", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            DeleteRepository(root);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Read_GitUnavailableOnAbsolutePath_ReportsInstallHint()
    {
        var root = Path.Combine(Path.GetTempPath(), "foundry-index-git-" + Guid.NewGuid().ToString("N"));
        var previousPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Directory.CreateDirectory(root);
            await GitAsync(root, ["init", "--quiet"]);
            await File.WriteAllTextAsync(Path.Combine(root, "document.md"), "document");
            Environment.SetEnvironmentVariable("PATH", "." + Path.PathSeparator + root);

            var error = await Assert.ThrowsAsync<FoundryException>(() =>
                IndexSources.ReadAsync(root, directory: true));

            Assert.Equal(ErrorCode.FileIoError, error.ErrorCode);
            Assert.IsType<FileNotFoundException>(error.InnerException);
            Assert.Contains("Install Git", error.Hint);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
            DeleteRepository(root);
        }
    }

    private static async Task GitAsync(
        string root, string[] arguments, CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo("git")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-C");
        start.ArgumentList.Add(root);
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        await output;
        Assert.True(process.ExitCode == 0, await error);
    }

    private static void DeleteRepository(string root)
    {
        if (Directory.Exists(root))
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(root, recursive: true);
        }
    }
}

[CollectionDefinition(nameof(IndexSourcesGitCollection), DisableParallelization = true)]
public sealed class IndexSourcesGitCollection
{
}
