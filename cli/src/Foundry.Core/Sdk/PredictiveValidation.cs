// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Sdk;

public static class PredictiveValidation
{
    public const int MaxStructuredJsonDepth = 60;
    public const int MaxQuestionJsonDepth = 59;

    public static void ValidateRanking(string aliasOrId, RankingRequest request)
    {
        ValidateModel(aliasOrId);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Answers is null || request.Answers.Count == 0)
        {
            Invalid("Ranking requests require at least one answer.");
        }
        if (request.Answers.Any(answer => string.IsNullOrWhiteSpace(answer) || answer.Contains('\0')))
        {
            Invalid("Ranking answers cannot be empty or contain NUL.");
        }
        ValidateTemperature(request.Temperature);
        ValidateJson(request.Context, "context");
    }

    public static void ValidateDecision(string aliasOrId, DecisionRequest request)
    {
        ValidateModel(aliasOrId);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Questions is null || request.Questions.Count == 0)
        {
            Invalid("Decision requests require at least one question.");
        }
        foreach (var (id, question) in request.Questions)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Contains('\0'))
            {
                Invalid("Decision question IDs cannot be empty or contain NUL.");
            }
            if (question is null)
            {
                Invalid($"Decision question '{id}' cannot be null.");
            }
            ValidateQuestion(id, question!);
        }
        ValidateTemperature(request.Temperature);
        if (request.Temperature is { } temperature && temperature != 1)
        {
            Invalid("Decision temperature must be exactly 1.0.");
        }
        ValidateJson(request.State, "state");
    }

    public static void ValidateRankingResult(
        string expectedModel,
        RankingRequest request,
        RankingResult result)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (result is null ||
            string.IsNullOrWhiteSpace(result.Model) ||
            !string.Equals(result.Model, expectedModel, StringComparison.Ordinal) ||
            result.Ranked is null ||
            result.Ranked.Count != request.Answers.Count)
        {
            InvalidResult("The ranking model returned an invalid result.");
        }

        var ranks = new HashSet<int>();
        var indexes = new HashSet<int>();
        foreach (var candidate in result.Ranked)
        {
            if (candidate is null ||
                candidate.Rank < 1 ||
                candidate.Rank > request.Answers.Count ||
                !ranks.Add(candidate.Rank) ||
                candidate.Index < 0 ||
                candidate.Index >= request.Answers.Count ||
                !indexes.Add(candidate.Index) ||
                !string.Equals(candidate.Id, candidate.Index.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
                !string.Equals(candidate.Candidate, request.Answers[candidate.Index], StringComparison.Ordinal) ||
                !double.IsFinite(candidate.Probability) ||
                candidate.Probability is < 0 or > 1)
            {
                InvalidResult("The ranking model returned an invalid candidate.");
            }
        }
    }

    public static void ValidateDecisionResult(
        string expectedModel,
        DecisionRequest request,
        DecisionResult result)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (result is null ||
            string.IsNullOrWhiteSpace(result.Model) ||
            !string.Equals(result.Model, expectedModel, StringComparison.Ordinal) ||
            result.Answers is null ||
            result.Answers.Count != request.Questions.Count ||
            result.Usage is null ||
            result.Usage.BillingUnits < 0 ||
            !result.Answers.Keys.ToHashSet(StringComparer.Ordinal)
                .SetEquals(request.Questions.Keys))
        {
            InvalidResult("The decision model returned an invalid result.");
        }

        foreach (var (id, question) in request.Questions)
        {
            var answer = result.Answers[id];
            if (answer is null || !string.Equals(answer.Type, question.Type, StringComparison.Ordinal))
            {
                InvalidResult($"The decision model returned an invalid answer for '{id}'.");
            }
            ValidateDecisionAnswer(id, question, answer);
        }
    }

    private static void ValidateQuestion(string id, DecisionQuestion question)
    {
        ValidateJson(question.Criteria, $"criteria for '{id}'", MaxQuestionJsonDepth);
        ValidateJson(question.Instructions, $"instructions for '{id}'", MaxQuestionJsonDepth);
        switch (question.Type)
        {
            case "noul":
                if (question.Criteria is { ValueKind: not JsonValueKind.Null })
                {
                    Invalid($"Noul question '{id}' cannot have criteria.");
                }
                break;
            case "choice":
                if (question.Criteria is not { ValueKind: JsonValueKind.Object } choice ||
                    choice.EnumerateObject().Count() is < 1 or > 255)
                {
                    Invalid($"Choice question '{id}' requires a criteria object with 1 to 255 entries.");
                }
                ValidateChoiceCriteria(id, question.Criteria!.Value);
                break;
            case "score":
                if (question.Criteria is not { ValueKind: JsonValueKind.Array } score ||
                    score.GetArrayLength() is < 1 or > 255)
                {
                    Invalid($"Score question '{id}' requires a criteria array with 1 to 255 entries.");
                }
                break;
            default:
                Invalid($"Decision question '{id}' has unsupported type '{question.Type}'.");
                break;
        }
    }

    private static void ValidateChoiceCriteria(string id, JsonElement criteria)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in criteria.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(option.Name) || !keys.Add(option.Name))
            {
                Invalid($"Choice question '{id}' criteria must have unique non-empty keys.");
            }
        }
    }

    private static void ValidateDecisionAnswer(
        string id,
        DecisionQuestion question,
        DecisionAnswer answer)
    {
        var matchingValues = (answer.Noul is not null ? 1 : 0) +
            (answer.Choice is not null ? 1 : 0) +
            (answer.Score is not null ? 1 : 0);
        if (matchingValues != 1 ||
            answer.Confidence is { } confidence && (!double.IsFinite(confidence) || confidence is < 0 or > 1))
        {
            InvalidResult($"The decision model returned an invalid answer for '{id}'.");
        }

        switch (question.Type)
        {
            case "noul":
                if (answer.Noul is not { } noul || !double.IsFinite(noul) || noul is < 0 or > 1)
                {
                    InvalidResult($"The decision model returned an invalid noul answer for '{id}'.");
                }
                break;
            case "choice":
                var choiceKeys = question.Criteria!.Value.EnumerateObject()
                    .Select(property => property.Name)
                    .ToHashSet(StringComparer.Ordinal);
                if (string.IsNullOrEmpty(answer.Choice) || !choiceKeys.Contains(answer.Choice))
                {
                    InvalidResult($"The decision model returned a choice outside the criteria for '{id}'.");
                }
                break;
            case "score":
                var scoreCount = question.Criteria!.Value.GetArrayLength();
                if (answer.Score is not { } score ||
                    !double.IsFinite(score) ||
                    score < 0 ||
                    score > scoreCount - 1)
                {
                    InvalidResult($"The decision model returned a score outside the criteria for '{id}'.");
                }
                break;
        }

        if (answer.Probabilities is not null)
        {
            if (answer.Probabilities.Any(pair =>
                    string.IsNullOrEmpty(pair.Key) ||
                    !double.IsFinite(pair.Value) ||
                    pair.Value is < 0 or > 1))
            {
                InvalidResult($"The decision model returned invalid probabilities for '{id}'.");
            }
        }

        if (answer.Legend is not null &&
            answer.Legend.Any(pair => string.IsNullOrEmpty(pair.Key) || pair.Value is null))
        {
            InvalidResult($"The decision model returned an invalid legend for '{id}'.");
        }
    }

    private static void ValidateModel(string aliasOrId)
    {
        if (string.IsNullOrWhiteSpace(aliasOrId))
        {
            Invalid("A model alias or id is required.");
        }
    }

    private static void ValidateTemperature(float? temperature)
    {
        if (temperature is { } value && (!float.IsFinite(value) || value <= 0 || value > 100))
        {
            Invalid("Temperature must be in (0, 100].");
        }
    }

    private static void ValidateJson(
        JsonElement? value,
        string name,
        int maxDepth = MaxStructuredJsonDepth)
    {
        if (value is JsonElement element &&
            FindJsonError(element, maxDepth, depth: 0) is { } error)
        {
            Invalid($"{name}{error}");
        }
    }

    private static string? FindJsonError(JsonElement element, int maxDepth, int depth)
    {
        if (depth >= maxDepth &&
            (element.ValueKind == JsonValueKind.Object || element.ValueKind == JsonValueKind.Array))
        {
            return $" cannot exceed {maxDepth} levels of JSON nesting.";
        }

        // Build the diagnostic path only while unwinding a failed validation.
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (FindJsonError(property.Value, maxDepth, depth + 1) is { } error)
                    {
                        return $".{property.Name}{error}";
                    }
                }
                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (FindJsonError(item, maxDepth, depth + 1) is { } error)
                    {
                        return $"[{index}]{error}";
                    }
                    index++;
                }
                break;
            case JsonValueKind.Number:
                if (!element.TryGetInt64(out _))
                {
                    var raw = element.GetRawText();
                    if (raw.IndexOf('.') < 0 &&
                        raw.IndexOf("e", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        return " integers must fit in a signed 64-bit value.";
                    }
                    if (!element.TryGetDouble(out var number) || !double.IsFinite(number))
                    {
                        return " numbers must be finite and JSON-compatible.";
                    }
                }
                break;
            case JsonValueKind.Undefined:
                return " must be valid JSON.";
        }
        return null;
    }

    [DoesNotReturn]
    private static void Invalid(string message) =>
        throw new FoundryException(ErrorCode.InvalidArgument, message);

    [DoesNotReturn]
    private static void InvalidResult(string message) =>
        throw new FoundryException(ErrorCode.InternalError, message);
}
