// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Sdk;

/// <summary>
/// Audio transcription service. Wraps the SDK's <c>AudioSession</c> behind
/// our DTO surface for both file transcription and live PCM streaming.
/// </summary>
/// <remarks>
/// File transcription methods load (and download, if necessary) the named
/// model on demand; the underlying SDK session lifetime is internal to each
/// call. Live sessions are explicit, multi-step objects: the caller opens a
/// session, pushes PCM chunks via <see cref="IAudioLiveSession.AppendAsync"/>,
/// reads transcription updates from
/// <see cref="IAudioLiveSession.ReadEventsAsync"/>, then calls
/// <see cref="IAudioLiveSession.StopAsync"/> and disposes.
/// </remarks>
public interface IAudioService
{
    /// <summary>
    /// Transcribes <paramref name="filePath"/> in one shot using
    /// <paramref name="aliasOrId"/>. The model is loaded on demand.
    /// </summary>
    /// <param name="aliasOrId">Model alias (e.g. <c>"whisper"</c>) or full id.</param>
    /// <param name="filePath">Absolute path to the audio file to transcribe.</param>
    /// <param name="language">
    /// Optional ISO-639 language hint (e.g. <c>"en"</c>); <see langword="null"/>
    /// lets the model auto-detect.
    /// </param>
    Task<TranscriptionResult> TranscribeFileAsync(
        string aliasOrId,
        string filePath,
        string? language = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams transcription events for <paramref name="filePath"/> as the
    /// underlying model emits them. Pre-aggregate events preserve SDK order:
    /// non-final events are provisional current-segment updates, while final
    /// non-aggregate events close individual segments. A successful stream
    /// ends with the authoritative full transcript when the SDK provides one;
    /// that event has <see cref="TranscriptionEvent.IsAggregate"/> set.
    /// Callers must not infer event provenance from text prefixes.
    /// </summary>
    IAsyncEnumerable<TranscriptionEvent> StreamFileAsync(
        string aliasOrId,
        string filePath,
        string? language = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a live PCM transcription session against
    /// <paramref name="aliasOrId"/>. The session is configured for 16 kHz,
    /// 16-bit, mono PCM input. Dispose the returned session to release the
    /// underlying SDK client.
    /// </summary>
    Task<IAudioLiveSession> OpenLiveSessionAsync(
        string aliasOrId,
        string? language = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns whether the named model supports a live (streaming) PCM
    /// transcription session. File-only speech models such as
    /// <c>whisper</c> return <see langword="false"/>; live-streaming
    /// models such as <c>nemotron-speech-streaming-en-0.6b</c> return
    /// <see langword="true"/>. The CLI uses this to choose between the
    /// live pipeline and the file-mode capture-then-transcribe path.
    /// </summary>
    Task<bool> IsLiveSupportedAsync(
        string aliasOrId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// One live audio transcription session. Owns an SDK <c>AudioSession</c>;
/// dispose to release it.
/// </summary>
public interface IAudioLiveSession : IAsyncDisposable
{
    /// <summary>
    /// Pushes a PCM audio chunk into the session. Call repeatedly with
    /// small (~100 ms) buffers; the SDK applies its own back-pressure.
    /// </summary>
    ValueTask AppendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken = default);

    /// <summary>
    /// Flushes any pending audio and signals the SDK to finalize the
    /// transcription. The events stream completes shortly after.
    /// </summary>
    Task StopAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Yields transcription events as the SDK produces them. The sequence
    /// completes after <see cref="StopAsync"/> drains the final events.
    /// May be enumerated only once.
    /// </summary>
    IAsyncEnumerable<TranscriptionEvent> ReadEventsAsync(CancellationToken cancellationToken = default);
}
