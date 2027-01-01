// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Predictive;
using Foundry.Core.Errors;

namespace Foundry.Cli.Tests.Commands.Predictive;

[Trait("Category", "Unit")]
public sealed class PredictiveInputTests
{
    [Fact]
    public async Task Ranking_FlagsParseJsonContext()
    {
        var request = await PredictiveInput.ReadRankingAsync(
            ["first", "second"], "Best?", """{"region":"us"}""", 0.2f,
            null, false, new StringReader(""), false, CancellationToken.None);

        Assert.Equal(2, request.Answers.Count);
        Assert.Equal("us", request.Context!.Value.GetProperty("region").GetString());
    }

    [Fact]
    public async Task Ranking_JsonInputParsesCompleteContract()
    {
        var request = await PredictiveInput.ReadRankingAsync(
            [], null, null, null, null, true,
            new StringReader("""{"question":"Best?","answers":["a","b"],"temperature":0.1}"""),
            true, CancellationToken.None);

        Assert.Equal("Best?", request.Question);
        Assert.Equal(["a", "b"], request.Answers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ranking_JsonInputAllowsTemperatureOverride(bool stdin)
    {
        var path = Path.GetFullPath($".predictive-{Guid.NewGuid():N}.json");
        const string json = """{"answers":["a"],"temperature":0.1}""";
        try
        {
            if (!stdin)
            {
                await File.WriteAllTextAsync(path, json);
            }

            var request = await PredictiveInput.ReadRankingAsync(
                [], null, null, 0.5f, stdin ? null : path, stdin,
                new StringReader(json), stdin, CancellationToken.None);

            Assert.Equal(0.5f, request.Temperature);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Decision_FileInputAllowsTemperatureOverride()
    {
        var path = Path.GetFullPath($".predictive-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(
                path,
                """{"questions":{"q":{"type":"noul"}},"temperature":0.5}""");

            var request = await PredictiveInput.ReadDecisionAsync(
                null, [], [], [], 1f, path, false,
                new StringReader(""), false, CancellationToken.None);

            Assert.Equal(1f, request.Temperature);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Decision_FileInputParsesCompleteContract()
    {
        var path = Path.GetFullPath($".predictive-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(
                path,
                """{"questions":{"route":{"type":"choice","criteria":{"sales":"Sales","support":"Support"}}}}""");

            var request = await PredictiveInput.ReadDecisionAsync(
                null, [], [], [], null, path, false,
                new StringReader(""), false, CancellationToken.None);

            Assert.Equal("choice", request.Questions["route"].Type);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("""{"questions":{"q":{"type":"choice","criteria":{"a":"A"}},"q":{"type":"score","criteria":["low"]}}}""")]
    [InlineData("""{"model":"kev","questions":{"q":{"type":"noul","instructions":"Answer"}}}""")]
    [InlineData("""{"Model":"kev","questions":{"q":{"type":"noul","instructions":"Answer"}}}""")]
    [InlineData("""{"questions":{"first":{"type":"noul","instructions":"First"}},"Questions":{"second":{"type":"noul","instructions":"Second"}}}""")]
    [InlineData("""{"Questions":{"q":{"type":"noul","instructions":"First"},"q":{"type":"noul","instructions":"Second"}}}""")]
    [InlineData("""{"questions":{}}""")]
    public async Task Decision_MalformedOrSparseJsonRejected(string json)
    {
        await Assert.ThrowsAsync<FoundryException>(() =>
            PredictiveInput.ReadDecisionAsync(
                null, [], [], [], null, null, true,
                new StringReader(json), true, CancellationToken.None));
    }

    [Fact]
    public async Task Decision_FlagsParseAllQuestionTypes()
    {
        var request = await PredictiveInput.ReadDecisionAsync(
            """{"ticket":1}""",
            ["escalate=Escalate this ticket?"],
            ["""team={"sales":"Sales","support":"Support"}"""],
            ["""priority=["low","medium","high"]"""],
            1f, null, false, new StringReader(""), false, CancellationToken.None);

        Assert.Equal(3, request.Questions.Count);
        Assert.Equal("noul", request.Questions["escalate"].Type);
        Assert.Equal("choice", request.Questions["team"].Type);
        Assert.Equal("score", request.Questions["priority"].Type);
    }

    [Fact]
    public async Task InputModesAreMutuallyExclusive()
    {
        var exception = await Assert.ThrowsAsync<FoundryException>(() =>
            PredictiveInput.ReadRankingAsync(
                ["a"], null, null, null, "request.json", false,
                new StringReader(""), false, CancellationToken.None));

        Assert.Contains("--answer", exception.Message);
        Assert.Contains("--file", exception.Message);
    }

    [Fact]
    public async Task MissingInputIsDistinctFromConflictingInput()
    {
        var exception = await Assert.ThrowsAsync<FoundryException>(() =>
            PredictiveInput.ReadRankingAsync(
                [], null, null, 0.5f, null, false,
                new StringReader(""), false, CancellationToken.None));

        Assert.Contains("Missing predictive input", exception.Message);
    }

    [Theory]
    [InlineData(false, "", "empty")]
    [InlineData(true, "", "empty")]
    [InlineData(false, "request\0.json", "request")]
    [InlineData(true, "request\0.json", "request")]
    public async Task ReadInput_InvalidFilePath_ReportsInvalidArgument(
        bool decision, string path, string diagnostic)
    {
        using var reader = new StringReader("");

        var exception = await Assert.ThrowsAsync<FoundryException>(async () =>
        {
            if (decision)
            {
                await PredictiveInput.ReadDecisionAsync(
                    null, [], [], [], null, path, false,
                    reader, false, CancellationToken.None);
            }
            else
            {
                await PredictiveInput.ReadRankingAsync(
                    [], null, null, null, path, false,
                    reader, false, CancellationToken.None);
            }
        });

        Assert.Equal(ErrorCode.InvalidArgument, exception.ErrorCode);
        Assert.Contains("file", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(diagnostic, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingFileNamesRequestedPath(bool missingParent)
    {
        var parent = Path.GetFullPath($".predictive-{Guid.NewGuid():N}");
        var path = Path.Combine(parent, "request.json");
        try
        {
            if (!missingParent)
            {
                Directory.CreateDirectory(parent);
            }

            var exception = await Assert.ThrowsAsync<FoundryException>(() =>
                PredictiveInput.ReadRankingAsync(
                    [], null, null, null, path, false,
                    new StringReader(""), false, CancellationToken.None));

            Assert.Contains(path, exception.Message);
            Assert.Contains("does not exist", exception.Message);
        }
        finally
        {
            if (Directory.Exists(parent))
            {
                Directory.Delete(parent, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DirectoryInputIsReportedAsUnreadable()
    {
        var path = Path.GetFullPath($".predictive-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        try
        {
            var exception = await Assert.ThrowsAsync<FoundryException>(() =>
                PredictiveInput.ReadRankingAsync(
                    [], null, null, null, path, false,
                    new StringReader(""), false, CancellationToken.None));

            Assert.Contains(path, exception.Message);
            Assert.Contains("could not be read", exception.Message);
        }
        finally
        {
            Directory.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Utf16BomInputIsRejectedInsteadOfReplaced(bool fileInput)
    {
        var bytes = new byte[] { 0xff, 0xfe, 0x22, 0x00, 0x00, 0xd8, 0x22, 0x00 };
        var path = Path.GetFullPath($".predictive-{Guid.NewGuid():N}.json");
        try
        {
            if (fileInput)
            {
                await File.WriteAllBytesAsync(path, bytes);
            }
            using var stream = new MemoryStream(bytes);
            using var reader = PredictiveInput.CreateStandardInputReader(stream);

            var exception = await Assert.ThrowsAsync<FoundryException>(() =>
                PredictiveInput.ReadRankingAsync(
                    [], null, null, null, fileInput ? path : null, !fileInput,
                    reader, inputRedirected: !fileInput, CancellationToken.None));

            Assert.Contains("valid UTF-8", exception.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Utf8BomInputIsAccepted()
    {
        var json = """{"answers":["a"]}""";
        var bytes = new byte[] { 0xef, 0xbb, 0xbf }
            .Concat(System.Text.Encoding.UTF8.GetBytes(json))
            .ToArray();
        using var stream = new MemoryStream(bytes);
        using var reader = PredictiveInput.CreateStandardInputReader(stream);

        var request = await PredictiveInput.ReadRankingAsync(
            [], null, null, null, null, true,
            reader, inputRedirected: true, CancellationToken.None);

        Assert.Equal(["a"], request.Answers);
    }

    [Fact]
    public async Task JsonInputOverOneMegacharacterIsRejectedBeforeParsing()
    {
        var input = new string(' ', 1024 * 1024 + 1);

        var error = await Assert.ThrowsAsync<FoundryException>(() =>
            PredictiveInput.ReadRankingAsync(
                [], null, null, null, null, true,
                new StringReader(input), true, CancellationToken.None));

        Assert.Contains("cannot exceed", error.Message);
    }
}
