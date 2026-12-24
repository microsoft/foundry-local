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

internal sealed class IpcEmbeddingService(
    IFoundryDaemonGateway gateway,
    IDaemonStartupProgressReporter startupProgress) : IEmbeddingService
{
    public async Task<EmbeddingResult> GenerateAsync(
        string aliasOrId, IReadOnlyList<string> input, CancellationToken cancellationToken = default)
    {
        EmbeddingValidation.ValidateInput(aliasOrId, input);
        await using var client = await DaemonReadyConnector.AttachAsync(
            gateway, startupProgress, spawnOptions: null, cancellationToken).ConfigureAwait(false);
        EmbeddingResult? result = null;
        await foreach (var frame in client.RequestStreamAsync(
            IpcOps.EmbeddingGenerate, new EmbeddingGenerateArgs(aliasOrId, input),
            IpcDtosJsonContext.Default.EmbeddingGenerateArgs, cancellationToken).ConfigureAwait(false))
        {
            if (result is not null)
            {
                throw new FoundryException(ErrorCode.InternalError, "Unexpected frame after the embedding response.");
            }
            switch (frame)
            {
                case IpcResponse response:
                    result = JsonSerializer.Deserialize(response.Result, IpcDtosJsonContext.Default.EmbeddingResult)
                        ?? throw new FoundryException(ErrorCode.InternalError, "The daemon returned an empty embedding response.");
                    break;
                case IpcError { ErrorKind: IpcErrorKinds.UnknownOp }:
                    throw new FoundryException(ErrorCode.InvalidArgument,
                        "The running daemon does not support embeddings.",
                        "Run 'foundry server restart' to use the daemon bundled with this CLI.");
                case IpcError error:
                    throw IpcErrorMapping.ToException(error);
                default:
                    throw new FoundryException(ErrorCode.InternalError, "Unexpected embedding response frame.");
            }
        }
        if (result is null)
        {
            throw new FoundryException(ErrorCode.InternalError, "The daemon closed without an embedding response.");
        }
        EmbeddingValidation.ValidateResult(result, input.Count);
        return result;
    }
}
