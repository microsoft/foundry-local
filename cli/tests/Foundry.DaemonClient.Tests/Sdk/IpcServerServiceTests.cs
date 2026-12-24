// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Config;
using Foundry.Core.Daemon;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Process;
using Foundry.DaemonClient.Sdk;
using Foundry.DaemonClient.Tests.TestDoubles;
using NSubstitute;

namespace Foundry.DaemonClient.Tests.Sdk;

public class IpcServerServiceTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task StartAsync_EnsuresReady_ThenQueriesWebUrls()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(new[] { "http://127.0.0.1:5273" }));
        var gateway = new FakeFoundryDaemonGateway(client);
        var sut = new IpcServerService(gateway);

        var status = await sut.StartAsync();

        Assert.True(status.Running);
        Assert.Equal(new[] { "http://127.0.0.1:5273" }, status.Urls);
        Assert.Equal(1, gateway.EnsureReadyCount);
        Assert.Equal("daemon.web-urls", client.Calls[0].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetStatusAsync_SkipsEnsureReady_WhenDaemonRunning()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonStatusResponse>(
            (_, _) => new DaemonStatusResponse(DaemonState.Ready, null));
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(new[] { "http://127.0.0.1:5273" }));
        var gateway = new FakeFoundryDaemonGateway(client);
        var sut = new IpcServerService(gateway);

        var status = await sut.GetStatusAsync();

        Assert.Equal(DaemonState.Ready, status.State);
        Assert.True(status.Running);
        Assert.Equal(0, gateway.EnsureReadyCount);
        Assert.Equal(0, gateway.ConnectCount); // never spawns
        Assert.Equal(1, gateway.TryConnectCount);
        Assert.Equal("daemon.status", client.Calls[0].OpId);
        Assert.Equal("daemon.web-urls", client.Calls[1].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetStatusAsync_NonReadyState_ReportsState_AndDiagnostic()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonStatusResponse>(
            (_, _) => new DaemonStatusResponse(DaemonState.Initializing, null));
        var gateway = new FakeFoundryDaemonGateway(client);
        var sut = new IpcServerService(gateway);

        var status = await sut.GetStatusAsync();

        Assert.Equal(DaemonState.Initializing, status.State);
        Assert.False(status.Running);
        Assert.Empty(status.Urls);
        Assert.Null(status.Diagnostic);
        Assert.Equal(0, gateway.EnsureReadyCount);
        Assert.Equal(0, gateway.ConnectCount);
        Assert.Single(client.Calls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetStatusAsync_FailedState_SurfacesDiagnostic()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonStatusResponse>(
            (_, _) => new DaemonStatusResponse(DaemonState.Failed, "EP download failed"));
        var sut = new IpcServerService(new FakeFoundryDaemonGateway(client));

        var status = await sut.GetStatusAsync();

        Assert.Equal(DaemonState.Failed, status.State);
        Assert.False(status.Running);
        Assert.Equal("EP download failed", status.Diagnostic);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetStatusAsync_NoDaemonListening_ReportsNullState_NeverSpawns()
    {
        var gateway = new FakeFoundryDaemonGateway(new FakeIpcClient()) { DaemonAvailable = false };
        var sut = new IpcServerService(gateway);

        var status = await sut.GetStatusAsync();

        Assert.Null(status.State);
        Assert.False(status.Running);
        Assert.Empty(status.Urls);
        Assert.Equal(0, gateway.ConnectCount);
        Assert.Equal(1, gateway.TryConnectCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StopAsync_SkipsEnsureReady_AndDispatchesShutdown_NeverSpawns()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, EmptyArgs>((_, _) => new EmptyArgs());
        var gateway = new FakeFoundryDaemonGateway(client);
        var sut = new IpcServerService(gateway);

        await sut.StopAsync();

        Assert.Equal("daemon.shutdown", client.Calls[0].OpId);
        Assert.Equal(0, gateway.EnsureReadyCount);
        Assert.Equal(0, gateway.ConnectCount);
        Assert.Equal(1, gateway.TryConnectCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StopAsync_WaitsForDiscoveredDaemonProcessToDisappear()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, EmptyArgs>((_, _) => new EmptyArgs());
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = false };
        gateway.DaemonAvailabilitySequence.Enqueue(true);
        var discovery = CreateDiscovery(processId: 1234);
        var processStates = new Queue<bool>(new[] { true, true, false });
        var options = new DaemonGatewayOptions
        {
            DaemonShutdownTimeout = TimeSpan.FromSeconds(1),
            InitialConnectPollInterval = TimeSpan.Zero,
            MaxConnectPollInterval = TimeSpan.Zero,
        };
        var sut = new IpcServerService(
            gateway,
            options: options,
            discoveryFileExists: _ => Task.FromResult(false),
            processMonitor: new FakeDaemonProcessMonitor(discovery, () => processStates.Dequeue()));

        await sut.StopAsync();

        Assert.Empty(processStates);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StopAsync_DaemonProcessRemainsPresent_ReportsIncompleteCleanup()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, EmptyArgs>((_, _) => new EmptyArgs());
        var gateway = new FakeFoundryDaemonGateway(client);
        var discovery = CreateDiscovery(processId: 1234);
        var options = new DaemonGatewayOptions
        {
            DaemonShutdownTimeout = TimeSpan.FromMilliseconds(20),
            InitialConnectPollInterval = TimeSpan.Zero,
            MaxConnectPollInterval = TimeSpan.Zero,
        };
        var sut = new IpcServerService(
            gateway,
            options: options,
            processMonitor: new FakeDaemonProcessMonitor(discovery, () => true));

        var exception = await Assert.ThrowsAsync<DaemonUnreachableException>(() => sut.StopAsync());

        Assert.Contains("process 1234", exception.Message);
        Assert.Contains("resources may still be bound", exception.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Unit")]
    public async Task StopOrRestartAsync_StaleCapturedPid_WaitsForReplacementIpcAndDiscovery(bool restart)
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, EmptyArgs>((_, _) => new EmptyArgs());
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(new[] { "http://127.0.0.1:6000" }));
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = false };
        gateway.DaemonAvailabilitySequence.Enqueue(true);  // Connected replacement accepts shutdown.
        gateway.DaemonAvailabilitySequence.Enqueue(true);  // Captured predecessor is gone, replacement still reachable.
        gateway.DaemonAvailabilitySequence.Enqueue(false); // IPC closed, discovery still present.
        gateway.DaemonAvailabilitySequence.Enqueue(false); // Discovery finally removed.
        if (restart)
        {
            gateway.DaemonAvailabilitySequence.Enqueue(false); // Start must spawn, not reuse the replacement.
        }
        var discoveryStates = new Queue<bool>(new[] { true, false });
        var sut = new IpcServerService(
            gateway,
            options: new DaemonGatewayOptions
            {
                IpcConnectTimeout = TimeSpan.FromSeconds(5),
                InitialConnectPollInterval = TimeSpan.Zero,
                MaxConnectPollInterval = TimeSpan.Zero,
            },
            discoveryFileExists: _ => Task.FromResult(discoveryStates.Dequeue()),
            processMonitor: new FakeDaemonProcessMonitor(CreateDiscovery(1234), () => false));

        if (restart)
        {
            var status = await sut.RestartAsync();
            Assert.True(status.Running);
        }
        else
        {
            await sut.StopAsync();
        }

        Assert.Empty(gateway.DaemonAvailabilitySequence);
        Assert.Empty(discoveryStates);
        Assert.Equal(restart ? 5 : 4, gateway.TryConnectCount);
        Assert.Equal(restart ? 1 : 0, gateway.ConnectCount);
        Assert.Equal("daemon.shutdown", client.Calls[0].OpId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Unit")]
    public async Task StopOrRestartAsync_StaleCapturedPidAndReachableReplacement_TimesOutWithoutSpawning(bool restart)
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, EmptyArgs>((_, _) => new EmptyArgs());
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(new[] { "http://127.0.0.1:6000" }));
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = true };
        var sut = new IpcServerService(
            gateway,
            options: new DaemonGatewayOptions
            {
                // Expire on the first fallback probe, without wall-clock sleeps.
                IpcConnectTimeout = TimeSpan.Zero,
                InitialConnectPollInterval = TimeSpan.Zero,
                MaxConnectPollInterval = TimeSpan.Zero,
            },
            discoveryFileExists: _ => throw new InvalidOperationException("Replacement IPC is still reachable."),
            processMonitor: new FakeDaemonProcessMonitor(CreateDiscovery(1234), () => false));

        var exception = await Assert.ThrowsAsync<DaemonUnreachableException>(async () =>
        {
            if (restart)
            {
                await sut.RestartAsync();
            }
            else
            {
                await sut.StopAsync();
            }
        });

        Assert.Contains("did not finish stopping", exception.Message);
        Assert.Equal(2, gateway.TryConnectCount);
        Assert.Equal(0, gateway.ConnectCount);
        Assert.Equal(0, gateway.EnsureReadyCount);
        Assert.Single(client.Calls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StopAsync_NoDaemonListening_IsIdempotentNoOp_NeverSpawns()
    {
        var gateway = new FakeFoundryDaemonGateway(new FakeIpcClient()) { DaemonAvailable = false };
        var sut = new IpcServerService(gateway);

        await sut.StopAsync();

        Assert.Equal(0, gateway.ConnectCount);
        Assert.Equal(1, gateway.TryConnectCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Unit")]
    public async Task StopAsync_NoDaemonListening_WaitsOnlyForCapturedProcess(bool initiallyPresent)
    {
        var gateway = new FakeFoundryDaemonGateway(new FakeIpcClient()) { DaemonAvailable = false };
        var processStates = new Queue<bool>(
            initiallyPresent ? new[] { true, false } : new[] { false });
        var sut = new IpcServerService(
            gateway,
            options: new DaemonGatewayOptions
            {
                InitialConnectPollInterval = TimeSpan.Zero,
                MaxConnectPollInterval = TimeSpan.Zero,
            },
            discoveryFileExists: _ => throw new InvalidOperationException("No daemon received shutdown."),
            processMonitor: new FakeDaemonProcessMonitor(CreateDiscovery(1234), () => processStates.Dequeue()));

        await sut.StopAsync();

        Assert.Empty(processStates);
        Assert.Equal(0, gateway.ConnectCount);
        Assert.Equal(1, gateway.TryConnectCount);
    }

    private static DaemonDiscoveryInfo CreateDiscovery(int processId) =>
        new(
            ProcessId: processId,
            WebUrls: Array.Empty<string>(),
            ProtocolVersion: ProtocolVersion.Current,
            DaemonVersion: "1.0.0",
            PackageVersion: "1.0.0",
            SdkVersion: "1.0.0",
            StartedAt: DateTimeOffset.UtcNow,
            LogFile: "daemon.log");

    private sealed class FakeDaemonProcessMonitor(
        DaemonDiscoveryInfo? discovery,
        Func<bool> isPresent) : IDaemonProcessMonitor
    {
        public Task<DaemonDiscoveryInfo?> CaptureAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(discovery);
        }

        public bool IsPresent(DaemonDiscoveryInfo daemon) => isPresent();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [Trait("Category", "Unit")]
    public async Task StopAsync_ProtocolMismatch_UsesOlderProtocolShutdownPath(int actualVersion)
    {
        var client = new FakeIpcClient();
        var gateway = new FakeFoundryDaemonGateway(client)
        {
            TryConnectException = new DaemonProtocolVersionMismatchException(
                ProtocolVersion.Current,
                actualVersion: actualVersion),
        };
        var sut = new IpcServerService(gateway);

        await sut.StopAsync();

        Assert.Equal(new[] { actualVersion }, gateway.CompatibilityConnectVersions);
        Assert.Empty(client.Calls);
        Assert.Equal(0, gateway.ConnectCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StopAsync_UnknownProtocolMismatch_DoesNotAttemptCompatibilityConnection()
    {
        var mismatch = new DaemonProtocolVersionMismatchException(
            ProtocolVersion.Current,
            actualVersion: ProtocolVersion.Current + 1);
        var gateway = new FakeFoundryDaemonGateway(new FakeIpcClient())
        {
            TryConnectException = mismatch,
        };
        var sut = new IpcServerService(gateway);

        var actual = await Assert.ThrowsAsync<DaemonProtocolVersionMismatchException>(
            () => sut.StopAsync());

        Assert.Same(mismatch, actual);
        Assert.Empty(gateway.CompatibilityConnectVersions);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StopAsync_DaemonStartupFailed_IsIdempotentNoOp()
    {
        // A Failed daemon rejects daemon.shutdown via the dispatcher and the
        // IPC client surfaces that as DaemonStartupFailedException. `server
        // stop` should still report success so users can re-run it safely.
        var client = new FakeIpcClient();
        client.EnqueueException(new DaemonStartupFailedException("EP download failed"));
        var sut = new IpcServerService(new FakeFoundryDaemonGateway(client));

        await sut.StopAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StopAsync_DaemonShuttingDown_IsIdempotentNoOp()
    {
        var client = new FakeIpcClient();
        client.EnqueueException(new DaemonShuttingDownException());
        var sut = new IpcServerService(new FakeFoundryDaemonGateway(client));

        await sut.StopAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StopAsync_DaemonDropsConnectionMidShutdown_IsIdempotentNoOp()
    {
        var client = new FakeIpcClient();
        client.EnqueueException(new DaemonUnreachableException("connection closed"));
        var sut = new IpcServerService(new FakeFoundryDaemonGateway(client));

        await sut.StopAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RestartAsync_WaitsForDaemonToStop_BeforeStartingFreshDaemon()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, EmptyArgs>((_, _) => new EmptyArgs());
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(new[] { "http://127.0.0.1:6000" }));
        var gateway = new FakeFoundryDaemonGateway(client);
        gateway.DaemonAvailabilitySequence.Enqueue(true);  // StopAsync sees the daemon.
        gateway.DaemonAvailabilitySequence.Enqueue(true);  // Shutdown accepted, IPC still draining.
        gateway.DaemonAvailabilitySequence.Enqueue(false); // IPC closed; discovery still present (web port not yet released).
        gateway.DaemonAvailabilitySequence.Enqueue(false); // IPC closed; discovery now gone — fully stopped.
        gateway.DaemonAvailabilitySequence.Enqueue(false); // StartAsync takes the spawn path.
        var discoveryStates = new Queue<bool>(new[] { true, false });
        var options = new DaemonGatewayOptions
        {
            IpcConnectTimeout = TimeSpan.FromMilliseconds(100),
            InitialConnectPollInterval = TimeSpan.Zero,
            MaxConnectPollInterval = TimeSpan.Zero,
        };
        var spawnOptions = new Foundry.Core.Sdk.Dtos.DaemonSpawnOptions(Port: 6000);
        var sut = new IpcServerService(
            gateway,
            options: options,
            discoveryFileExists: _ => Task.FromResult(discoveryStates.Count > 0 ? discoveryStates.Dequeue() : false));

        var status = await sut.RestartAsync(spawnOptions);

        Assert.True(status.Running);
        Assert.Equal(new[] { "http://127.0.0.1:6000" }, status.Urls);
        Assert.Equal(1, gateway.ConnectCount);
        Assert.Single(gateway.ConnectSpawnOptions);
        Assert.Same(spawnOptions, gateway.ConnectSpawnOptions[0]);
        Assert.Equal("daemon.shutdown", client.Calls[0].OpId);
        Assert.Equal("daemon.web-urls", client.Calls[1].OpId);
        Assert.Empty(discoveryStates); // Both discovery probes were consumed.
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [Trait("Category", "Unit")]
    public async Task RestartAsync_OlderProtocolMismatch_WaitsForIpcAndDiscoveryToDisappear_BeforeSpawning(int actualVersion)
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(new[] { "http://127.0.0.1:6000" }));
        var gateway = Substitute.For<IFoundryDaemonGateway>();
        var connectAttempts = 0;
        gateway.TryConnectAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            connectAttempts++;
            return connectAttempts <= 3
                ? Task.FromException<IIpcClient?>(new DaemonProtocolVersionMismatchException(
                    ProtocolVersion.Current, actualVersion: actualVersion))
                : Task.FromResult<IIpcClient?>(null);
        });
        gateway.ConnectAsync(Arg.Any<Foundry.Core.Sdk.Dtos.DaemonSpawnOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IIpcClient>(client));
        var discoveryStates = new Queue<bool>(new[] { true, false });
        var options = new DaemonGatewayOptions
        {
            IpcConnectTimeout = TimeSpan.FromSeconds(5),
            InitialConnectPollInterval = TimeSpan.Zero,
            MaxConnectPollInterval = TimeSpan.Zero,
        };
        var spawnOptions = new Foundry.Core.Sdk.Dtos.DaemonSpawnOptions(Port: 6000);
        var sut = new IpcServerService(
            gateway,
            options: options,
            discoveryFileExists: _ =>
            {
                Assert.InRange(connectAttempts, 4, 5);
                return Task.FromResult(discoveryStates.Dequeue());
            });

        var status = await sut.RestartAsync(spawnOptions);

        Assert.True(status.Running);
        Assert.Equal(new[] { "http://127.0.0.1:6000" }, status.Urls);
        Assert.Equal(6, connectAttempts);
        Assert.Empty(discoveryStates);
        await gateway.Received(1).TryShutdownIncompatibleDaemonAsync(actualVersion, Arg.Any<CancellationToken>());
        await gateway.Received(1).ConnectAsync(spawnOptions, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [Trait("Category", "Unit")]
    public async Task RestartAsync_OlderProtocolMismatchNeverStops_UsesExistingTimeout_AndDoesNotSpawn(int actualVersion)
    {
        var gateway = new FakeFoundryDaemonGateway(new FakeIpcClient())
        {
            TryConnectException = new DaemonProtocolVersionMismatchException(
                ProtocolVersion.Current, actualVersion: actualVersion),
        };
        var options = new DaemonGatewayOptions
        {
            IpcConnectTimeout = TimeSpan.FromMilliseconds(20),
            InitialConnectPollInterval = TimeSpan.Zero,
            MaxConnectPollInterval = TimeSpan.Zero,
        };
        var sut = new IpcServerService(
            gateway,
            options: options,
            discoveryFileExists: _ => throw new InvalidOperationException("IPC is still reachable."));

        var exception = await Assert.ThrowsAsync<DaemonUnreachableException>(() => sut.RestartAsync());

        Assert.Contains("did not finish stopping", exception.Message);
        Assert.True(gateway.TryConnectCount >= 2);
        Assert.Equal(new[] { actualVersion }, gateway.CompatibilityConnectVersions);
        Assert.Equal(0, gateway.ConnectCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [Trait("Category", "Unit")]
    public async Task RestartAsync_OlderProtocolMismatch_CancelledDuringWait_DoesNotSpawn(int actualVersion)
    {
        using var cancellation = new CancellationTokenSource();
        var gateway = Substitute.For<IFoundryDaemonGateway>();
        var connectAttempts = 0;
        gateway.TryConnectAsync(cancellation.Token).Returns(_ =>
        {
            connectAttempts++;
            if (connectAttempts == 2)
            {
                cancellation.Cancel();
            }
            return Task.FromException<IIpcClient?>(new DaemonProtocolVersionMismatchException(
                ProtocolVersion.Current, actualVersion: actualVersion));
        });
        var sut = new IpcServerService(gateway);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sut.RestartAsync(cancellationToken: cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Equal(2, connectAttempts);
        await gateway.Received(1).TryShutdownIncompatibleDaemonAsync(actualVersion, cancellation.Token);
        await gateway.DidNotReceive().ConnectAsync(
            Arg.Any<Foundry.Core.Sdk.Dtos.DaemonSpawnOptions?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [Trait("Category", "Unit")]
    public async Task RestartAsync_UnknownProtocolMismatchDuringWait_Propagates_AndDoesNotSpawn(int actualVersion)
    {
        var mismatch = new DaemonProtocolVersionMismatchException(ProtocolVersion.Current, actualVersion);
        var client = new FakeIpcClient();
        var gateway = new FakeFoundryDaemonGateway(client);
        client.EnqueueResponse<EmptyArgs, EmptyArgs>((_, _) =>
        {
            gateway.TryConnectException = mismatch;
            return new EmptyArgs();
        });
        var sut = new IpcServerService(gateway);

        var actual = await Assert.ThrowsAsync<DaemonProtocolVersionMismatchException>(() => sut.RestartAsync());

        Assert.Same(mismatch, actual);
        Assert.Equal(2, gateway.TryConnectCount);
        Assert.Empty(gateway.CompatibilityConnectVersions);
        Assert.Equal(0, gateway.ConnectCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RestartAsync_DaemonNeverStops_ThrowsDaemonUnreachableException()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, EmptyArgs>((_, _) => new EmptyArgs());
        // Daemon stays reachable forever — WaitUntilStoppedAsync must time out
        // rather than spawn a new daemon over the live old one.
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = true };
        var options = new DaemonGatewayOptions
        {
            IpcConnectTimeout = TimeSpan.FromMilliseconds(20),
            InitialConnectPollInterval = TimeSpan.Zero,
            MaxConnectPollInterval = TimeSpan.Zero,
        };
        var sut = new IpcServerService(
            gateway,
            options: options,
            discoveryFileExists: _ => Task.FromResult(true));

        var ex = await Assert.ThrowsAsync<DaemonUnreachableException>(() => sut.RestartAsync());
        Assert.Contains("did not finish stopping", ex.Message);
        Assert.Equal(0, gateway.ConnectCount); // Never spawned the new daemon.
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RestartAsync_CancelledDuringWait_ThrowsOperationCanceledException_AndDoesNotSpawn()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, EmptyArgs>((_, _) => new EmptyArgs());
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = true };
        var options = new DaemonGatewayOptions
        {
            IpcConnectTimeout = TimeSpan.FromSeconds(30),
            InitialConnectPollInterval = TimeSpan.FromMilliseconds(10),
            MaxConnectPollInterval = TimeSpan.FromMilliseconds(10),
        };
        var sut = new IpcServerService(
            gateway,
            options: options,
            discoveryFileExists: _ => Task.FromResult(true));
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sut.RestartAsync(cancellationToken: cts.Token));
        Assert.Equal(0, gateway.ConnectCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StartAsync_ForwardsSpawnOptions_ToGateway_OnFreshSpawn()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(new[] { "http://127.0.0.1:6000" }));
        // Daemon NOT listening — service must take the spawn path and forward
        // the options to ConnectAsync.
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = false };
        var sut = new IpcServerService(gateway);

        var opts = new Foundry.Core.Sdk.Dtos.DaemonSpawnOptions(Port: 6000, IdleTimeout: TimeSpan.FromMinutes(5));
        await sut.StartAsync(opts);

        Assert.Single(gateway.ConnectSpawnOptions);
        Assert.Same(opts, gateway.ConnectSpawnOptions[0]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StartAsync_DaemonAlreadyListening_DoesNotSpawn_IgnoresSpawnOptions()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(new[] { "http://127.0.0.1:5273" }));
        var gateway = new FakeFoundryDaemonGateway(client); // DaemonAvailable=true (default)
        var sut = new IpcServerService(gateway);

        var opts = new Foundry.Core.Sdk.Dtos.DaemonSpawnOptions(Port: 6000);
        await sut.StartAsync(opts);

        // The reused-daemon path must never spawn — that's the only way the
        // existing daemon's port stays authoritative.
        Assert.Equal(0, gateway.ConnectCount);
        Assert.Empty(gateway.ConnectSpawnOptions);
        Assert.Equal(1, gateway.TryConnectCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StartAsync_NoSpawnOptions_ForwardsNull_OnFreshSpawn()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(new[] { "http://127.0.0.1:5273" }));
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = false };
        var sut = new IpcServerService(gateway);

        await sut.StartAsync();

        Assert.Single(gateway.ConnectSpawnOptions);
        Assert.Null(gateway.ConnectSpawnOptions[0]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StartAsync_ConfigResolverWithoutPortOverride_OmitsPort()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(new[] { "http://127.0.0.1:6000" }));
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = false };
        var sut = new IpcServerService(
            gateway,
            config: new TestConfigResolver(portOverride: null, idleTimeout: TimeSpan.FromMinutes(5)));

        await sut.StartAsync();

        Assert.Single(gateway.ConnectSpawnOptions);
        Assert.Null(gateway.ConnectSpawnOptions[0]!.Port);
        Assert.Equal(TimeSpan.FromMinutes(5), gateway.ConnectSpawnOptions[0]!.IdleTimeout);
        Assert.Equal(FoundryConfig.DefaultLogLevel, gateway.ConnectSpawnOptions[0]!.LogLevel);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StartAsync_ConfigResolverWithPortOverride_ForwardsPort()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(new[] { "http://127.0.0.1:6500" }));
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = false };
        var sut = new IpcServerService(gateway, config: new TestConfigResolver(portOverride: 6500));

        await sut.StartAsync();

        Assert.Single(gateway.ConnectSpawnOptions);
        Assert.Equal(6500, gateway.ConnectSpawnOptions[0]!.Port);
    }

    private sealed class ThrowingGateway : IFoundryDaemonGateway
    {
        private readonly Exception _ex;
        public ThrowingGateway(Exception ex) => _ex = ex;
        public Task<IIpcClient> ConnectAsync(CancellationToken cancellationToken)
            => throw _ex;
        public Task<IIpcClient> ConnectAsync(Foundry.Core.Sdk.Dtos.DaemonSpawnOptions? spawnOptions, CancellationToken cancellationToken)
            => throw _ex;
        public Task<IIpcClient?> TryConnectAsync(CancellationToken cancellationToken)
            => throw _ex;
        public Task EnsureReadyAsync(IIpcClient client, IProgress<DaemonStartupEvent>? sink, CancellationToken ct)
            => throw _ex;
    }

    private sealed class TestConfigResolver : IConfigResolver
    {
        private readonly int? _portOverride;
        private readonly TimeSpan? _idleTimeout;

        public TestConfigResolver(int? portOverride = null, TimeSpan? idleTimeout = null)
        {
            _portOverride = portOverride;
            _idleTimeout = idleTimeout;
        }

        public int ResolveServerPort(int? cliOverride = null) => cliOverride ?? _portOverride ?? FoundryConfig.DefaultServerPort;
        public int? ResolveServerPortOverride(int? cliOverride = null) => cliOverride ?? _portOverride;
        public string? ResolveCacheDirectory(string? cliOverride = null) => cliOverride;
        public TimeSpan? ResolveIdleTimeout(int? cliOverrideMinutes = null) =>
            cliOverrideMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : _idleTimeout;
        public string ResolveLogLevel(string? cliOverride = null) => cliOverride ?? FoundryConfig.DefaultLogLevel;
        public bool ResolveNoColor() => false;
        public bool ResolveForceColor() => false;
    }
}
