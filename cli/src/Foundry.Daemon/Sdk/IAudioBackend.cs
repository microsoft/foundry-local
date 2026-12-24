// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;

namespace Foundry.Daemon.Sdk;

/// <summary>
/// Internal seam between <see cref="AudioService"/> and the SDK. Production
/// composition uses <see cref="SdkAudioBackend"/>; tests substitute a
/// hand-rolled fake to exercise session lifecycle without touching the SDK.
/// </summary>
internal interface IAudioBackend
{
    Task<TranscriptionResult> TranscribeFileAsync(
        string aliasOrId,
        string filePath,
        string? language,
        CancellationToken cancellationToken);

    IAsyncEnumerable<TranscriptionEvent> StreamFileAsync(
        string aliasOrId,
        string filePath,
        string? language,
        CancellationToken cancellationToken);

    Task<IAudioLiveBackendSession> OpenLiveSessionAsync(
        string aliasOrId,
        string? language,
        CancellationToken cancellationToken);

    /// <summary>
    /// Probes whether the named model supports a live PCM streaming
    /// session. See <see cref="Foundry.Core.Sdk.IAudioService.IsLiveSupportedAsync"/>.
    /// </summary>
    Task<bool> IsLiveSupportedAsync(string aliasOrId, CancellationToken cancellationToken);
}

/// <summary>SDK-facing live session abstraction owned by the daemon.</summary>
internal interface IAudioLiveBackendSession : IAsyncDisposable
{
    /// <summary>True only after native work is drained and all native resources are released.</summary>
    bool NativeResourcesReleased => false;

    ValueTask AppendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
    IAsyncEnumerable<TranscriptionEvent> ReadEventsAsync(CancellationToken cancellationToken);
}
