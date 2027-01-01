// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Daemon.Sdk;

/// <summary>
/// Internal seam over the Foundry Local SDK's execution-provider (EP)
/// discovery and registration surface. Exists so <see cref="SdkBootstrap"/>
/// can be unit-tested without instantiating the real
/// <c>FoundryLocalManager</c> (whose EP methods are non-virtual and therefore
/// not mockable through NSubstitute).
/// </summary>
internal interface IEpRegistrar
{
    /// <summary>
    /// Returns the set of EPs the SDK knows about. On platforms with no
    /// installable EPs this naturally returns an empty (or fully-registered)
    /// list — the SDK owns the platform decision, not the daemon.
    /// </summary>
    Task<IReadOnlyList<EpDescriptor>> DiscoverEpsAsync(CancellationToken cancellationToken = default);

    /// <summary>Wraps the parameterless <c>DownloadAndRegisterEpsAsync</c> overload.</summary>
    Task<EpRegistrationResult> DownloadAndRegisterEpsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Wraps the targeted <c>DownloadAndRegisterEpsAsync(names, progress, ct)</c>
    /// overload.
    /// </summary>
    Task<EpRegistrationResult> DownloadAndRegisterEpsAsync(
        IReadOnlyList<string> names,
        Action<string, double> progressCallback,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Daemon-internal DTO mirroring <c>Microsoft.AI.Foundry.Local.EpInfo</c> so
/// the SDK type doesn't leak through <see cref="IEpRegistrar"/>.
/// </summary>
internal readonly record struct EpDescriptor(string Name, bool IsRegistered);

/// <summary>
/// Daemon-internal copy of the SDK's EP registration result.
/// </summary>
internal sealed record EpRegistrationResult(
    bool Success,
    string? Status,
    IReadOnlyList<string> RegisteredEps,
    IReadOnlyList<string> FailedEps);
