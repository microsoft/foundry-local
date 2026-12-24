// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Config;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Progress;

namespace Foundry.DaemonClient.Sdk;

/// <summary>
/// Shared spawn-aware-connect helper for SDK-backed IPC services. Performs
/// the canonical try-connect → spawn (with banner) → EnsureReady → fetch
/// web URLs (and emit "Server ready") sequence so each service doesn't
/// hand-roll it. The returned client is owned by the caller; failures
/// during EnsureReady or the post-spawn web-urls ping dispose it and
/// rethrow so callers never leak a half-initialized connection.
/// </summary>
internal static class DaemonReadyConnector
{
    internal static DaemonSpawnOptions? BuildSpawnOptions(IConfigResolver? config) =>
        config is null
            ? null
            : new DaemonSpawnOptions(
                Port: config.ResolveServerPortOverride(),
                IdleTimeout: config.ResolveIdleTimeout(),
                CacheDirectory: config.ResolveCacheDirectory(),
                LogLevel: config.ResolveLogLevel());

    public static async Task<IIpcClient> AttachAsync(
        IFoundryDaemonGateway gateway,
        IDaemonStartupProgressReporter startupProgress,
        DaemonSpawnOptions? spawnOptions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(startupProgress);

        var spawned = false;
        var client = await gateway.TryConnectAsync(cancellationToken).ConfigureAwait(false);
        if (client is null)
        {
            startupProgress.OnSpawnStarted();
            client = await gateway.ConnectAsync(spawnOptions, cancellationToken).ConfigureAwait(false);
            spawned = true;
        }
        try
        {
            await startupProgress.TrackAsync(
                sink => gateway.EnsureReadyAsync(client, sink, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            if (spawned)
            {
                var urls = await client.RequestAsync(
                    IpcOps.DaemonWebUrls,
                    new EmptyArgs(),
                    IpcDtosJsonContext.Default.EmptyArgs,
                    IpcDtosJsonContext.Default.DaemonWebUrlsResponse,
                    cancellationToken).ConfigureAwait(false);
                startupProgress.OnSpawnReady(urls.WebUrls);
            }
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
