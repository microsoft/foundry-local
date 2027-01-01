// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Daemon.Ipc;

/// <summary>
/// Canonical wire-protocol op identifiers shared between the daemon
/// (<c>Foundry.Daemon</c>) and the CLI-side IPC services
/// (<c>Foundry.DaemonClient</c>). Living in <c>Foundry.Core</c>
/// guarantees both sides cannot drift on op-id strings — the dispatcher's
/// known-ops table and the client services both consume the same constants.
/// </summary>
/// <remarks>
/// Op-id naming convention: <c>"&lt;namespace&gt;.&lt;verb&gt;"</c> where namespace
/// groups related ops (<c>daemon</c>, <c>catalog</c>, <c>model</c>,
/// <c>cache</c>, <c>chat</c>, <c>server</c>). Hyphens are allowed inside the
/// verb component (e.g., <c>list-variants</c>).
/// </remarks>
public static class IpcOps
{
    // ---- daemon lifecycle ops -----------------------------------------

    /// <summary>Returns the daemon's current <see cref="Errors.DaemonState"/>.</summary>
    public const string DaemonStatus = "daemon.status";

    /// <summary>Initiates graceful daemon shutdown. Allowed in every non-Failed state.</summary>
    public const string DaemonShutdown = "daemon.shutdown";

    /// <summary>Subscribes to mid-startup heartbeat / EP-progress / state-transition events.</summary>
    public const string DaemonStartupSubscribe = "daemon.startup.subscribe";

    /// <summary>Returns the URLs the SDK web service is listening on. Ready-only.</summary>
    public const string DaemonWebUrls = "daemon.web-urls";

    /// <summary>Tails the daemon's log file. Allowed in every state.</summary>
    public const string ServerLogsTail = "server.logs.tail";

    // ---- SDK-backed catalog/model ops (Ready-only) --------------------

    public const string CatalogList = "catalog.list";
    public const string CatalogListVariants = "catalog.list-variants";
    public const string CatalogListCached = "catalog.list-cached";
    public const string CatalogGet = "catalog.get";
    public const string ModelInfo = "model.info";
    public const string ModelListLoaded = "model.list-loaded";
    public const string ModelDownload = "model.download";
    public const string ModelLoad = "model.load";
    public const string ModelUnload = "model.unload";
    public const string ModelRegister = "model.register";
    public const string ModelUnregister = "model.unregister";
    public const string CacheRemove = "cache.remove";
    public const string ChatComplete = "chat.complete";
    public const string ChatClose = "chat.close";
    public const string EmbeddingGenerate = "embedding.generate";
    public const string PredictiveSupport = "predictive.support";
    public const string RankingRank = "ranking.rank";
    public const string DecisionDecide = "decision.decide";

    /// <summary>
    /// Streaming Responses-API completion. Carries image inputs that the
    /// FFI <see cref="ChatComplete"/> path cannot.
    /// </summary>
    public const string ResponsesComplete = "responses.complete";

    /// <summary>Opens a connection-owned Responses conversation and returns its owner id.</summary>
    public const string ResponsesOpen = "responses.open";

    /// <summary>Closes a Responses conversation from its owning connection.</summary>
    public const string ResponsesClose = "responses.close";

    /// <summary>Deletes a stored Responses conversation by its root response id.</summary>
    public const string ResponsesDelete = "responses.delete";

    // ---- Audio (SDK-backed, Ready-only) -------------------------------

    /// <summary>Streams transcription events for a single audio file.</summary>
    public const string AudioTranscribeFile = "audio.transcribe-file";

    /// <summary>Opens a live PCM transcription session and returns its id.</summary>
    public const string AudioLiveOpen = "audio.live.open";

    /// <summary>Appends a PCM chunk to an existing live session.</summary>
    public const string AudioLiveAppend = "audio.live.append";

    /// <summary>Flushes and closes a live session; the events stream completes shortly after.</summary>
    public const string AudioLiveStop = "audio.live.stop";

    /// <summary>Long-lived subscription that streams a live session's transcription events.</summary>
    public const string AudioLiveEvents = "audio.live.events";

    /// <summary>
    /// Returns whether the model supports live PCM streaming. Used to
    /// route file-only models (e.g. whisper) through the file-mode
    /// capture path instead of <see cref="AudioLiveOpen"/>.
    /// </summary>
    public const string AudioLiveSupported = "audio.live.supported";
}
