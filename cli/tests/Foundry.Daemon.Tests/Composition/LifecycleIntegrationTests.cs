// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.IO.Pipes;
using System.Net.Sockets;
using System.Text.Json;
using Foundry.Core.Daemon;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Daemon.Composition;
using Foundry.Daemon.Ipc;
using Foundry.Daemon.Lifecycle;
using Foundry.Daemon.Lifecycle.Contracts;
using Foundry.Daemon.Logging;
using Microsoft.Extensions.Logging;
using NSubstitute;
using MEL = Microsoft.Extensions.Logging;

namespace Foundry.Daemon.Tests.Composition;

/// <summary>
/// Boots the real <see cref="IpcServer"/> + dispatcher + lifecycle handler
/// composition end-to-end and exercises the canonical lifecycle ops via a
/// real client connection. Covers the integration gap where a no-op IPC
/// server host previously masked the entire daemon-side pipeline.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(Foundry.Daemon.Tests.Ipc.IpcServerTestCollection))]
public class LifecycleIntegrationTests
{
    [Fact]
    public async Task DaemonStatus_RoundTrips_FromHandler()
    {
        var address = CreateIsolatedAddress();

        var state = new DaemonStateMachine();
        // Drive into Ready so daemon.web-urls is also accepted.
        state.Transition(DaemonState.Initializing);
        state.Transition(DaemonState.Ready);

        var stateProvider = new DaemonStateProviderAdapter(state);
        var dispatcher = new IpcDispatcher(stateProvider);

        var sdk = new NoOpSdkBootstrap();
        using var startupEvents = new StartupEventHub(state);
        LifecycleHandlerRegistration.RegisterAll(
            dispatcher, state, sdk, startupEvents,
            requestShutdown: () => { });

        dispatcher.EnsureLifecycleOpsHaveHandlers();

        await using var server = new IpcServer(address, dispatcher, "daemon-test-1.0");
        await server.StartAsync();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var stream = await ConnectClientAsync(address, cts.Token);
            await using var enumerator = NdjsonFramer.ReadFramesAsync(stream, cts.Token).GetAsyncEnumerator(cts.Token);

            // Handshake.
            await Send(stream, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "client-1.0"), cts.Token);
            await enumerator.MoveNextAsync();

            // daemon.status request.
            var corr = Guid.NewGuid().ToString("N");
            var statusReq = new IpcRequest(IpcOps.DaemonStatus,
                JsonSerializer.SerializeToElement(new EmptyArgs(), TestJsonContext.Default.EmptyArgs))
            { CorrelationId = corr };
            await Send(stream, statusReq, cts.Token);

            await enumerator.MoveNextAsync();
            var msg = JsonSerializer.Deserialize(enumerator.Current.Span, IpcJsonContext.Default.IpcMessage);
            var resp = Assert.IsType<IpcResponse>(msg);
            Assert.Equal(corr, resp.CorrelationId);
            Assert.Equal(IpcOps.DaemonStatus, resp.OpId);
            var statusPayload = JsonSerializer.Deserialize(resp.Result.GetRawText(), TestJsonContext.Default.DaemonStatusResponse);
            Assert.NotNull(statusPayload);
            Assert.Equal(Foundry.Core.Errors.DaemonState.Ready, statusPayload!.State);
        }
        finally
        {
            await server.StopAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task DaemonShutdown_TriggersRequestShutdownDelegate()
    {
        var address = CreateIsolatedAddress();
        var state = new DaemonStateMachine();
        var stateProvider = new DaemonStateProviderAdapter(state);
        var dispatcher = new IpcDispatcher(stateProvider);

        var sdk = new NoOpSdkBootstrap();
        var shutdownTrigger = new TaskCompletionSource();
        using var startupEvents = new StartupEventHub(state);
        LifecycleHandlerRegistration.RegisterAll(
            dispatcher, state, sdk, startupEvents,
            requestShutdown: () => shutdownTrigger.TrySetResult());

        await using var server = new IpcServer(address, dispatcher, "daemon-test-1.0");
        await server.StartAsync();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var stream = await ConnectClientAsync(address, cts.Token);
            await using var enumerator = NdjsonFramer.ReadFramesAsync(stream, cts.Token).GetAsyncEnumerator(cts.Token);
            await Send(stream, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "client-1.0"), cts.Token);
            await enumerator.MoveNextAsync();

            var corr = Guid.NewGuid().ToString("N");
            await Send(stream, new IpcRequest(IpcOps.DaemonShutdown,
                JsonSerializer.SerializeToElement(new EmptyArgs(), TestJsonContext.Default.EmptyArgs))
            { CorrelationId = corr }, cts.Token);

            await enumerator.MoveNextAsync();
            var resp = JsonSerializer.Deserialize(enumerator.Current.Span, IpcJsonContext.Default.IpcMessage);
            Assert.IsType<IpcResponse>(resp);

            await shutdownTrigger.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            await server.StopAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void EnsureLifecycleOpsHaveHandlers_Throws_WhenAnyMissing()
    {
        var state = new DaemonStateMachine();
        var stateProvider = new DaemonStateProviderAdapter(state);
        var dispatcher = new IpcDispatcher(stateProvider);

        // Register only a subset.
        dispatcher.RegisterHandler(IpcOps.DaemonStatus, (_, _, _) => Task.CompletedTask);

        var ex = Assert.Throws<InvalidOperationException>(
            () => dispatcher.EnsureLifecycleOpsHaveHandlers());
        Assert.Contains(IpcOps.DaemonShutdown, ex.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DaemonShutdown_WithUnavailableLogFile_PreservesHandlerResult(bool signalFails)
    {
        var logsDirectory = Path.GetDirectoryName(typeof(LifecycleIntegrationTests).Assembly.Location)!;
        using var provider = new DaemonFileLoggerProvider(logsDirectory, SystemFileSystemClock.Instance,
            MEL.LogLevel.Information, openStream: _ => throw new IOException("Log file unavailable"));
        using var loggerFactory = Substitute.For<ILoggerFactory>();
        loggerFactory.CreateLogger(Arg.Any<string>()).Returns(call => provider.CreateLogger(call.Arg<string>()));

        var state = new DaemonStateMachine();
        var dispatcher = new IpcDispatcher(new DaemonStateProviderAdapter(state), loggerFactory.CreateLogger<IpcDispatcher>());
        using var startupEvents = new StartupEventHub(state);
        var shutdownSignalled = false;
        const string failureMessage = "Could not signal shutdown";
        LifecycleHandlerRegistration.RegisterAll(
            dispatcher, state, new NoOpSdkBootstrap(), startupEvents,
            requestShutdown: () =>
            {
                shutdownSignalled = true;
                if (signalFails) throw new IOException(failureMessage);
            },
            loggerFactory);

        var channel = Substitute.For<IIpcResponseChannel>();
        var request = new IpcRequest(IpcOps.DaemonShutdown, JsonElementHelpers.EmptyObjectElement)
        {
            CorrelationId = Guid.NewGuid().ToString("N"),
        };
        await dispatcher.DispatchAsync(request, channel, CancellationToken.None);

        Assert.True(shutdownSignalled);
        if (signalFails)
        {
            await channel.Received(1).SendErrorAsync(request.CorrelationId, request.OpId,
                IpcErrorKinds.OpHandlerFailed, failureMessage, Arg.Any<JsonElement>(), CancellationToken.None);
            await channel.DidNotReceiveWithAnyArgs().SendResponseAsync(default!, default!, default, default);
        }
        else
        {
            await channel.Received(1).SendResponseAsync(
                request.CorrelationId, request.OpId, Arg.Any<JsonElement>(), CancellationToken.None);
            await channel.DidNotReceiveWithAnyArgs().SendErrorAsync(default!, default!, default!, default!, default, default);
        }
    }

    [Fact]
    public void EnsureLifecycleOpsHaveHandlers_Passes_AfterFullRegistration()
    {
        var state = new DaemonStateMachine();
        var stateProvider = new DaemonStateProviderAdapter(state);
        var dispatcher = new IpcDispatcher(stateProvider);

        using var startupEvents = new StartupEventHub(state);
        LifecycleHandlerRegistration.RegisterAll(dispatcher, state, new NoOpSdkBootstrap(), startupEvents, () => { });

        dispatcher.EnsureLifecycleOpsHaveHandlers();
    }

    [Fact]
    public async Task StartupSubscribe_Relays_Progress_And_Ready()
    {
        var state = new DaemonStateMachine();
        state.Transition(DaemonState.Initializing);
        var dispatcher = new IpcDispatcher(new DaemonStateProviderAdapter(state));
        using var startupEvents = new StartupEventHub(state);
        LifecycleHandlerRegistration.RegisterAll(
            dispatcher,
            state,
            new NoOpSdkBootstrap(),
            startupEvents,
            () => { });

        var channel = new CapturingChannel();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var request = new IpcRequest(
            IpcOps.DaemonStartupSubscribe,
            JsonSerializer.SerializeToElement(new EmptyArgs(), TestJsonContext.Default.EmptyArgs))
        { CorrelationId = Guid.NewGuid().ToString("N") };

        var dispatch = dispatcher.DispatchAsync(request, channel, cts.Token);
        await channel.FirstEvent.Task.WaitAsync(cts.Token);
        startupEvents.Report(new DaemonStartupEvent
        {
            Kind = "ep-progress",
            State = Foundry.Core.Errors.DaemonState.Initializing,
            EpName = "CUDA",
            Percent = 42,
        });

        var progress = await channel.ProgressEvent.Task.WaitAsync(cts.Token);
        Assert.Equal("ep-progress", progress.EventType);
        Assert.Equal("CUDA", progress.Payload.GetProperty("ep_name").GetString());
        Assert.Equal(42, progress.Payload.GetProperty("percent").GetDouble());

        state.Transition(DaemonState.Ready);
        await dispatch.WaitAsync(cts.Token);
        var response = await channel.ResponseSent.Task.WaitAsync(cts.Token);
        var status = JsonSerializer.Deserialize(
            response.GetRawText(),
            TestJsonContext.Default.DaemonStatusResponse);
        Assert.NotNull(status);
        Assert.Equal(Foundry.Core.Errors.DaemonState.Ready, status!.State);
    }

    private static async Task<Stream> ConnectClientAsync(DaemonAddress address, CancellationToken ct)
    {
        if (address.Kind == DaemonAddress.AddressKind.WindowsNamedPipe)
        {
            var pipe = new NamedPipeClientStream(".", address.Value, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(ct);
            return pipe;
        }

        else
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(address.Value), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
    }

    private static DaemonAddress CreateIsolatedAddress()
    {
        if (OperatingSystem.IsWindows())
        {
            return DaemonAddress.FromEndpoint(
                DaemonAddress.AddressKind.WindowsNamedPipe,
                $"foundry-cli-test-{Guid.NewGuid():N}");
        }

        var path = Path.Combine(Path.GetTempPath(), $"foundry-cli-test-{Guid.NewGuid():N}.sock");
        return DaemonAddress.FromEndpoint(DaemonAddress.AddressKind.UnixDomainSocket, path);
    }

    private static async Task Send(Stream s, IpcMessage msg, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(msg, IpcJsonContext.Default.IpcMessage);
        await NdjsonFramer.WriteFrameAsync(s, bytes, ct);
        await s.FlushAsync(ct);
    }

    private sealed class CapturingChannel : IIpcResponseChannel
    {
        public TaskCompletionSource<(string EventType, JsonElement Payload)> ProgressEvent { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstEvent { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<JsonElement> ResponseSent { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SendErrorAsync(
            string correlationId,
            string opId,
            string errorKind,
            string message,
            JsonElement payload,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException(message);

        public Task SendResponseAsync(string correlationId, string opId, JsonElement result, CancellationToken cancellationToken)
        {
            ResponseSent.TrySetResult(result.Clone());
            return Task.CompletedTask;
        }

        public Task SendProgressAsync(
            string correlationId,
            string opId,
            string stage,
            double? percent,
            string? message,
            JsonElement payload,
            CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task SendStreamEventAsync(
            string correlationId,
            string opId,
            string eventType,
            JsonElement payload,
            CancellationToken cancellationToken)
        {
            FirstEvent.TrySetResult();
            if (eventType == "ep-progress")
            {
                ProgressEvent.TrySetResult((eventType, payload.Clone()));
            }
            return Task.CompletedTask;
        }
    }
}

/// <summary>
/// Local source-gen JSON context for the lifecycle integration tests so we
/// don't have to take a dependency on the daemon-internal context.
/// </summary>
[System.Text.Json.Serialization.JsonSerializable(typeof(EmptyArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DaemonStatusResponse))]
internal sealed partial class TestJsonContext : System.Text.Json.Serialization.JsonSerializerContext { }
