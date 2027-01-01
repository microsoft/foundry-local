// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Platform.Audio;

/// <summary>
/// Selects the concrete <see cref="IMicrophoneCapture"/> implementation for the
/// host OS. Mirrors <see cref="NoiseSuppressorFactory"/>: composition-time
/// selection so the DI container only ever sees a single concrete type per
/// process and the AOT trimmer can fully resolve the graph.
/// </summary>
public static class MicrophoneCaptureFactory
{
    /// <summary>Creates the <see cref="IMicrophoneCapture"/> for the currently-running OS.</summary>
    public static IMicrophoneCapture Create() => CreateFor(PlatformServiceFactory.GetCurrentPlatform());

    /// <summary>Pure selection logic — exposed so each branch is testable on any host.</summary>
    public static IMicrophoneCapture CreateFor(PlatformKind platform) => platform switch
    {
        PlatformKind.Windows => new WinMMMicrophoneCapture(),
        PlatformKind.MacOS => new CoreAudioMacMicrophoneCapture(),
        PlatformKind.Linux => new UnsupportedMicrophoneCapture("Linux"),
        _ => throw new PlatformNotSupportedException(
            $"No IMicrophoneCapture implementation registered for platform '{platform}'."),
    };
}
