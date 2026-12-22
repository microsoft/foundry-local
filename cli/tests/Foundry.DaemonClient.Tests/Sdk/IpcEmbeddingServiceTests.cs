// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Progress;
using Foundry.DaemonClient.Sdk;
using Foundry.DaemonClient.Tests.TestDoubles;

namespace Foundry.DaemonClient.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class IpcEmbeddingServiceTests
{
    [Fact]
    public async Task Generate_AttachesLazilyAndMapsOrderedVectors()
    {
        var client = new FakeIpcClient();
        var gateway = new FakeFoundryDaemonGateway(client);
        var service = new IpcEmbeddingService(gateway, new NullDaemonStartupProgressReporter());
        Assert.Equal(0, gateway.TryConnectCount);
        client.EnqueueStream<EmbeddingGenerateArgs>((op, args, ct) =>
        {
            Assert.Equal("embedding-cpu:1", args.AliasOrId);
            Assert.Equal(new[] { "hello", "world" }, args.Input);
            return FakeIpcClient.AsStream([
                FakeIpcClient.Response(op, new EmbeddingResult(args.AliasOrId, [new[] { 1f }, new[] { 2f }], 2, 2),
                    IpcDtosJsonContext.Default.EmbeddingResult),
            ], ct);
        });

        var result = await service.GenerateAsync("embedding-cpu:1", ["hello", "world"]);

        Assert.Equal(2, result.Embeddings.Count);
        Assert.Equal(2f, result.Embeddings[1][0]);
        Assert.Equal(1, gateway.EnsureReadyCount);
        Assert.True(client.Disposed);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("incomplete")]
    [InlineData("error")]
    public async Task Generate_InvalidOrOlderDaemonResponse_FailsAndDisposes(string scenario)
    {
        var client = new FakeIpcClient();
        var response = FakeIpcClient.Response(IpcOps.EmbeddingGenerate,
            new EmbeddingResult("model", [new[] { 1f }], 1, 1), IpcDtosJsonContext.Default.EmbeddingResult);
        IpcMessage[] frames = scenario switch
        {
            "unknown" => [FakeIpcClient.Error(IpcOps.EmbeddingGenerate, IpcErrorKinds.UnknownOp, "Unknown op")],
            "missing" => [],
            "duplicate" => [response, response],
            "incomplete" => [FakeIpcClient.Response(IpcOps.EmbeddingGenerate,
                new EmbeddingResult("model", [], 1, 1), IpcDtosJsonContext.Default.EmbeddingResult)],
            _ => [FakeIpcClient.Error(IpcOps.EmbeddingGenerate, IpcErrorKinds.ModelNotFound, "Missing model")],
        };
        client.EnqueueStream<EmbeddingGenerateArgs>((_, _, ct) => FakeIpcClient.AsStream(frames, ct));
        var service = new IpcEmbeddingService(new FakeFoundryDaemonGateway(client), new NullDaemonStartupProgressReporter());

        var exception = await Assert.ThrowsAnyAsync<FoundryException>(() => service.GenerateAsync("model", ["hello"]));

        if (scenario == "unknown")
        {
            Assert.Contains("server restart", exception.Hint!);
        }
        Assert.True(client.Disposed);
    }
}
