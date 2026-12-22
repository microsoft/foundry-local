// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Daemon.Sdk;

/// <summary>
/// Default <see cref="IEpRegistrar"/> that delegates to the shared
/// <c>FoundryLocalManager</c>. EP work is the SDK's responsibility on every
/// platform — on non-Windows hosts the SDK naturally returns an empty pending
/// set rather than the daemon short-circuiting based on OS.
/// </summary>
internal sealed class FoundryEpRegistrar : IEpRegistrar
{
    private readonly IFoundryManagerFactory _managerFactory;

    public FoundryEpRegistrar(IFoundryManagerFactory managerFactory)
    {
        ArgumentNullException.ThrowIfNull(managerFactory);
        _managerFactory = managerFactory;
    }

    public async Task<IReadOnlyList<EpDescriptor>> DiscoverEpsAsync(CancellationToken cancellationToken = default)
    {
        var manager = await _managerFactory.GetAsync(cancellationToken).ConfigureAwait(false);
        var infos = manager.DiscoverEps();
        if (infos is null || infos.Length == 0)
        {
            return Array.Empty<EpDescriptor>();
        }

        var result = new EpDescriptor[infos.Length];
        for (var i = 0; i < infos.Length; i++)
        {
            result[i] = new EpDescriptor(infos[i].Name, infos[i].IsRegistered);
        }
        return result;
    }

    public async Task<EpRegistrationResult> DownloadAndRegisterEpsAsync(
        CancellationToken cancellationToken = default)
    {
        var manager = await _managerFactory.GetAsync(cancellationToken).ConfigureAwait(false);
        var result = await manager.DownloadAndRegisterEpsAsync(cancellationToken).ConfigureAwait(false);
        return MapResult(result);
    }

    public async Task<EpRegistrationResult> DownloadAndRegisterEpsAsync(
        IReadOnlyList<string> names,
        Action<string, double> progressCallback,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(progressCallback);
        var manager = await _managerFactory.GetAsync(cancellationToken).ConfigureAwait(false);
        var result = await manager.DownloadAndRegisterEpsAsync(
            names,
            (epName, percent) => progressCallback(epName, percent),
            cancellationToken).ConfigureAwait(false);
        return MapResult(result);
    }

    private static EpRegistrationResult MapResult(Microsoft.AI.Foundry.Local.EpDownloadResult result) =>
        new(
            result.Success,
            result.Status,
            result.RegisteredEps ?? [],
            result.FailedEps ?? []);
}
