// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Models;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Cli.Commands.Predictive;

internal static class PredictiveCommandTree
{
    public static Command BuildRank(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("rank", "Rank candidate answers by relevance using a local ranking model");
        var model = ModelArgument("Ranking");
        var answer = new Option<string[]>("--answer")
        {
            Description = "Candidate answer text; repeat for each candidate.",
            HelpName = "text",
            Arity = ArgumentArity.OneOrMore,
            AllowMultipleArgumentsPerToken = false,
        };
        var question = new Option<string?>("--question")
        {
            Description = "Optional question or prompt.",
            HelpName = "text",
        };
        var context = new Option<string?>("--context")
        {
            Description = "Arbitrary JSON context.",
            HelpName = "json",
        };
        var temperature = TemperatureOption(decision: false);
        var file = FileOption();
        var stdin = StdinOption();
        command.Add(model);
        command.Add(answer);
        command.Add(question);
        command.Add(context);
        command.Add(temperature);
        command.Add(file);
        command.Add(stdin);
        command.SetAction(async (parse, ct) =>
        {
            RequireValuePerOccurrence(parse, "--answer");
            using var stdinReader = parse.GetValue(stdin) ? PredictiveInput.CreateStandardInputReader() : null;
            var request = await PredictiveInput.ReadRankingAsync(
                parse.GetValue(answer) ?? [],
                parse.GetValue(question),
                parse.GetValue(context),
                parse.GetValue(temperature),
                parse.GetValue(file),
                parse.GetValue(stdin),
                stdinReader ?? Console.In,
                Console.IsInputRedirected,
                ct).ConfigureAwait(false);
            return await RunAsync(
                serviceFactory,
                parse.GetValue(Program.OutputOption),
                parse.GetValue(model)!,
                ModelType.Ranking,
                async (service, id, token) => await service.RankAsync(id, request, token).ConfigureAwait(false),
                RenderRanking,
                ct).ConfigureAwait(false);
        });
        return command;
    }

    public static Command BuildDecide(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("decide", "Evaluate predicate, choice, and score questions using a local decision model");
        var model = ModelArgument("Decision");
        var state = new Option<string?>("--state")
        {
            Description = "Arbitrary JSON state.",
            HelpName = "json",
        };
        var noul = new Option<string[]>("--noul")
        {
            Description = "Predicate (noul) question as id=instructions; returns the probability that it is true.",
            HelpName = "id=instructions",
            Arity = ArgumentArity.OneOrMore,
            AllowMultipleArgumentsPerToken = false,
        };
        var choice = new Option<string[]>("--choice")
        {
            Description = """Choice question; for example: --choice 'team={"sales":"Sales","support":"Support"}'.""",
            HelpName = "id=json",
            Arity = ArgumentArity.OneOrMore,
            AllowMultipleArgumentsPerToken = false,
        };
        var score = new Option<string[]>("--score")
        {
            Description = """Ordered score question; for example: --score 'priority=["low","high"]'.""",
            HelpName = "id=json",
            Arity = ArgumentArity.OneOrMore,
            AllowMultipleArgumentsPerToken = false,
        };
        var temperature = TemperatureOption(decision: true);
        var file = FileOption();
        var stdin = StdinOption();
        command.Add(model);
        command.Add(state);
        command.Add(noul);
        command.Add(choice);
        command.Add(score);
        command.Add(temperature);
        command.Add(file);
        command.Add(stdin);
        command.SetAction(async (parse, ct) =>
        {
            RequireValuePerOccurrence(parse, "--noul", "--choice", "--score");
            using var stdinReader = parse.GetValue(stdin) ? PredictiveInput.CreateStandardInputReader() : null;
            var request = await PredictiveInput.ReadDecisionAsync(
                parse.GetValue(state),
                parse.GetValue(noul) ?? [],
                parse.GetValue(choice) ?? [],
                parse.GetValue(score) ?? [],
                parse.GetValue(temperature),
                parse.GetValue(file),
                parse.GetValue(stdin),
                stdinReader ?? Console.In,
                Console.IsInputRedirected,
                ct).ConfigureAwait(false);
            return await RunAsync(
                serviceFactory,
                parse.GetValue(Program.OutputOption),
                parse.GetValue(model)!,
                ModelType.Decision,
                async (service, id, token) => await service.DecideAsync(id, request, token).ConfigureAwait(false),
                (renderer, mode, result) => RenderDecision(renderer, mode, result, request),
                ct).ConfigureAwait(false);
        });
        return command;
    }

    private static async Task<int> RunAsync<TResult>(
        Func<OutputMode, ServiceProvider> serviceFactory,
        OutputMode mode,
        string requested,
        ModelType expectedType,
        Func<IPredictiveService, string, CancellationToken, Task<TResult>> invoke,
        Action<IOutputRenderer, OutputMode, TResult> render,
        CancellationToken cancellationToken)
    {
        await using var services = serviceFactory(mode);
        var predictive = services.GetRequiredService<IPredictiveService>();
        await predictive.EnsureSupportedAsync(cancellationToken).ConfigureAwait(false);
        var catalog = services.GetRequiredService<IModelCatalogService>();
        var detail = await ModelResolution.ResolveNonInteractiveAsync(
            catalog, requested, cancellationToken).ConfigureAwait(false);
        if (detail.Type != expectedType)
        {
            var label = expectedType == ModelType.Ranking ? "ranking" : "decision";
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"'{detail.Alias}' is not a {label} model.",
                $"Use 'foundry model list --type {label}' to find {label} models.");
        }
        await ModelPreparation.EnsureCachedAndLoadedAsync(
            services, catalog, detail, cancellationToken, showLoadingStatus: true).ConfigureAwait(false);
        services.GetRequiredService<IOutputRenderer>().RenderActionHeader("Running", detail.Alias);
        var result = await invoke(
            predictive, detail.Id, cancellationToken).ConfigureAwait(false);
        render(services.GetRequiredService<IOutputRenderer>(), mode, result);
        return 0;
    }

    private static void RenderRanking(IOutputRenderer renderer, OutputMode mode, RankingResult result)
    {
        var ranked = result.Ranked.OrderBy(candidate => candidate.Rank).ToArray();
        if (mode == OutputMode.Json)
        {
            var output = new RankingCommandResult(
                result.Model,
                ranked.Select(candidate => new RankingCommandCandidate(
                    candidate.Rank,
                    candidate.Id,
                    candidate.Index,
                    candidate.Candidate,
                    candidate.Probability)).ToArray());
            renderer.RenderJson(output, PredictiveCommandJsonContext.Default.RankingCommandResult);
            return;
        }
        renderer.RenderTable(ranked,
        [
            new TableColumn<RankingCandidate>("Rank", candidate => candidate.Rank.ToString(CultureInfo.InvariantCulture)),
            new TableColumn<RankingCandidate>("Candidate", candidate => candidate.Candidate),
            new TableColumn<RankingCandidate>("Probability", candidate => candidate.Probability.ToString("0.######", CultureInfo.InvariantCulture)),
        ]);
    }

    private static void RenderDecision(
        IOutputRenderer renderer,
        OutputMode mode,
        DecisionResult result,
        DecisionRequest request)
    {
        if (mode == OutputMode.Json)
        {
            var output = new DecisionCommandResult(
                result.Model,
                result.Answers,
                new DecisionCommandUsage(result.Usage.BillingUnits));
            renderer.RenderJson(output, PredictiveCommandJsonContext.Default.DecisionCommandResult);
            return;
        }
        var rows = request.Questions.Select(pair =>
            new DecisionRow(pair.Key, pair.Value, result.Answers[pair.Key])).ToArray();
        renderer.RenderTable(rows,
        [
            new TableColumn<DecisionRow>("Question", row => row.Id),
            new TableColumn<DecisionRow>("Type", row => row.Answer.Type),
            new TableColumn<DecisionRow>("Value", row => FormatValue(row.Question, row.Answer)),
            new TableColumn<DecisionRow>("Confidence", row => row.Answer.Confidence?.ToString("0.######", CultureInfo.InvariantCulture) ?? "—"),
            new TableColumn<DecisionRow>("Details", row => FormatDetails(row.Answer)),
        ]);
    }

    private static string FormatValue(DecisionQuestion question, DecisionAnswer answer) => answer.Type switch
    {
        "noul" => answer.Noul?.ToString("0.######", CultureInfo.InvariantCulture) ?? "—",
        "choice" => FormatChoice(question, answer),
        "score" => FormatScore(question, answer),
        _ => "—",
    };

    private static string FormatChoice(DecisionQuestion question, DecisionAnswer answer)
    {
        if (answer.Choice is not { } choice)
        {
            return "—";
        }
        var label = answer.Legend is not null && answer.Legend.TryGetValue(choice, out var resultLabel)
            ? resultLabel
            : ChoiceLabel(question, choice);
        return string.IsNullOrEmpty(label) || string.Equals(label, choice, StringComparison.Ordinal)
            ? choice
            : $"{choice} ({label})";
    }

    private static string? ChoiceLabel(DecisionQuestion question, string choice)
    {
        if (question.Criteria is not { ValueKind: System.Text.Json.JsonValueKind.Object } criteria ||
            !criteria.TryGetProperty(choice, out var label))
        {
            return null;
        }
        return label.ValueKind == System.Text.Json.JsonValueKind.String
            ? label.GetString()
            : label.GetRawText();
    }

    private static string FormatScore(DecisionQuestion question, DecisionAnswer answer)
    {
        if (answer.Score is not { } score)
        {
            return "—";
        }
        var value = score.ToString("0.######", CultureInfo.InvariantCulture);
        var labels = ScoreLabels(question, answer);
        var scale = string.Join(" / ", labels);
        return scale.Length == 0 ? value : $"{value} ({scale})";
    }

    private static IEnumerable<string> ScoreLabels(DecisionQuestion question, DecisionAnswer answer)
    {
        if (question.Criteria is { ValueKind: System.Text.Json.JsonValueKind.Array } criteria)
        {
            return criteria.EnumerateArray().Select((item, index) =>
                answer.Legend is not null &&
                answer.Legend.TryGetValue(index.ToString(CultureInfo.InvariantCulture), out var label)
                    ? label
                    : item.ValueKind == System.Text.Json.JsonValueKind.String
                        ? item.GetString()!
                        : item.GetRawText());
        }
        return answer.Legend is { Count: > 0 }
            ? answer.Legend
                .OrderBy(pair => int.TryParse(pair.Key, CultureInfo.InvariantCulture, out var index)
                    ? index
                    : int.MaxValue)
                .Select(pair => pair.Value)
            : [];
    }

    private static string FormatDetails(DecisionAnswer answer) =>
        answer.Probabilities is not { Count: > 0 }
            ? "—"
            : string.Join(", ", answer.Probabilities
                .OrderBy(
                    pair => answer.Type == "score" &&
                        int.TryParse(pair.Key, CultureInfo.InvariantCulture, out var index)
                            ? index
                            : int.MaxValue)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key}={pair.Value.ToString("0.######", CultureInfo.InvariantCulture)}"));

    private static Argument<string> ModelArgument(string label) =>
        new("model") { Description = $"{label} model alias or variant id." };

    private static Option<float?> TemperatureOption(bool decision) =>
        new("--temperature")
        {
            Description = decision
                ? "Override request temperature; decision models require exactly 1.0."
                : "Override request temperature; must be greater than 0 and at most 100.",
            HelpName = "value",
        };

    private static Option<string?> FileOption() =>
        new("--file", "-f") { Description = "Read a complete UTF-8 request JSON object.", HelpName = "path" };

    private static Option<bool> StdinOption() =>
        new("--stdin") { Description = "Read a complete request JSON object from redirected standard input." };

    private static void RequireValuePerOccurrence(ParseResult parse, params string[] optionNames)
    {
        var names = optionNames.ToHashSet(StringComparer.Ordinal);
        for (var index = 0; index < parse.Tokens.Count; index++)
        {
            var token = parse.Tokens[index];
            if (token.Type != TokenType.Option || !names.Contains(token.Value))
            {
                continue;
            }
            if (index + 1 >= parse.Tokens.Count || parse.Tokens[index + 1].Type != TokenType.Argument)
            {
                throw new FoundryException(
                    ErrorCode.InvalidArgument,
                    $"{token.Value} requires a value for every occurrence.");
            }
        }
    }

    private sealed record DecisionRow(string Id, DecisionQuestion Question, DecisionAnswer Answer);
}
