// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Errors;

namespace Foundry.Daemon.Ipc;

/// <summary>
/// Declarative allowed-op matrix (the Daemon lifecycle's
/// state-gated dispatch table). Owns both the catalogue of known op
/// identifiers and the (state × op) → admit/reject decision matrix.
/// </summary>
/// <remarks>
/// <para>
/// Designed as a pure table — no per-op <c>switch</c> in the dispatcher,
/// no growth pressure on the dispatcher's body when new ops land. Adding
/// a new op is a one-line addition to the static dictionary; updating
/// the admit/reject rules for an op is a one-line edit to its entry.
/// </para>
/// <para>
/// Lives in <c>Foundry.Daemon.Ipc</c> (server-only) — clients refer to op
/// IDs by string literal. The op-id constants here are the canonical
/// source; client-side helpers can expose mirrored constants.
/// </para>
/// </remarks>
public static class IpcOpRegistry
{
    // ---- canonical op identifiers --------------------------------------
    // Aliased onto Foundry.Core.Daemon.Ipc.IpcOps so server registry and CLI
    // services consume the exact same wire-string. Re-export here so existing
    // daemon-side call-sites (tests, handlers) continue to compile.

    public const string DaemonStatus = IpcOps.DaemonStatus;
    public const string DaemonShutdown = IpcOps.DaemonShutdown;
    public const string DaemonStartupSubscribe = IpcOps.DaemonStartupSubscribe;
    public const string DaemonWebUrls = IpcOps.DaemonWebUrls;
    public const string ServerLogsTail = IpcOps.ServerLogsTail;

    public const string CatalogList = IpcOps.CatalogList;
    public const string CatalogListVariants = IpcOps.CatalogListVariants;
    public const string CatalogListCached = IpcOps.CatalogListCached;
    public const string CatalogGet = IpcOps.CatalogGet;
    public const string ModelInfo = IpcOps.ModelInfo;
    public const string ModelListLoaded = IpcOps.ModelListLoaded;
    public const string ModelDownload = IpcOps.ModelDownload;
    public const string ModelLoad = IpcOps.ModelLoad;
    public const string ModelUnload = IpcOps.ModelUnload;
    public const string ModelRegister = IpcOps.ModelRegister;
    public const string ModelUnregister = IpcOps.ModelUnregister;
    public const string CacheRemove = IpcOps.CacheRemove;
    public const string ChatComplete = IpcOps.ChatComplete;
    public const string ChatClose = IpcOps.ChatClose;
    public const string EmbeddingGenerate = IpcOps.EmbeddingGenerate;
    public const string PredictiveSupport = IpcOps.PredictiveSupport;
    public const string RankingRank = IpcOps.RankingRank;
    public const string DecisionDecide = IpcOps.DecisionDecide;
    public const string ResponsesComplete = IpcOps.ResponsesComplete;
    public const string ResponsesDelete = IpcOps.ResponsesDelete;

    public const string AudioTranscribeFile = IpcOps.AudioTranscribeFile;
    public const string AudioLiveOpen = IpcOps.AudioLiveOpen;
    public const string AudioLiveAppend = IpcOps.AudioLiveAppend;
    public const string AudioLiveStop = IpcOps.AudioLiveStop;
    public const string AudioLiveEvents = IpcOps.AudioLiveEvents;
    public const string AudioLiveSupported = IpcOps.AudioLiveSupported;

    /// <summary>
    /// Known ops keyed by id. The associated <see cref="OpDescriptor"/>
    /// records the op family and the state matrix.
    /// </summary>
    public static IReadOnlyDictionary<string, OpDescriptor> KnownOps => s_knownOps;

    private static readonly IReadOnlySet<DaemonState> AllStates = new HashSet<DaemonState>(Enum.GetValues<DaemonState>());
    private static readonly IReadOnlySet<DaemonState> ReadyOnly = new HashSet<DaemonState> { DaemonState.Ready };

    private static readonly IReadOnlyDictionary<string, OpDescriptor> s_knownOps = BuildOpTable();

    private static IReadOnlyDictionary<string, OpDescriptor> BuildOpTable() => new Dictionary<string, OpDescriptor>(StringComparer.Ordinal)
    {
        // Lifecycle / diagnostic ops — always permitted, with two notable
        // carve-outs:
        //   - daemon.startup.subscribe is forbidden in Stopping (no point
        //     subscribing to a daemon that's tearing down).
        //   - daemon.shutdown is forbidden in Failed (the daemon will
        //     auto-exit on Failed; a shutdown call would be redundant /
        //     could mask the failure replay path).
        [DaemonStatus] = new OpDescriptor(OpFamily.Lifecycle,
            AllowInStates: AllStates),
        [DaemonShutdown] = new OpDescriptor(OpFamily.Lifecycle,
            AllowInStates: All(except: DaemonState.Failed)),
        [DaemonStartupSubscribe] = new OpDescriptor(OpFamily.Lifecycle,
            AllowInStates: All(except: DaemonState.Stopping)),
        [DaemonWebUrls] = new OpDescriptor(OpFamily.Lifecycle,
            AllowInStates: ReadyOnly),
        [ServerLogsTail] = new OpDescriptor(OpFamily.Lifecycle,
            AllowInStates: AllStates),

        // SDK-backed ops — Ready only.
        [CatalogList] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [CatalogListVariants] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [CatalogListCached] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [CatalogGet] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [ModelInfo] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [ModelListLoaded] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [ModelDownload] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [ModelLoad] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [ModelUnload] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [ModelRegister] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [ModelUnregister] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [CacheRemove] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [ChatComplete] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [ChatClose] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [EmbeddingGenerate] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [PredictiveSupport] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [RankingRank] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [DecisionDecide] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [ResponsesComplete] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [IpcOps.ResponsesOpen] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [IpcOps.ResponsesClose] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [ResponsesDelete] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [AudioTranscribeFile] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [AudioLiveOpen] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [AudioLiveAppend] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [AudioLiveStop] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [AudioLiveEvents] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
        [AudioLiveSupported] = new OpDescriptor(OpFamily.Sdk, AllowInStates: ReadyOnly),
    };

    // ---- admit/reject decision -----------------------------------------

    /// <summary>
    /// Returns <see cref="AdmitDecision.Admit"/> if the (state, op) cell of
    /// the matrix permits dispatch, otherwise the appropriate
    /// rejection. Unknown op ids return
    /// <see cref="AdmitDecision.UnknownOp"/>.
    /// </summary>
    public static AdmitDecision Decide(DaemonState state, string opId)
    {
        if (!KnownOps.TryGetValue(opId, out var op))
        {
            return AdmitDecision.UnknownOp;
        }

        if (op.AllowInStates.Contains(state))
        {
            return AdmitDecision.Admit;
        }

        // reject reasons: precedence matches the matrix narrative —
        // Failed wins over Stopping wins over NotReady so the user sees the
        // most specific (and most actionable) classification.
        return state switch
        {
            DaemonState.Failed => AdmitDecision.RejectFailed,
            DaemonState.Stopping => AdmitDecision.RejectShuttingDown,
            DaemonState.Bootstrap or DaemonState.Initializing => AdmitDecision.RejectNotReady,
            _ => AdmitDecision.RejectNotReady,
        };
    }

    private static IReadOnlySet<DaemonState> All(DaemonState except)
    {
        var set = new HashSet<DaemonState>(Enum.GetValues<DaemonState>());
        set.Remove(except);
        return set;
    }
}

/// <summary>Op classification for routing and matrix lookup.</summary>
public enum OpFamily
{
    /// <summary>Ops that can run before the SDK is ready (status, shutdown, startup subscribe, etc.).</summary>
    Lifecycle,

    /// <summary>SDK-backed ops — only valid in <see cref="DaemonState.Ready"/>.</summary>
    Sdk,
}

/// <summary>
/// Per-op metadata used by the dispatcher. The set of admissible states
/// IS the matrix row.
/// </summary>
public sealed record OpDescriptor(OpFamily Family, IReadOnlySet<DaemonState> AllowInStates);

/// <summary>Outcome of <see cref="IpcOpRegistry.Decide"/>.</summary>
public enum AdmitDecision
{
    /// <summary>State permits the op — proceed to handler.</summary>
    Admit,

    /// <summary>Op id is not registered with the dispatcher.</summary>
    UnknownOp,

    /// <summary>Daemon is in Bootstrap or Initializing.</summary>
    RejectNotReady,

    /// <summary>Daemon is in Stopping — only daemon.shutdown is admissible.</summary>
    RejectShuttingDown,

    /// <summary>Daemon is in Failed — replay startup diagnostic.</summary>
    RejectFailed,
}
