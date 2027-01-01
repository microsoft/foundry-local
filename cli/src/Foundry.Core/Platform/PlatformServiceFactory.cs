// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;

namespace Foundry.Core.Platform;

/// <summary>
/// Selects the concrete <see cref="IPlatformService"/> implementation for the host OS.
/// Used at composition time so DI registration is explicit and AOT-safe — there is no
/// runtime conditional resolution in the container itself.
/// </summary>
public static class PlatformServiceFactory
{
    /// <summary>
    /// Creates the <see cref="IPlatformService"/> for the currently-running OS.
    /// </summary>
    public static IPlatformService Create()
    {
        return CreateFor(GetCurrentPlatform());
    }

    /// <summary>
    /// Pure selection logic — exposed for tests so each branch can be exercised on a
    /// single host without spoofing <see cref="RuntimeInformation"/>.
    /// </summary>
    public static IPlatformService CreateFor(PlatformKind platform) => platform switch
    {
        PlatformKind.Windows => new WindowsPlatformService(),
        PlatformKind.MacOS => new MacPlatformService(),
        PlatformKind.Linux => new LinuxPlatformService(),
        _ => throw new PlatformNotSupportedException(
            $"No IPlatformService implementation registered for platform '{platform}'."),
    };

    /// <summary>
    /// Detects the current host using <see cref="RuntimeInformation.IsOSPlatform"/>.
    /// </summary>
    public static PlatformKind GetCurrentPlatform()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return PlatformKind.Windows;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return PlatformKind.MacOS;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return PlatformKind.Linux;
        }

        throw new PlatformNotSupportedException(
            $"Unsupported OS: {RuntimeInformation.OSDescription}");
    }
}

/// <summary>Discrete OS identifiers supported by the CLI.</summary>
public enum PlatformKind
{
    Windows,
    MacOS,
    Linux,
}
