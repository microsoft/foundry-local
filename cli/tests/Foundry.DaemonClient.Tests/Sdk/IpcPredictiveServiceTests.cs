// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Progress;
using Foundry.DaemonClient.Sdk;
using Foundry.DaemonClient.Tests.TestDoubles;
using System.Text.Json;

namespace Foundry.DaemonClient.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class IpcPredictiveServiceTests
{
    [Fact]
    public async Task EnsureSupported_UsesCapabilityOperation()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<EmptyArgs>((op, _, ct) =>
        {
            Assert.Equal(IpcOps.PredictiveSupport, op);
            return FakeIpcClient.AsStream([
                FakeIpcClient.Response(op, new EmptyArgs(), IpcDtosJsonContext.Default.EmptyArgs),
            ], ct);
        });
        var service = new IpcPredictiveService(
            new FakeFoundryDaemonGateway(client), new NullDaemonStartupProgressReporter());

        await service.EnsureSupportedAsync();
    }

    [Fact]
    public async Task EnsureSupported_UnknownOpIncludesRestartHint()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<EmptyArgs>((op, _, ct) =>
            FakeIpcClient.AsStream([FakeIpcClient.Error(op, IpcErrorKinds.UnknownOp, "Unknown op")], ct));
        var service = new IpcPredictiveService(
            new FakeFoundryDaemonGateway(client), new NullDaemonStartupProgressReporter());

        var exception = await Assert.ThrowsAsync<FoundryException>(() => service.EnsureSupportedAsync());

        Assert.Contains("ranking and decisions", exception.Message);
        Assert.DoesNotContain(IpcOps.PredictiveSupport, exception.Message);
        Assert.Contains("server restart", exception.Hint!);
    }

    [Fact]
    public async Task Rank_UsesTypedContractAndMapsResponse()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<RankingRankArgs>((op, args, ct) =>
        {
            Assert.Equal(IpcOps.RankingRank, op);
            Assert.Equal("clm-cpu:1", args.AliasOrId);
            Assert.Equal(["a", "b"], args.Request.Answers);
            return FakeIpcClient.AsStream([
                FakeIpcClient.Response(op,
                    new RankingResult(
                        "clm-cpu:1",
                        [
                            new RankingCandidate(2, "0", 0, "a", 0.2),
                            new RankingCandidate(1, "1", 1, "b", 0.8),
                        ]),
                    IpcDtosJsonContext.Default.RankingResult),
            ], ct);
        });
        var service = new IpcPredictiveService(
            new FakeFoundryDaemonGateway(client), new NullDaemonStartupProgressReporter());

        var result = await service.RankAsync(
            "clm-cpu:1", new RankingRequest(null, "best?", ["a", "b"]));

        Assert.Equal(2, result.Ranked.Count);
        Assert.Equal("b", result.Ranked[1].Candidate);
    }

    [Fact]
    public async Task Rank_RejectsTruncatedResponse()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<RankingRankArgs>((op, _, ct) =>
            FakeIpcClient.AsStream([
                FakeIpcClient.Response(
                    op,
                    new RankingResult("clm-cpu:1", [new RankingCandidate(1, "0", 0, "a", 1)]),
                    IpcDtosJsonContext.Default.RankingResult),
            ], ct));
        var service = new IpcPredictiveService(
            new FakeFoundryDaemonGateway(client), new NullDaemonStartupProgressReporter());

        var exception = await Assert.ThrowsAsync<FoundryException>(() =>
            service.RankAsync("clm-cpu:1", new RankingRequest(null, null, ["a", "b"])));

        Assert.Equal(ErrorCode.InternalError, exception.ErrorCode);
    }

    [Fact]
    public async Task Rank_RejectsWrongModelForExactId()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<RankingRankArgs>((op, _, ct) =>
            FakeIpcClient.AsStream([
                FakeIpcClient.Response(
                    op,
                    new RankingResult("other-cpu:1", [new RankingCandidate(1, "0", 0, "a", 1)]),
                    IpcDtosJsonContext.Default.RankingResult),
            ], ct));
        var service = new IpcPredictiveService(
            new FakeFoundryDaemonGateway(client), new NullDaemonStartupProgressReporter());

        var exception = await Assert.ThrowsAsync<FoundryException>(() =>
            service.RankAsync("clm-cpu:1", new RankingRequest(null, null, ["a"])));

        Assert.Equal(ErrorCode.InternalError, exception.ErrorCode);
    }

    [Fact]
    public void Ranking_MaximumSupportedDepthSerializesThroughIpcEnvelope()
    {
        var depth = PredictiveValidation.MaxStructuredJsonDepth;
        var nested = new string('[', depth) + "0" + new string(']', depth);
        var request = new RankingRequest(
            JsonDocument.Parse(nested).RootElement.Clone(),
            null,
            ["a"]);
        PredictiveValidation.ValidateRanking("clm-cpu:1", request);

        var payload = JsonSerializer.SerializeToElement(
            new RankingRankArgs("clm-cpu:1", request),
            IpcDtosJsonContext.Default.RankingRankArgs);

        Assert.Equal("clm-cpu:1", payload.GetProperty("alias_or_id").GetString());
    }

    [Fact]
    public void Decision_MaximumQuestionDepthRoundTripsThroughFullIpcRequest()
    {
        var depth = PredictiveValidation.MaxQuestionJsonDepth;
        var nested = new string('[', depth) + new string(']', depth);
        var request = new DecisionRequest(
            null,
            new Dictionary<string, DecisionQuestion>
            {
                ["q"] = new(
                    "noul",
                    Instructions: JsonDocument.Parse(nested).RootElement.Clone()),
            });
        PredictiveValidation.ValidateDecision("kev-cpu:1", request);
        var args = JsonSerializer.SerializeToElement(
            new DecisionDecideArgs("kev-cpu:1", request),
            IpcDtosJsonContext.Default.DecisionDecideArgs);
        var envelope = new IpcRequest(IpcOps.DecisionDecide, args)
        {
            CorrelationId = "depth-boundary",
        };

        var json = JsonSerializer.Serialize<IpcMessage>(
            envelope,
            IpcJsonContext.Default.IpcMessage);
        var roundTrip = JsonSerializer.Deserialize(
            json,
            IpcJsonContext.Default.IpcMessage);

        Assert.IsType<IpcRequest>(roundTrip);
    }

    [Fact]
    public async Task Decide_UnknownOpIncludesUpgradeHint()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<DecisionDecideArgs>((op, _, ct) =>
            FakeIpcClient.AsStream([FakeIpcClient.Error(op, IpcErrorKinds.UnknownOp, "Unknown op")], ct));
        var service = new IpcPredictiveService(
            new FakeFoundryDaemonGateway(client), new NullDaemonStartupProgressReporter());
        var request = new DecisionRequest(
            null,
            new Dictionary<string, DecisionQuestion>
            {
                ["q"] = new("noul", Instructions: System.Text.Json.JsonDocument.Parse("\"Answer\"").RootElement.Clone()),
            });

        var exception = await Assert.ThrowsAsync<FoundryException>(() =>
            service.DecideAsync("kev-cpu:1", request));

        Assert.Contains("server restart", exception.Hint!);
    }

    [Fact]
    public async Task Decide_RejectsTruncatedResponse()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<DecisionDecideArgs>((op, _, ct) =>
            FakeIpcClient.AsStream([
                FakeIpcClient.Response(
                    op,
                    new DecisionResult(
                        "kev-cpu:1",
                        new Dictionary<string, DecisionAnswer>
                        {
                            ["first"] = new("noul", 0.5, null, null, null, null, null),
                        },
                        new DecisionUsage(0)),
                    IpcDtosJsonContext.Default.DecisionResult),
            ], ct));
        var service = new IpcPredictiveService(
            new FakeFoundryDaemonGateway(client), new NullDaemonStartupProgressReporter());
        var request = new DecisionRequest(
            null,
            new Dictionary<string, DecisionQuestion>
            {
                ["first"] = new("noul"),
                ["second"] = new("noul"),
            });

        var exception = await Assert.ThrowsAsync<FoundryException>(() =>
            service.DecideAsync("kev-cpu:1", request));

        Assert.Equal(ErrorCode.InternalError, exception.ErrorCode);
    }
}
