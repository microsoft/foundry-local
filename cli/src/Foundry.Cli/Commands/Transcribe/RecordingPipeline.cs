// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Threading.Channels;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Transcribe;

/// <summary>
/// One record → stop cycle. Pumps PCM chunks from a caller-supplied
/// <see cref="IAsyncEnumerable{T}"/> source (typically
/// <see cref="MicCaptureBroker.BeginRecording"/>) into the supplied
/// <see cref="IAudioLiveSession"/>, drains
/// <see cref="IAudioLiveSession.ReadEventsAsync"/> into the renderer, and
/// exits cleanly when either stop is signalled (drain to final transcript)
/// or cancel is signalled (abort with no final).
/// </summary>
/// <remarks>
/// <para>
/// Decoupling the pipeline from <c>IMicrophoneCapture</c> directly lets
/// the caller insert a persistent-mic + pre-roll buffer (see
/// <see cref="MicCaptureBroker"/>) without changing this class.
/// </para>
/// <para>
/// The chunk source and the per-chunk IPC <see cref="IAudioLiveSession.AppendAsync"/>
/// run on independent tasks joined by a bounded
/// <see cref="Channel{T}"/> with <see cref="BoundedChannelFullMode.DropOldest"/>.
/// This mirrors the SDK's own live-audio sample and is essential for
/// streaming models such as <c>nemotron-speech-streaming-en-0.6b</c>:
/// awaiting a per-chunk daemon round-trip serially behind the 100 ms mic
/// callback throttles append throughput below the SDK's expected feed
/// rate, which silently starves the live transcription stream of audio
/// and therefore of events.
/// </para>
/// </remarks>
internal static class RecordingPipeline
{
    /// <summary>
    /// Mirrors the bounded-channel size used by the SDK's live-audio
    /// transcription sample. Large enough to absorb a few hundred ms of
    /// IPC stalls; small enough that the DropOldest policy keeps the
    /// transcription anchored to recent audio if the daemon hangs.
    /// </summary>
    internal const int AppendQueueCapacity = 50;

    /// <summary>
    /// Runs the pipeline. <paramref name="stopToken"/> tells the mic to
    /// stop producing chunks (and lets the session drain remaining audio
    /// into a final transcript). <paramref name="abortToken"/> short-circuits
    /// the entire pipeline — events in flight are discarded.
    /// </summary>
    public static async Task RunLiveAsync(
        IAudioLiveSession liveSession,
        IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
        ITranscribeRenderer renderer,
        CancellationToken stopToken,
        CancellationToken abortToken)
    {
        ArgumentNullException.ThrowIfNull(liveSession);
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(renderer);

        // No "● Recording" indicator in live mode — the streaming
        // dim-grey transcript text itself IS the recording indicator.
        // The first event lands the moment the SDK has audio, which gives
        // the user faster, more honest feedback than a canned
        // "recording…" placeholder. The indicator stays in RunFileAsync
        // (file-mode capture has a long silent transcribe phase that
        // genuinely needs one).

        // Event pump runs concurrently with the mic loop. Errors from
        // either side surface to the caller via task awaits. Each event's
        // SDK-reported IsFinal flag is forwarded as-is so the renderer
        // can apply the right state transition: interim events REPLACE
        // the current interim slot, final events APPEND to committed
        // (with cumulative-prefix detection inside the renderer to keep
        // nemotron-style cumulative finals coherent and non-duplicating).
        var pumpEvents = Task.Run(async () =>
        {
            await foreach (var evt in liveSession.ReadEventsAsync(abortToken).ConfigureAwait(false))
            {
                renderer.RenderTranscriptEvent(evt);
            }
        }, abortToken);

        // Bounded queue between the mic (producer) and IPC append
        // (consumer). DropOldest matches the SDK sample and prevents the
        // mic enumerator from blocking on a slow IPC round-trip.
        var queue = Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(AppendQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
            });

        var appendTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var chunk in queue.Reader.ReadAllAsync(abortToken).ConfigureAwait(false))
                {
                    await liveSession.AppendAsync(chunk, abortToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (abortToken.IsCancellationRequested)
            {
                // Aborted — drop remaining queued chunks.
            }
        }, abortToken);

        try
        {
            await foreach (var pcm in chunks
                .WithCancellation(stopToken)
                .ConfigureAwait(false))
            {
                abortToken.ThrowIfCancellationRequested();
                // Producer never blocks: TryWrite + DropOldest keeps the
                // mic loop running at device cadence even if the IPC
                // append is briefly slow.
                queue.Writer.TryWrite(pcm);
            }

            // Chunk source completed (broker EndRecording, mic EOF, or
            // the consumer's recordingToken fired). Close the queue so
            // the append consumer drains; then flush the SDK session and
            // let the event pump emit final segments.
            queue.Writer.TryComplete();
            try
            {
                await appendTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (abortToken.IsCancellationRequested)
            {
            }

            if (!abortToken.IsCancellationRequested)
            {
                await liveSession.StopAsync(abortToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (abortToken.IsCancellationRequested)
        {
            // Aborted — drop remaining events.
            queue.Writer.TryComplete();
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            // Mic source was cancelled to signal stop; still flush the
            // session so the user sees the final transcript.
            queue.Writer.TryComplete();
            try
            {
                await appendTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            try
            {
                await liveSession.StopAsync(abortToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }

        // Wait for the event pump to drain. Swallow OCE (expected on
        // abort); rethrow anything else.
        try
        {
            await pumpEvents.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (abortToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// File-mode capture for speech models that don't support live PCM
    /// streaming (e.g. whisper). Captures mic audio into an in-memory
    /// buffer until <paramref name="stopToken"/> fires, writes it to a
    /// WAV temp file, then runs
    /// <see cref="IAudioService.TranscribeFileAsync"/> to get the
    /// aggregated transcript. The temp file is best-effort deleted in
    /// a finally. Status is surfaced through the renderer's in-place
    /// transcript slot: first the coral-peach "Recording" indicator,
    /// then the sage-green "Transcribing" indicator, then the final
    /// text emitted as a single final-flagged
    /// <see cref="ITranscribeRenderer.RenderTranscriptEvent"/> which the
    /// caller's subsequent <see cref="ITranscribeRenderer.OnRecordingStopped"/>
    /// promotes to default colour.
    /// </summary>
    public static async Task RunFileAsync(
        IAudioService audioService,
        string aliasOrId,
        string? language,
        IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
        ITranscribeRenderer renderer,
        CancellationToken stopToken,
        CancellationToken abortToken)
    {
        ArgumentNullException.ThrowIfNull(audioService);
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(renderer);

        // File-mode capture has two animated phases: capture (the user
        // is speaking) and transcribe (the SDK is processing). The
        // animator paints into the same in-place slot the transcript
        // would occupy, so the transition Recording → Transcribing →
        // final-text feels visually continuous.
        renderer.StartIndicator(TranscribeIndicator.Recording);

        var format = Foundry.Core.Platform.Audio.MicrophoneCaptureFormat.Pcm16kHz16BitMono;
        // `using` so the buffer's backing array is released promptly on
        // any exit path. Long holds (multi-minute recordings) can grow
        // this past several MB.
        using var pcmBuffer = new MemoryStream();
        try
        {
            try
            {
                await foreach (var chunk in chunks
                    .WithCancellation(stopToken)
                    .ConfigureAwait(false))
                {
                    abortToken.ThrowIfCancellationRequested();
                    pcmBuffer.Write(chunk.Span);
                }
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested && !abortToken.IsCancellationRequested)
            {
                // Chunk source was cancelled to signal stop — proceed to
                // transcription with whatever we captured.
            }

            if (abortToken.IsCancellationRequested)
            {
                renderer.StopIndicator();
                return;
            }

            renderer.StartIndicator(TranscribeIndicator.Transcribing);

            if (pcmBuffer.Length > int.MaxValue)
            {
                throw new FoundryException(
                    ErrorCode.InvalidArgument,
                    "Recording is too large to transcribe in file mode.",
                    hint: "Try a shorter recording or use a streaming transcription model.");
            }

            var tempPath = Path.Combine(
                Path.GetTempPath(),
                $"foundry-transcribe-{Guid.NewGuid():N}.wav");

            try
            {
                await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                {
                    await WavWriter.WriteAsync(
                        fs,
                        pcmBuffer.GetBuffer().AsMemory(0, (int)pcmBuffer.Length),
                        format.SampleRate,
                        format.Channels,
                        format.BitsPerSample,
                        abortToken).ConfigureAwait(false);
                }

                var finalText = await audioService.TranscribeFileAsync(
                    aliasOrId, tempPath, language, abortToken).ConfigureAwait(false);

                if (!abortToken.IsCancellationRequested)
                {
                    // RenderTranscriptEvent stops the animator implicitly
                    // (StopAnimatorLocked is the first thing it does).
                    // TranscribeFileAsync aggregates every chunk the SDK
                    // emits (delta + final), so the result is the
                    // complete transcript regardless of whether the
                    // model marks segments as IsFinal.
                    renderer.RenderTranscriptEvent(finalText.Text ?? string.Empty, isFinal: true);
                }
            }
            finally
            {
                try { File.Delete(tempPath); } catch { /* best-effort */ }
            }
        }
        catch (OperationCanceledException) when (abortToken.IsCancellationRequested)
        {
            // Aborted — nothing to render.
        }
        finally
        {
            // Defensive: if we exited before painting a final transcript,
            // make sure the animator is torn down.
            renderer.StopIndicator();
        }
    }
}
