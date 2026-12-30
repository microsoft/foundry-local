// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Process;
using Foundry.DaemonClient.Tests.TestDoubles;

namespace Foundry.DaemonClient.Tests.Gateway;

public class DaemonGatewayConnectTests
{
    private static readonly DaemonAddress Address = DaemonAddress.ForCurrentUser();

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConnectAsync_HappyPath_ReturnsExistingClient_WithoutSpawning()
    {
        var existing = new FakeIpcClient();
        var connector = new ScriptedConnector(addr => existing);
        var spawnLock = new RecordingLock();
        var launcher = new RecordingLauncher();

        var gateway = NewGateway(connector, spawnLock, launcher);

        var client = await gateway.ConnectAsync(CancellationToken.None);

        Assert.Same(existing, client);
        Assert.Empty(launcher.SpawnCalls);
        Assert.Equal(0, spawnLock.AcquireCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryShutdownIncompatibleDaemonAsync_UsesRequestedProtocolAndOnlyDispatchesShutdown()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, EmptyArgs>((_, _) => new EmptyArgs());
        var connector = new ScriptedConnector(_ => client);
        var gateway = NewGateway(connector, new RecordingLock(), new RecordingLauncher());

        await gateway.TryShutdownIncompatibleDaemonAsync(1, CancellationToken.None);

        Assert.Equal(new[] { 1 }, connector.ExplicitProtocolVersions);
        Assert.Single(client.Calls);
        Assert.Equal(IpcOps.DaemonShutdown, client.Calls[0].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryShutdownIncompatibleDaemonAsync_ReconnectFailureIsActionable()
    {
        var connector = new ScriptedConnector(_ => null);
        var gateway = NewGateway(connector, new RecordingLock(), new RecordingLauncher());

        var exception = await Assert.ThrowsAsync<DaemonUnreachableException>(
            () => gateway.TryShutdownIncompatibleDaemonAsync(1, CancellationToken.None));

        Assert.Contains("protocol 1", exception.Message);
        Assert.Contains("server stop", exception.Hint);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConnectAsync_WhenNoDaemon_AcquiresLock_Spawns_AndPolls()
    {
        // First TryConnect returns null (no daemon).
        // Second TryConnect (inside lock, before spawn) returns null too.
        // After spawn, third TryConnect returns a client.
        var connectsBeforeSuccess = 0;
        var existing = new FakeIpcClient();
        var connector = new ScriptedConnector(_ =>
        {
            connectsBeforeSuccess++;
            return connectsBeforeSuccess >= 3 ? existing : null;
        });
        var spawnLock = new RecordingLock();
        var launcher = new RecordingLauncher();

        var gateway = NewGateway(connector, spawnLock, launcher,
            options: new DaemonGatewayOptions
            {
                IpcConnectTimeout = TimeSpan.FromSeconds(2),
                InitialConnectPollInterval = TimeSpan.FromMilliseconds(1),
                MaxConnectPollInterval = TimeSpan.FromMilliseconds(5),
                SpawnLockTimeout = TimeSpan.FromSeconds(1),
            });

        var client = await gateway.ConnectAsync(CancellationToken.None);

        Assert.Same(existing, client);
        Assert.Equal(3, connector.CallCount);
        Assert.Equal(1, spawnLock.AcquireCount);
        Assert.Equal(1, spawnLock.ReleaseCount);
        Assert.Single(launcher.SpawnCalls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConnectAsync_RaceWinnerSpawned_DoesNotSpawnAgain()
    {
        // First TryConnect returns null. Inside the lock, the next TryConnect
        // succeeds — i.e. another CLI process beat us to spawning.
        var existing = new FakeIpcClient();
        var calls = 0;
        var connector = new ScriptedConnector(_ =>
        {
            calls++;
            return calls >= 2 ? existing : null;
        });
        var spawnLock = new RecordingLock();
        var launcher = new RecordingLauncher();

        var gateway = NewGateway(connector, spawnLock, launcher);

        var client = await gateway.ConnectAsync(CancellationToken.None);

        Assert.Same(existing, client);
        Assert.Empty(launcher.SpawnCalls);
        Assert.Equal(1, spawnLock.ReleaseCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConnectAsync_LockAcquisitionTimeout_ThrowsDaemonUnreachable()
    {
        var connector = new ScriptedConnector(_ => null);
        var spawnLock = new RecordingLock(returnNull: true);
        var launcher = new RecordingLauncher();

        var gateway = NewGateway(connector, spawnLock, launcher,
            options: new DaemonGatewayOptions { SpawnLockTimeout = TimeSpan.FromMilliseconds(10) });

        var ex = await Assert.ThrowsAsync<DaemonUnreachableException>(
            () => gateway.ConnectAsync(CancellationToken.None));
        Assert.Contains("spawn lock", ex.Message);
        Assert.Empty(launcher.SpawnCalls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConnectAsync_SpawnFailure_BubblesDaemonUnreachable_AndReleasesLock()
    {
        var connector = new ScriptedConnector(_ => null);
        var spawnLock = new RecordingLock();
        var launcher = new RecordingLauncher(throwOnSpawn:
            new DaemonUnreachableException("foundrylocald not found at /opt/x/foundrylocald."));

        var gateway = NewGateway(connector, spawnLock, launcher);

        var ex = await Assert.ThrowsAsync<DaemonUnreachableException>(
            () => gateway.ConnectAsync(CancellationToken.None));
        Assert.Contains("not found", ex.Message);
        Assert.Equal(1, spawnLock.ReleaseCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Unit")]
    public async Task ConnectAsync_InvalidCachePath_ReportsInvalidArgumentWithoutSpawning(bool absolute)
    {
        var connector = new ScriptedConnector(_ => null);
        var spawnLock = new RecordingLock();
        var launcher = new RecordingLauncher();
        var gateway = NewGateway(connector, spawnLock, launcher);
        const string invalidPath = "invalid\0cache";
        var options = new DaemonSpawnOptions(CacheDirectory: absolute
            ? Path.Combine(AppContext.BaseDirectory, invalidPath)
            : invalidPath);

        var ex = await Assert.ThrowsAsync<FoundryException>(
            () => gateway.ConnectAsync(options, CancellationToken.None));

        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("cache directory", ex.Message);
        Assert.Empty(launcher.SpawnCalls);
        Assert.Equal(1, spawnLock.ReleaseCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConnectAsync_PollExpires_ThrowsDaemonUnreachable_AndReleasesLock()
    {
        var connector = new ScriptedConnector(_ => null);
        var spawnLock = new RecordingLock();
        var launcher = new RecordingLauncher();

        var gateway = NewGateway(connector, spawnLock, launcher,
            options: new DaemonGatewayOptions
            {
                IpcConnectTimeout = TimeSpan.FromMilliseconds(50),
                InitialConnectPollInterval = TimeSpan.FromMilliseconds(5),
                MaxConnectPollInterval = TimeSpan.FromMilliseconds(10),
                SpawnLockTimeout = TimeSpan.FromSeconds(1),
            });

        var ex = await Assert.ThrowsAsync<DaemonUnreachableException>(
            () => gateway.ConnectAsync(CancellationToken.None));
        Assert.Contains("did not start listening", ex.Message);
        Assert.Equal(1, spawnLock.ReleaseCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConnectAsync_HonoursCancellationDuringPoll()
    {
        var connector = new ScriptedConnector(_ => null);
        var spawnLock = new RecordingLock();
        var launcher = new RecordingLauncher();
        using var cts = new CancellationTokenSource();

        var gateway = NewGateway(connector, spawnLock, launcher,
            options: new DaemonGatewayOptions
            {
                IpcConnectTimeout = TimeSpan.FromSeconds(30),
                InitialConnectPollInterval = TimeSpan.FromMilliseconds(20),
                MaxConnectPollInterval = TimeSpan.FromMilliseconds(20),
                SpawnLockTimeout = TimeSpan.FromSeconds(1),
            });

        var task = gateway.ConnectAsync(cts.Token);
        cts.CancelAfter(TimeSpan.FromMilliseconds(20));

        // Use ThrowsAnyAsync — runtime may surface OperationCanceledException
        // or the more-specific TaskCanceledException depending on which await
        // observes the cancellation first.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await task);
        Assert.Equal(1, spawnLock.ReleaseCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConnectAsync_PassesSpawnOptionsToLauncher_OnFreshSpawn()
    {
        var connectsBeforeSuccess = 0;
        var existing = new FakeIpcClient();
        var connector = new ScriptedConnector(_ =>
        {
            connectsBeforeSuccess++;
            return connectsBeforeSuccess >= 3 ? existing : null;
        });
        var spawnLock = new RecordingLock();
        var launcher = new RecordingLauncher();

        var gateway = NewGateway(connector, spawnLock, launcher,
            options: new DaemonGatewayOptions
            {
                IpcConnectTimeout = TimeSpan.FromSeconds(2),
                InitialConnectPollInterval = TimeSpan.FromMilliseconds(1),
                MaxConnectPollInterval = TimeSpan.FromMilliseconds(5),
                SpawnLockTimeout = TimeSpan.FromSeconds(1),
            });

        var spawnOptions = new Foundry.Core.Sdk.Dtos.DaemonSpawnOptions(
            Port: 6000,
            IdleTimeout: TimeSpan.FromMinutes(15));

        await gateway.ConnectAsync(spawnOptions, CancellationToken.None);

        var args = Assert.Single(launcher.SpawnArguments);
        Assert.Equal(new[] { "--port", "6000", "--idle-timeout", "15" }, args);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConnectAsync_NoSpawnOptions_LaunchesWithEmptyArgs()
    {
        var connectsBeforeSuccess = 0;
        var existing = new FakeIpcClient();
        var connector = new ScriptedConnector(_ =>
        {
            connectsBeforeSuccess++;
            return connectsBeforeSuccess >= 3 ? existing : null;
        });
        var spawnLock = new RecordingLock();
        var launcher = new RecordingLauncher();

        var gateway = NewGateway(connector, spawnLock, launcher,
            options: new DaemonGatewayOptions
            {
                IpcConnectTimeout = TimeSpan.FromSeconds(2),
                InitialConnectPollInterval = TimeSpan.FromMilliseconds(1),
                MaxConnectPollInterval = TimeSpan.FromMilliseconds(5),
                SpawnLockTimeout = TimeSpan.FromSeconds(1),
            });

        await gateway.ConnectAsync(CancellationToken.None);

        Assert.Equal(Array.Empty<string>(), Assert.Single(launcher.SpawnArguments));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConnectAsync_DaemonAlreadyRunning_IgnoresSpawnOptions()
    {
        var existing = new FakeIpcClient();
        var connector = new ScriptedConnector(_ => existing);
        var spawnLock = new RecordingLock();
        var launcher = new RecordingLauncher();

        var gateway = NewGateway(connector, spawnLock, launcher);

        var spawnOptions = new Foundry.Core.Sdk.Dtos.DaemonSpawnOptions(Port: 9000);
        var client = await gateway.ConnectAsync(spawnOptions, CancellationToken.None);

        Assert.Same(existing, client);
        Assert.Empty(launcher.SpawnArguments);
    }

    private static DaemonGateway NewGateway(
        ScriptedConnector connector,
        RecordingLock spawnLock,
        RecordingLauncher launcher,
        DaemonGatewayOptions? options = null)
    {
        var addr = new ScriptedAddressProvider(Address);
        var processLauncher = new DaemonProcessLauncher(launcher, () => Path.Combine(AppContext.BaseDirectory, "foundry"));
        return new DaemonGateway(addr, connector, spawnLock, processLauncher, options);
    }

    private sealed class ScriptedAddressProvider : IDaemonAddressProvider
    {
        private readonly DaemonAddress _addr;
        public ScriptedAddressProvider(DaemonAddress addr) => _addr = addr;
        public DaemonAddress GetAddress() => _addr;
    }

    private sealed class ScriptedConnector : IIpcClientConnector
    {
        private readonly Func<DaemonAddress, IIpcClient?> _next;
        public int CallCount { get; private set; }
        public List<int> ExplicitProtocolVersions { get; } = new();
        public ScriptedConnector(Func<DaemonAddress, IIpcClient?> next) => _next = next;
        public Task<IIpcClient?> TryConnectAsync(DaemonAddress address, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(_next(address));
        }
        public Task<IIpcClient?> TryConnectAsync(DaemonAddress address, int protocolVersion, CancellationToken cancellationToken)
        {
            ExplicitProtocolVersions.Add(protocolVersion);
            return TryConnectAsync(address, cancellationToken);
        }
    }

    private sealed class RecordingLock : IDaemonSpawnLock
    {
        private readonly bool _returnNull;
        public int AcquireCount { get; private set; }
        public int ReleaseCount { get; private set; }
        public RecordingLock(bool returnNull = false) => _returnNull = returnNull;
        public Task<IDisposable?> TryAcquireAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            AcquireCount++;
            if (_returnNull) return Task.FromResult<IDisposable?>(null);
            return Task.FromResult<IDisposable?>(new Releaser(() => ReleaseCount++));
        }
        private sealed class Releaser : IDisposable
        {
            private readonly Action _onDispose;
            public Releaser(Action onDispose) => _onDispose = onDispose;
            public void Dispose() => _onDispose();
        }
    }

    private sealed class RecordingLauncher : IProcessLauncher
    {
        private readonly Exception? _throw;
        public List<string> SpawnCalls { get; } = new();
        public List<IReadOnlyList<string>> SpawnArguments { get; } = new();
        public RecordingLauncher(Exception? throwOnSpawn = null) => _throw = throwOnSpawn;
        public int Launch(string executablePath, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            SpawnCalls.Add(executablePath);
            SpawnArguments.Add(arguments);
            if (_throw is not null) throw _throw;
            return 4242;
        }
    }
}
