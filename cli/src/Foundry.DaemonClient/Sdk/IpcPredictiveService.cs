// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Progress;

namespace Foundry.DaemonClient.Sdk;

internal sealed class IpcPredictiveService(
    IFoundryDaemonGateway gateway,
    IDaemonStartupProgressReporter startupProgress) : IPredictiveService
{
    public async Task EnsureSupportedAsync(CancellationToken cancellationToken = default)
    {
        await RequestAsync(
            IpcOps.PredictiveSupport,
            new EmptyArgs(),
            IpcDtosJsonContext.Default.EmptyArgs,
            IpcDtosJsonContext.Default.EmptyArgs,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<RankingResult> RankAsync(
        string aliasOrId, RankingRequest request, CancellationToken cancellationToken = default)
    {
        PredictiveValidation.ValidateRanking(aliasOrId, request);
        var result = await RequestAsync(
            IpcOps.RankingRank,
            new RankingRankArgs(aliasOrId, request),
            IpcDtosJsonContext.Default.RankingRankArgs,
            IpcDtosJsonContext.Default.RankingResult,
            cancellationToken).ConfigureAwait(false);
        PredictiveValidation.ValidateRankingResult(ExpectedModel(aliasOrId, result.Model), request, result);
        return result;
    }

    public async Task<DecisionResult> DecideAsync(
        string aliasOrId, DecisionRequest request, CancellationToken cancellationToken = default)
    {
        PredictiveValidation.ValidateDecision(aliasOrId, request);
        var result = await RequestAsync(
            IpcOps.DecisionDecide,
            new DecisionDecideArgs(aliasOrId, request),
            IpcDtosJsonContext.Default.DecisionDecideArgs,
            IpcDtosJsonContext.Default.DecisionResult,
            cancellationToken).ConfigureAwait(false);
        PredictiveValidation.ValidateDecisionResult(ExpectedModel(aliasOrId, result.Model), request, result);
        return result;
    }

    private async Task<TResult> RequestAsync<TArgs, TResult>(
        string op,
        TArgs args,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> argsType,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> resultType,
        CancellationToken cancellationToken)
    {
        await using var client = await DaemonReadyConnector.AttachAsync(
            gateway, startupProgress, spawnOptions: null, cancellationToken).ConfigureAwait(false);
        TResult? result = default;
        var received = false;
        await foreach (var frame in client.RequestStreamAsync(op, args, argsType, cancellationToken).ConfigureAwait(false))
        {
            if (received)
            {
                throw new FoundryException(ErrorCode.InternalError, "Unexpected frame after the predictive response.");
            }
            switch (frame)
            {
                case IpcResponse response:
                    result = JsonSerializer.Deserialize(response.Result, resultType)
                        ?? throw new FoundryException(ErrorCode.InternalError, "The daemon returned an empty predictive response.");
                    received = true;
                    break;
                case IpcError { ErrorKind: IpcErrorKinds.UnknownOp }:
                    throw new FoundryException(
                        ErrorCode.InvalidArgument,
                        op == IpcOps.PredictiveSupport
                            ? "The running daemon does not support ranking and decisions."
                            : "The running daemon does not support this predictive operation.",
                        "Run 'foundry server restart' to use the daemon bundled with this CLI.");
                case IpcError error:
                    throw IpcErrorMapping.ToException(error);
                default:
                    throw new FoundryException(ErrorCode.InternalError, "Unexpected predictive response frame.");
            }
        }
        if (!received || result is null)
        {
            throw new FoundryException(ErrorCode.InternalError, "The daemon closed without a predictive response.");
        }
        return result;
    }

    private static string ExpectedModel(string requested, string returned)
    {
        var separator = requested.LastIndexOf(':');
        return separator >= 0 &&
            int.TryParse(requested.AsSpan(separator + 1), out _)
            ? requested
            : returned;
    }
}
