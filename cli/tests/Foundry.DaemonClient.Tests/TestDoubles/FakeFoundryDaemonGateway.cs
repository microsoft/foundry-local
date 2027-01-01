// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Tests.TestDoubles;

namespace Foundry.DaemonClient.Tests.Sdk;

/// <summary>
/// Test double for <see cref="IFoundryDaemonGateway"/>. Returns the supplied
/// <see cref="FakeIpcClient"/> from <see cref="ConnectAsync(CancellationToken)"/> /
/// <see cref="TryConnectAsync"/> and records EnsureReadyAsync calls so
/// service-level tests can assert which ops skip the readiness gate.
/// <see cref="DaemonAvailable"/> toggles the no-spawn path so tests can
/// model "no daemon listening".
/// </summary>
internal sealed class FakeFoundryDaemonGateway : IFoundryDaemonGateway
{
    private readonly FakeIpcClient _client;
    public int ConnectCount { get; private set; }
    public int TryConnectCount { get; private set; }
    public int EnsureReadyCount { get; private set; }
    public List<DaemonSpawnOptions?> ConnectSpawnOptions { get; } = new();
    public List<int> CompatibilityConnectVersions { get; } = new();
    public Queue<bool> DaemonAvailabilitySequence { get; } = new();
    public Queue<FakeIpcClient> TryConnectClients { get; } = new();

    public Exception? TryConnectException { get; set; }

    /// <summary>If set, <see cref="EnsureReadyAsync"/> throws this instead of completing.</summary>
    public Exception? EnsureReadyException { get; set; }

    /// <summary>
    /// Controls what <see cref="TryConnectAsync"/> returns. Set to
    /// <see langword="false"/> to model "no daemon listening" — the only
    /// path an in-DaemonGateway test could otherwise reach via real I/O.
    /// </summary>
    public bool DaemonAvailable { get; set; } = true;

    public FakeFoundryDaemonGateway(FakeIpcClient client) => _client = client;

    public Task<IIpcClient> ConnectAsync(CancellationToken cancellationToken)
        => ConnectAsync(spawnOptions: null, cancellationToken);

    public Task<IIpcClient> ConnectAsync(DaemonSpawnOptions? spawnOptions, CancellationToken cancellationToken)
    {
        ConnectCount++;
        ConnectSpawnOptions.Add(spawnOptions);
        return Task.FromResult<IIpcClient>(_client);
    }

    public Task<IIpcClient?> TryConnectAsync(CancellationToken cancellationToken)
    {
        TryConnectCount++;
        if (TryConnectException is not null)
        {
            return Task.FromException<IIpcClient?>(TryConnectException);
        }
        var available = DaemonAvailabilitySequence.Count > 0
            ? DaemonAvailabilitySequence.Dequeue()
            : DaemonAvailable;
        return Task.FromResult<IIpcClient?>(available
            ? (TryConnectClients.TryDequeue(out var client) ? client : _client)
            : null);
    }

    public Task TryShutdownIncompatibleDaemonAsync(int protocolVersion, CancellationToken cancellationToken)
    {
        CompatibilityConnectVersions.Add(protocolVersion);
        return Task.CompletedTask;
    }

    public Task EnsureReadyAsync(
        IIpcClient client,
        IProgress<DaemonStartupEvent>? startupEventSink,
        CancellationToken cancellationToken)
    {
        EnsureReadyCount++;
        if (EnsureReadyException is not null)
        {
            return Task.FromException(EnsureReadyException);
        }
        return Task.CompletedTask;
    }
}
