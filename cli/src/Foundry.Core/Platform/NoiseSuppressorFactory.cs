// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Platform.Noise;

namespace Foundry.Core.Platform;

/// <summary>
/// Selects the concrete <see cref="INoiseSuppressor"/> implementation for the host OS,
/// using the same composition-time, AOT-friendly pattern as
/// <see cref="PlatformServiceFactory"/>.
/// </summary>
public static class NoiseSuppressorFactory
{
    /// <summary>Creates the <see cref="INoiseSuppressor"/> for the currently-running OS.</summary>
    public static INoiseSuppressor Create() => CreateFor(PlatformServiceFactory.GetCurrentPlatform());

    /// <summary>
    /// Pure selection logic — exposed so each branch can be exercised on
    /// any host. Selection itself (matching a <see cref="PlatformKind"/>
    /// to an implementation) and the platform-mismatch guard (throwing
    /// <see cref="PlatformNotSupportedException"/> when asked for the
    /// Windows implementation on a non-Windows host) are both
    /// host-agnostic and verifiable from any test runner. Only the
    /// returned <see cref="WindowsNoiseSuppressor"/> instance itself
    /// requires Windows to operate.
    /// </summary>
    public static INoiseSuppressor CreateFor(PlatformKind platform) => platform switch
    {
        PlatformKind.Windows when OperatingSystem.IsWindows() => new WindowsNoiseSuppressor(),
        PlatformKind.Windows => throw new PlatformNotSupportedException(
            "WindowsNoiseSuppressor can only be instantiated on Windows."),
        PlatformKind.MacOS => new UnixNoiseSuppressor(),
        PlatformKind.Linux => new UnixNoiseSuppressor(),
        _ => throw new PlatformNotSupportedException(
            $"No INoiseSuppressor implementation registered for platform '{platform}'."),
    };
}
