// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Progress;

namespace Foundry.DaemonClient.Sdk;

/// <summary>
/// CLI-side <see cref="IAudioService"/>. Routes file transcription through
/// the streaming <c>audio.transcribe-file</c> op and live transcription
/// through the multi-op session protocol
/// (<c>audio.live.open</c>/<c>append</c>/<c>events</c>/<c>stop</c>).
/// </summary>
/// <remarks>
/// Each live session owns two daemon connections — one for the long-lived
/// <c>audio.live.events</c> subscription, and one short-lived control
/// connection re-established for every append/stop request. Splitting the
/// two streams keeps backpressure on append decoupled from event delivery
/// and matches the daemon dispatcher's "one in-flight request per
/// connection" contract.
/// </remarks>
internal sealed class IpcAudioService : IAudioService
{
    private readonly IFoundryDaemonGateway _gateway;
    private readonly IDaemonStartupProgressReporter _startupProgress;

    public IpcAudioService(
        IFoundryDaemonGateway gateway,
        IDaemonStartupProgressReporter? startupProgress = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _gateway = gateway;
        _startupProgress = startupProgress ?? new NullDaemonStartupProgressReporter();
    }

    public async Task<TranscriptionResult> TranscribeFileAsync(
        string aliasOrId,
        string filePath,
        string? language = null,
        CancellationToken cancellationToken = default)
    {
        var aggregate = new TranscriptionEventAccumulator();
        string? lang = language;
        double? duration = null;

        await foreach (var evt in StreamFileAsync(aliasOrId, filePath, language, cancellationToken).ConfigureAwait(false))
        {
            aggregate.Add(evt);
            if (!string.IsNullOrEmpty(evt.Language))
            {
                lang = evt.Language;
            }
            if (evt.DurationSeconds is double d && d > 0)
            {
                duration = d;
            }
        }

        if (aggregate.HasUnfinishedSegments)
        {
            throw new FoundryException(
                ErrorCode.InternalError,
                "The audio transcription ended with unfinished segments.",
                "Run 'foundry report' to capture diagnostics for a bug report.");
        }

        return new TranscriptionResult
        {
            Text = aggregate.Text,
            Language = lang,
            DurationSeconds = duration,
        };
    }

    public async IAsyncEnumerable<TranscriptionEvent> StreamFileAsync(
        string aliasOrId,
        string filePath,
        string? language = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var client = await ConnectReadyAsync(cancellationToken).ConfigureAwait(false);
        await using (client.ConfigureAwait(false))
        {
            var stream = client.RequestStreamAsync(
                IpcOps.AudioTranscribeFile,
                new AudioTranscribeFileArgs(aliasOrId, filePath, language),
                IpcDtosJsonContext.Default.AudioTranscribeFileArgs,
                cancellationToken);

            await foreach (var frame in stream.ConfigureAwait(false))
            {
                switch (frame)
                {
                    case IpcStreamEvent evt:
                        var transcript = JsonSerializer.Deserialize(
                            evt.Payload,
                            IpcDtosJsonContext.Default.TranscriptionEvent);
                        if (transcript is not null)
                        {
                            yield return transcript;
                        }
                        break;
                    case IpcResponse:
                        yield break;
                    case IpcError err:
                        throw IpcErrorMapping.ToException(err);
                }
            }
        }
    }

    public async Task<IAudioLiveSession> OpenLiveSessionAsync(
        string aliasOrId,
        string? language = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);

        var controlClient = await ConnectReadyAsync(cancellationToken).ConfigureAwait(false);
        AudioLiveOpenResponse openResp;
        try
        {
            openResp = await controlClient.RequestAsync(
                IpcOps.AudioLiveOpen,
                new AudioLiveOpenArgs(aliasOrId, language),
                IpcDtosJsonContext.Default.AudioLiveOpenArgs,
                IpcDtosJsonContext.Default.AudioLiveOpenResponse,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await controlClient.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        IIpcClient eventsClient;
        try
        {
            // The events subscription needs its own connection because the
            // control connection serializes one request at a time.
            eventsClient = await _gateway.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The daemon already opened a live session; tell it to release
            // the SDK resources before we drop the control connection so
            // we don't leak server-side state for the rest of the daemon's
            // lifetime.
            await BestEffortStopAsync(controlClient, openResp.SessionId).ConfigureAwait(false);
            await controlClient.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return new IpcLiveSession(controlClient, eventsClient, openResp.SessionId);
    }

    private static async Task BestEffortStopAsync(IIpcClient client, string sessionId)
    {
        try
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.RequestAsync(
                IpcOps.AudioLiveStop,
                new AudioLiveStopArgs(sessionId),
                IpcDtosJsonContext.Default.AudioLiveStopArgs,
                IpcDtosJsonContext.Default.EmptyArgs,
                stopCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Daemon may already be gone; best-effort is enough.
        }
    }

    public async Task<bool> IsLiveSupportedAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        var client = await ConnectReadyAsync(cancellationToken).ConfigureAwait(false);
        await using (client.ConfigureAwait(false))
        {
            var resp = await client.RequestAsync(
                IpcOps.AudioLiveSupported,
                new AudioLiveSupportedArgs(aliasOrId),
                IpcDtosJsonContext.Default.AudioLiveSupportedArgs,
                IpcDtosJsonContext.Default.AudioLiveSupportedResponse,
                cancellationToken).ConfigureAwait(false);
            return resp.IsSupported;
        }
    }

    private Task<IIpcClient> ConnectReadyAsync(CancellationToken ct)
        => DaemonReadyConnector.AttachAsync(_gateway, _startupProgress, spawnOptions: null, ct);

    private sealed class IpcLiveSession : IAudioLiveSession
    {
        private readonly IIpcClient _controlClient;
        private readonly IIpcClient _eventsClient;
        private readonly string _sessionId;
        private int _disposed;
        private int _stopped;

        public IpcLiveSession(IIpcClient controlClient, IIpcClient eventsClient, string sessionId)
        {
            _controlClient = controlClient;
            _eventsClient = eventsClient;
            _sessionId = sessionId;
        }

        public async ValueTask AppendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken = default)
        {
            await _controlClient.RequestAsync(
                IpcOps.AudioLiveAppend,
                new AudioLiveAppendArgs(_sessionId, pcm.ToArray()),
                IpcDtosJsonContext.Default.AudioLiveAppendArgs,
                IpcDtosJsonContext.Default.EmptyArgs,
                cancellationToken).ConfigureAwait(false);
        }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            // Already-stopped fast path: another caller succeeded.
            if (Volatile.Read(ref _stopped) == 1)
            {
                return;
            }
            await _controlClient.RequestAsync(
                IpcOps.AudioLiveStop,
                new AudioLiveStopArgs(_sessionId),
                IpcDtosJsonContext.Default.AudioLiveStopArgs,
                IpcDtosJsonContext.Default.EmptyArgs,
                cancellationToken).ConfigureAwait(false);
            // Mark stopped only AFTER the request succeeds. If the request
            // throws (cancelled / IPC error / daemon error), DisposeAsync
            // must still get a chance to retry the stop so the daemon-side
            // session is released — otherwise we'd leak SDK state for the
            // remainder of the daemon's lifetime.
            Interlocked.Exchange(ref _stopped, 1);
        }

        public async IAsyncEnumerable<TranscriptionEvent> ReadEventsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var stream = _eventsClient.RequestStreamAsync(
                IpcOps.AudioLiveEvents,
                new AudioLiveEventsArgs(_sessionId),
                IpcDtosJsonContext.Default.AudioLiveEventsArgs,
                cancellationToken);

            await foreach (var frame in stream.ConfigureAwait(false))
            {
                switch (frame)
                {
                    case IpcStreamEvent evt:
                        var transcript = JsonSerializer.Deserialize(
                            evt.Payload,
                            IpcDtosJsonContext.Default.TranscriptionEvent);
                        if (transcript is not null)
                        {
                            yield return transcript;
                        }
                        break;
                    case IpcResponse:
                        yield break;
                    case IpcError err:
                        throw IpcErrorMapping.ToException(err);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            // Best-effort stop so the daemon-side session is released even
            // when the caller never invoked StopAsync explicitly OR when an
            // earlier StopAsync threw before the daemon acknowledged. Skip
            // only when a previous StopAsync succeeded.
            if (Volatile.Read(ref _stopped) == 0)
            {
                try
                {
                    using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await _controlClient.RequestAsync(
                        IpcOps.AudioLiveStop,
                        new AudioLiveStopArgs(_sessionId),
                        IpcDtosJsonContext.Default.AudioLiveStopArgs,
                        IpcDtosJsonContext.Default.EmptyArgs,
                        stopCts.Token).ConfigureAwait(false);
                    Interlocked.Exchange(ref _stopped, 1);
                }
                catch
                {
                    // Daemon may already be gone or the session torn down;
                    // dispose must remain idempotent and never throw.
                }
            }

            await _eventsClient.DisposeAsync().ConfigureAwait(false);
            await _controlClient.DisposeAsync().ConfigureAwait(false);
        }
    }
}
