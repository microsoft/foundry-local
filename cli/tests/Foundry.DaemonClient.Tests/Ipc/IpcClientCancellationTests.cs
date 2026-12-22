// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization.Metadata;
using Foundry.Core.Daemon.Ipc;
using Foundry.DaemonClient.Ipc;

namespace Foundry.DaemonClient.Tests.Ipc;

/// <summary>
/// Behavioural tests for <see cref="IpcClient"/> cancellation and single-flight
/// guarantees for cancellation and concurrent-use behavior:
/// <list type="bullet">
///   <item>Per-request cancellation tokens unblock pending reads (was: blocked
///   indefinitely because the frame enumerator was constructed with
///   <see cref="CancellationToken.None"/>).</item>
///   <item>Concurrent operations on a single <see cref="IpcClient"/> are
///   rejected (was: silently corrupted shared frame enumerator state).</item>
/// </list>
/// </summary>
[Trait("Category", "Unit")]
public class IpcClientCancellationTests
{
    private static readonly JsonTypeInfo<IpcClientTests.StatusArgs> StatusArgsInfo =
        IpcClientTestJsonContext.Default.StatusArgs;
    private static readonly JsonTypeInfo<IpcClientTests.StatusResponse> StatusResponseInfo =
        IpcClientTestJsonContext.Default.StatusResponse;

    [Fact]
    public async Task RequestAsync_PerRequestCancellation_UnblocksPendingRead()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await Connect(clientStream, serverStream);

        using var cts = new CancellationTokenSource();

        // Server never replies. Without the cancellation fix this would hang
        // until the test runner tore the process down.
        var inflight = client.RequestAsync("daemon.status", new IpcClientTests.StatusArgs(),
            StatusArgsInfo, StatusResponseInfo, cts.Token);

        cts.CancelAfter(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await inflight);
    }

    [Fact]
    public async Task RequestStreamAsync_PerRequestCancellation_UnblocksPendingRead()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await Connect(clientStream, serverStream);

        using var cts = new CancellationTokenSource();
        var enumerator = client
            .RequestStreamAsync("model.download", new IpcClientTests.DownloadArgs("phi-4"),
                IpcClientTestJsonContext.Default.DownloadArgs, cts.Token)
            .GetAsyncEnumerator(cts.Token);

        cts.CancelAfter(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            try
            {
                while (await enumerator.MoveNextAsync())
                {
                    // drain
                }
            }
            finally
            {
                await enumerator.DisposeAsync();
            }
        });
    }

    [Fact]
    public async Task RequestAsync_RejectsConcurrentOperationOnSameClient()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await Connect(clientStream, serverStream);

        // First request never resolves (no server reply) — keep it pending.
        var firstCt = new CancellationTokenSource();
        var first = client.RequestAsync("daemon.status", new IpcClientTests.StatusArgs(),
            StatusArgsInfo, StatusResponseInfo, firstCt.Token);

        // Give the request loop a moment to claim the in-flight slot.
        await Task.Delay(20);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.RequestAsync("daemon.status", new IpcClientTests.StatusArgs(),
                StatusArgsInfo, StatusResponseInfo));

        Assert.Contains("in-flight", ex.Message, StringComparison.OrdinalIgnoreCase);

        firstCt.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await first);
    }

    private static async Task<IpcClient> Connect(Stream clientStream, Stream serverStream)
    {
        var serverHandshake = Task.Run(async () =>
        {
            await using var enumerator = NdjsonFramer.ReadFramesAsync(serverStream).GetAsyncEnumerator();
            if (!await enumerator.MoveNextAsync()) return;
            var hs = new DaemonHandshakeMessage(HandshakeRoles.Server, ProtocolVersion.Current, "test-1.0");
            var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes<IpcMessage>(hs, IpcJsonContext.Default.IpcMessage);
            await NdjsonFramer.WriteFrameAsync(serverStream, bytes);
            await serverStream.FlushAsync();
        });

        var client = await IpcClient.WrapStream(clientStream, "client-1.0", ownsStream: true);
        await serverHandshake;
        return client;
    }
}
