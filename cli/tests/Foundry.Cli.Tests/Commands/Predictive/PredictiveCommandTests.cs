// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Cli.Commands.Predictive;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Predictive;

[Trait("Category", "Unit")]
public sealed class PredictiveCommandTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rank_AutoLoadsAndRenders(bool json)
    {
        var (catalog, predictive) = Services(ModelType.Ranking);
        predictive.RankAsync("model-cpu:1", Arg.Any<RankingRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RankingResult(
                "model-cpu:1",
                [new RankingCandidate(1, "1", 1, "[best]", 0.75)]));
        var args = new List<string> { "rank", "model", "--answer", "first", "--answer", "[best]" };
        if (json)
        {
            args.AddRange(["--output", "json"]);
        }

        var (code, output) = await InvokeAsync(catalog, predictive, args.ToArray());

        Assert.Equal(0, code);
        await catalog.Received(1).LoadAsync("model-cpu:1", Arg.Any<CancellationToken>());
        if (json)
        {
            using var document = JsonDocument.Parse(output);
            Assert.Equal("[best]", document.RootElement.GetProperty("ranked")[0].GetProperty("candidate").GetString());
        }
        else
        {
            Assert.Contains("[best]", output);
            Assert.Contains("0.75", output);
            Assert.Contains("Loading model", output);
            Assert.Contains("Running model", output);
        }
    }

    [Theory]
    [InlineData("rank", "greater than 0", "--answer <text>")]
    [InlineData("decide", "exactly 1.0", "team={\"sales\":\"Sales\",\"support\":\"Support\"}")]
    public async Task HelpExplainsInputsAndTemperature(string command, string temperature, string example)
    {
        var (catalog, predictive) = Services(
            command == "rank" ? ModelType.Ranking : ModelType.Decision);
        var standardOutput = new StringWriter();
        var previousOutput = Console.Out;

        int code;
        try
        {
            Console.SetOut(standardOutput);
            (code, _) = await InvokeAsync(catalog, predictive, [command, "--help"]);
        }
        finally
        {
            Console.SetOut(previousOutput);
        }

        Assert.Equal(0, code);
        Assert.Contains(temperature, standardOutput.ToString());
        Assert.Contains(example, standardOutput.ToString());
    }

    [Fact]
    public async Task Rank_SortsTextAndJsonByRank()
    {
        var (catalog, predictive) = Services(ModelType.Ranking);
        predictive.RankAsync("model-cpu:1", Arg.Any<RankingRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RankingResult(
                "model-cpu:1",
                [
                    new RankingCandidate(2, "0", 0, "first", 0.25),
                    new RankingCandidate(1, "1", 1, "second", 0.75),
                ]));

        var (jsonCode, json) = await InvokeAsync(
            catalog, predictive,
            ["rank", "model", "--answer", "first", "--answer", "second", "--output", "json"]);
        var (textCode, text) = await InvokeAsync(
            catalog, predictive,
            ["rank", "model", "--answer", "first", "--answer", "second"]);

        Assert.Equal(0, jsonCode);
        Assert.Equal(0, textCode);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(1, document.RootElement.GetProperty("ranked")[0].GetProperty("rank").GetInt32());
        Assert.True(text.IndexOf("second", StringComparison.Ordinal) <
            text.IndexOf("first", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Decide_RendersTypedAnswersAsJson()
    {
        var (catalog, predictive) = Services(ModelType.Decision);
        predictive.DecideAsync("model-cpu:1", Arg.Any<DecisionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new DecisionResult(
                "model-cpu:1",
                new Dictionary<string, DecisionAnswer>
                {
                    ["route"] = new("choice", null, "support", null, 0.9, null, null),
                },
                new DecisionUsage(1)));

        var (code, output) = await InvokeAsync(
            catalog,
            predictive,
            ["decide", "model", "--choice", """route={"sales":"Sales","support":"Support"}""", "--output", "json"]);

        Assert.Equal(0, code);
        using var document = JsonDocument.Parse(output);
        Assert.Equal("support", document.RootElement.GetProperty("answers").GetProperty("route").GetProperty("choice").GetString());
    }

    [Fact]
    public async Task Decide_TextIncludesChoiceLabelScoreScaleAndProbabilities()
    {
        var (catalog, predictive) = Services(ModelType.Decision);
        predictive.DecideAsync("model-cpu:1", Arg.Any<DecisionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new DecisionResult(
                "model-cpu:1",
                new Dictionary<string, DecisionAnswer>
                {
                    ["priority"] = new(
                        "score", null, null, 1.37, 0.8,
                        new Dictionary<string, double> { ["10"] = 0.1, ["2"] = 0.9 },
                        new Dictionary<string, string> { ["2"] = "high" }),
                    ["team"] = new(
                        "choice", null, "support", null, 0.9,
                        new Dictionary<string, double> { ["sales"] = 0.1, ["support"] = 0.9 },
                        null),
                },
                new DecisionUsage(0)));

        var (code, output) = await InvokeAsync(
            catalog,
            predictive,
            [
                "decide", "model",
                "--choice", """team={"sales":"Sales","support":"Support"}""",
                "--score", """priority=["low","medium","high"]""",
            ]);

        Assert.Equal(0, code);
        Assert.Contains("support (Support)", output);
        Assert.Contains("1.37", output);
        Assert.Contains("low", output);
        Assert.Contains("medium", output);
        Assert.Contains("high", output);
        Assert.Contains("sales=0.1", output);
        Assert.Contains("support=0.9", output);
        Assert.True(output.IndexOf("team", StringComparison.Ordinal) <
            output.IndexOf("priority", StringComparison.Ordinal));
        Assert.True(output.IndexOf("2=0.9", StringComparison.Ordinal) <
            output.IndexOf("10=0.1", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("rank", ModelType.Decision)]
    [InlineData("decide", ModelType.Ranking)]
    public async Task WrongModelTypeRejectsBeforeLifecycle(string command, ModelType actual)
    {
        var (catalog, predictive) = Services(actual);
        var args = command == "rank"
            ? new[] { "rank", "model", "--answer", "a" }
            : new[] { "decide", "model", "--noul", "q=Answer?" };

        var (code, _) = await InvokeAsync(catalog, predictive, args);

        Assert.Equal(2, code);
        await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await predictive.DidNotReceive().RankAsync(
            Arg.Any<string>(), Arg.Any<RankingRequest>(), Arg.Any<CancellationToken>());
        await predictive.DidNotReceive().DecideAsync(
            Arg.Any<string>(), Arg.Any<DecisionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MalformedInputRejectsBeforeCatalog()
    {
        var (catalog, predictive) = Services(ModelType.Ranking);

        var (code, _) = await InvokeAsync(catalog, predictive, ["rank", "model", "--context", "{", "--answer", "a"]);

        Assert.Equal(2, code);
        Assert.Empty(catalog.ReceivedCalls());
        Assert.Empty(predictive.ReceivedCalls());
    }

    [Theory]
    [InlineData("rank", "--answer", "first")]
    [InlineData("decide", "--noul", "q=Question?")]
    [InlineData("decide", "--choice", """q={"a":"A"}""")]
    [InlineData("decide", "--score", """q=["low","high"]""")]
    public async Task RepeatedOptionMissingFinalValueRejectsBeforeCatalog(
        string command,
        string option,
        string value)
    {
        var (catalog, predictive) = Services(
            command == "rank" ? ModelType.Ranking : ModelType.Decision);

        var (code, _) = await InvokeAsync(
            catalog, predictive, [command, "model", option, value, option]);

        Assert.NotEqual(0, code);
        Assert.Empty(catalog.ReceivedCalls());
        Assert.Empty(predictive.ReceivedCalls());
    }

    [Fact]
    public async Task UnsupportedDaemonRejectsBeforeCatalogClassification()
    {
        var (catalog, predictive) = Services(ModelType.Unknown);
        predictive.EnsureSupportedAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new FoundryException(
                ErrorCode.InvalidArgument,
                "The running daemon does not support predictive operations.",
                "Run 'foundry server restart' to use the daemon bundled with this CLI.")));

        var (code, output) = await InvokeAsync(
            catalog, predictive, ["rank", "model", "--answer", "a"]);

        Assert.Equal(2, code);
        Assert.Contains("server restart", output);
        Assert.Empty(catalog.ReceivedCalls());
    }

    [Fact]
    public async Task StandardInputReaderRejectsInvalidUtf8()
    {
        using var stream = new MemoryStream([0xff]);
        using var reader = PredictiveInput.CreateStandardInputReader(stream);

        var exception = await Assert.ThrowsAsync<FoundryException>(() =>
            PredictiveInput.ReadRankingAsync(
                [], null, null, null, null, stdin: true, reader, inputRedirected: true, CancellationToken.None));

        Assert.Equal(ErrorCode.InvalidArgument, exception.ErrorCode);
    }

    private static (IModelCatalogService Catalog, IPredictiveService Predictive) Services(ModelType type)
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("model", Arg.Any<CancellationToken>()).Returns(new ModelDetail
        {
            Id = "model-cpu:1",
            Alias = "model",
            DisplayName = "Model",
            Type = type,
            Cached = true,
        });
        var predictive = Substitute.For<IPredictiveService>();
        predictive.EnsureSupportedAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        return (catalog, predictive);
    }

    private static async Task<(int Code, string Output)> InvokeAsync(
        IModelCatalogService catalog, IPredictiveService predictive, string[] args)
    {
        var output = new StringWriter();
        var console = new TestConsole();
        Func<OutputMode, ServiceProvider> factory = mode =>
        {
            var services = new ServiceCollection();
            services.AddSingleton(catalog);
            services.AddSingleton(predictive);
            services.AddSingleton<IOutputRenderer>(mode == OutputMode.Json
                ? new JsonRenderer(output)
                : new Foundry.Cli.Output.TextRenderer(console, output));
            return services.BuildServiceProvider();
        };
        var root = Program.BuildRootCommand(factory);
        var code = await Program.InvokeAsync(args, output, root);
        return (code, output + console.Output);
    }
}
