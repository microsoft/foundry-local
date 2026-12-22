// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class PredictiveValidationTests
{
    [Fact]
    public void Ranking_RejectsEmptyAnswers()
    {
        var exception = Assert.Throws<FoundryException>(() =>
            PredictiveValidation.ValidateRanking("clm", new RankingRequest(null, null, [""])));

        Assert.Equal(ErrorCode.InvalidArgument, exception.ErrorCode);
    }

    [Fact]
    public void Ranking_RejectsEmbeddedNul()
    {
        var exception = Assert.Throws<FoundryException>(() =>
            PredictiveValidation.ValidateRanking("clm", new RankingRequest(null, null, ["a\0b"])));

        Assert.Equal(ErrorCode.InvalidArgument, exception.ErrorCode);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(100.01f)]
    public void Ranking_RejectsTemperatureOutsideDocumentedRange(float temperature)
    {
        var exception = Assert.Throws<FoundryException>(() =>
            PredictiveValidation.ValidateRanking(
                "clm", new RankingRequest(null, null, ["a"], temperature)));

        Assert.Equal(ErrorCode.InvalidArgument, exception.ErrorCode);
    }

    [Fact]
    public void Decision_RejectsTemperatureOtherThanOne()
    {
        var request = new DecisionRequest(
            null,
            new Dictionary<string, DecisionQuestion> { ["q"] = new("noul") },
            0.5f);

        var exception = Assert.Throws<FoundryException>(() =>
            PredictiveValidation.ValidateDecision("kev", request));

        Assert.Equal(ErrorCode.InvalidArgument, exception.ErrorCode);
    }

    [Theory]
    [InlineData("choice", "[]")]
    [InlineData("score", "{}")]
    [InlineData("unknown", "{}")]
    public void Decision_RejectsImpossibleQuestionShapes(string type, string? criteriaJson)
    {
        JsonElement? criteria = criteriaJson is null
            ? null
            : JsonDocument.Parse(criteriaJson).RootElement.Clone();
        var request = new DecisionRequest(
            null,
            new Dictionary<string, DecisionQuestion>
            {
                ["question"] = new(type, criteria),
            });

        Assert.Throws<FoundryException>(() => PredictiveValidation.ValidateDecision("kev", request));
    }

    [Fact]
    public void Decision_AcceptsNoulChoiceAndScore()
    {
        var request = new DecisionRequest(
            JsonDocument.Parse("""{"ticket":42}""").RootElement.Clone(),
            new Dictionary<string, DecisionQuestion>
            {
                ["route"] = new("noul", Instructions: JsonDocument.Parse("\"Escalate?\"").RootElement.Clone()),
                ["team"] = new("choice", JsonDocument.Parse("""{"sales":"Sales","support":"Support"}""").RootElement.Clone()),
                ["priority"] = new("score", JsonDocument.Parse("""["low","medium","high"]""").RootElement.Clone()),
            });

        PredictiveValidation.ValidateDecision("kev", request);
    }

    [Fact]
    public void Decision_AcceptsNoulWithoutInstructionsAndWithNullCriteria()
    {
        var request = new DecisionRequest(
            null,
            new Dictionary<string, DecisionQuestion>
            {
                ["omitted"] = new("noul"),
                ["null"] = new(
                    "noul",
                    JsonDocument.Parse("null").RootElement.Clone()),
            });

        PredictiveValidation.ValidateDecision("kev", request);
    }

    [Theory]
    [InlineData("""{"nested":{"value":1e10000}}""")]
    [InlineData("""[0,{"value":-1e10000}]""")]
    public void Decision_RejectsNonFiniteNestedJsonNumbers(string json)
    {
        var request = new DecisionRequest(
            JsonDocument.Parse(json).RootElement.Clone(),
            new Dictionary<string, DecisionQuestion>
            {
                ["q"] = new("noul"),
            });

        var exception = Assert.Throws<FoundryException>(() =>
            PredictiveValidation.ValidateDecision("kev", request));

        Assert.Equal(ErrorCode.InvalidArgument, exception.ErrorCode);
    }

    [Theory]
    [InlineData("""{"value":9223372036854775807}""", true)]
    [InlineData("""{"value":9223372036854775808}""", false)]
    [InlineData("""{"nested":{"value":9223372036854775808}}""", false)]
    public void Ranking_ValidatesStructuredIntegerRange(string json, bool valid)
    {
        var request = new RankingRequest(
            JsonDocument.Parse(json).RootElement.Clone(),
            null,
            ["a"]);

        var exception = Record.Exception(() =>
            PredictiveValidation.ValidateRanking("clm", request));

        Assert.Equal(valid, exception is null);
    }

    [Theory]
    [InlineData("""{"value":9223372036854775807}""", true)]
    [InlineData("""{"value":9223372036854775808}""", false)]
    public void Decision_ValidatesNestedCriteriaAndInstructionIntegerRange(string json, bool valid)
    {
        var value = JsonDocument.Parse(json).RootElement.Clone();
        var request = new DecisionRequest(
            value,
            new Dictionary<string, DecisionQuestion>
            {
                ["q"] = new("choice", JsonDocument.Parse("""{"a":"A"}""").RootElement.Clone(), value),
            });

        var exception = Record.Exception(() =>
            PredictiveValidation.ValidateDecision("kev", request));

        Assert.Equal(valid, exception is null);
    }

    [Theory]
    [InlineData("context")]
    [InlineData("state")]
    [InlineData("instructions")]
    public void ValidateStructuredInput_LongAncestorWithManyDescendants_AllocatesLessThanOneMiB(string field)
    {
        var propertyName = new string('x', 10_000);
        var json = "{\"" + propertyName + "\":[" + string.Join(",", Enumerable.Repeat("0", 1_000)) + "]}";
        using var document = JsonDocument.Parse(json);
        var validate = CreateStructuredInputValidator(field, document.RootElement);

        // Exclude parsing, request construction, delegate creation, and validator warm-up.
        validate();
        var before = GC.GetAllocatedBytesForCurrentThread();
        validate();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Eager ancestor paths per array item cost ~20 MB for this ~12 KB input.
        Assert.True(allocated < 1024 * 1024,
            $"Validation of {field} allocated {allocated:N0} bytes; expected less than 1 MiB.");
    }

    [Theory]
    [InlineData("context", "context.items[1].value")]
    [InlineData("state", "state.items[1].value")]
    [InlineData("instructions", "instructions for 'q'.items[1].value")]
    public void ValidateStructuredInput_InvalidNestedInteger_PreservesFullErrorPath(
        string field, string expectedPath)
    {
        using var document = JsonDocument.Parse("""{"items":[0,{"value":9223372036854775808}]}""");
        var validate = CreateStructuredInputValidator(field, document.RootElement);

        var exception = Assert.Throws<FoundryException>(validate);

        Assert.Equal(ErrorCode.InvalidArgument, exception.ErrorCode);
        Assert.Contains(expectedPath, exception.Message);
        Assert.Contains("signed 64-bit", exception.Message);
    }

    private static Action CreateStructuredInputValidator(string field, JsonElement value)
    {
        if (field == "context")
        {
            var request = new RankingRequest(value, null, ["a"]);
            return () => PredictiveValidation.ValidateRanking("clm", request);
        }

        var decision = new DecisionRequest(
            field == "state" ? value : null,
            new Dictionary<string, DecisionQuestion>
            {
                ["q"] = new("noul", Instructions: field == "instructions" ? value : null),
            });
        return () => PredictiveValidation.ValidateDecision("kev", decision);
    }

    [Theory]
    [InlineData(60, true)]
    [InlineData(61, false)]
    public void Ranking_EnforcesStructuredJsonDepthBeforeTransport(int depth, bool valid)
    {
        var nested = new string('[', depth) + "0" + new string(']', depth);
        var request = new RankingRequest(
            JsonDocument.Parse(nested).RootElement.Clone(),
            null,
            ["a"]);

        var exception = Record.Exception(() =>
            PredictiveValidation.ValidateRanking("clm", request));

        Assert.Equal(valid, exception is null);
    }

    [Theory]
    [InlineData(60, true)]
    [InlineData(61, false)]
    public void Ranking_EnforcesStructuredJsonDepthForEmptyContainers(int depth, bool valid)
    {
        var nested = new string('[', depth) + new string(']', depth);
        var request = new RankingRequest(
            JsonDocument.Parse(nested).RootElement.Clone(),
            null,
            ["a"]);

        var exception = Record.Exception(() =>
            PredictiveValidation.ValidateRanking("clm", request));

        Assert.Equal(valid, exception is null);
    }

    [Theory]
    [InlineData(59, true)]
    [InlineData(60, false)]
    public void Decision_ReservesQuestionWrapperDepthForEmptyContainers(int depth, bool valid)
    {
        var nested = new string('[', depth) + new string(']', depth);
        var value = JsonDocument.Parse(nested).RootElement.Clone();
        var request = new DecisionRequest(
            null,
            new Dictionary<string, DecisionQuestion>
            {
                ["q"] = new("noul", Instructions: value),
            });

        var exception = Record.Exception(() =>
            PredictiveValidation.ValidateDecision("kev", request));

        Assert.Equal(valid, exception is null);
    }

    [Fact]
    public void RankingResult_RequiresCompleteUniquePermutation()
    {
        var request = new RankingRequest(null, null, ["first", "second"]);
        var result = new RankingResult(
            "clm:1",
            [
                new RankingCandidate(1, "1", 1, "second", 0.7),
                new RankingCandidate(1, "0", 0, "first", 0.3),
            ]);

        var exception = Assert.Throws<FoundryException>(() =>
            PredictiveValidation.ValidateRankingResult("clm:1", request, result));

        Assert.Equal(ErrorCode.InternalError, exception.ErrorCode);
    }

    [Fact]
    public void DecisionResult_ValidatesKeysTypesValuesRangesAndUsage()
    {
        var request = new DecisionRequest(
            null,
            new Dictionary<string, DecisionQuestion>
            {
                ["team"] = new(
                    "choice",
                    JsonDocument.Parse("""{"sales":"Sales","support":"Support"}""").RootElement.Clone()),
            });
        var result = new DecisionResult(
            "kev:1",
            new Dictionary<string, DecisionAnswer>
            {
                ["team"] = new(
                    "choice",
                    null,
                    "unknown",
                    null,
                    1.2,
                    new Dictionary<string, double> { ["unknown"] = 1 },
                    null),
            },
            new DecisionUsage(-1));

        var exception = Assert.Throws<FoundryException>(() =>
            PredictiveValidation.ValidateDecisionResult("kev:1", request, result));

        Assert.Equal(ErrorCode.InternalError, exception.ErrorCode);
    }

    [Fact]
    public void DecisionResult_AcceptsSemanticallyCompleteAnswers()
    {
        var request = new DecisionRequest(
            null,
            new Dictionary<string, DecisionQuestion>
            {
                ["priority"] = new(
                    "score",
                    JsonDocument.Parse("""["low","medium","high"]""").RootElement.Clone()),
            });
        var result = new DecisionResult(
            "kev:1",
            new Dictionary<string, DecisionAnswer>
            {
                ["priority"] = new(
                    "score",
                    null,
                    null,
                    1.4,
                    0.8,
                    new Dictionary<string, double>
                    {
                        ["0"] = 0.1,
                        ["1"] = 0.4,
                        ["2"] = 0.5,
                    },
                    new Dictionary<string, string>
                    {
                        ["0"] = "low",
                        ["1"] = "medium",
                        ["2"] = "high",
                    }),
            },
            new DecisionUsage(0));

        PredictiveValidation.ValidateDecisionResult("kev:1", request, result);
    }

    [Fact]
    public void DecisionResult_AcceptsPartialProbabilityAndLegendMaps()
    {
        var request = new DecisionRequest(
            null,
            new Dictionary<string, DecisionQuestion>
            {
                ["team"] = new(
                    "choice",
                    JsonDocument.Parse("""{"sales":"Sales","support":"Support"}""").RootElement.Clone()),
            });
        var result = new DecisionResult(
            "kev:1",
            new Dictionary<string, DecisionAnswer>
            {
                ["team"] = new(
                    "choice",
                    null,
                    "sales",
                    null,
                    0.8,
                    new Dictionary<string, double> { ["sales"] = 0.8 },
                    new Dictionary<string, string> { ["sales"] = "Sales" }),
            },
            new DecisionUsage(0));

        PredictiveValidation.ValidateDecisionResult("kev:1", request, result);
    }
}
