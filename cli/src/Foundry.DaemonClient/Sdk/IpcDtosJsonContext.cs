// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.DaemonClient.Sdk;

/// <summary>
/// Source-generated <see cref="JsonSerializerContext"/> covering every
/// per-op DTO the CLI-side IPC services serialize through
/// <see cref="Foundry.Core.Daemon.Ipc.IIpcClient"/>. Required because
/// <c>Foundry.DaemonClient</c> enables AOT trim/analyzer warnings as errors.
/// </summary>
/// <remarks>
/// Lives in <c>Foundry.DaemonClient</c> rather than <c>Foundry.Core</c> because
/// these JSON contexts are CLI-side concerns — the daemon-side dispatcher
/// will register its own context covering the matching server-side payload
/// types.
/// </remarks>
[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    WriteIndented = false,
    GenerationMode = JsonSourceGenerationMode.Default)]
// ---- daemon lifecycle ops ----
[JsonSerializable(typeof(EmptyArgs))]
[JsonSerializable(typeof(DaemonStatusResponse))]
[JsonSerializable(typeof(DaemonStartupSubscribeArgs))]
[JsonSerializable(typeof(DaemonStartupEvent))]
[JsonSerializable(typeof(DaemonWebUrlsResponse))]
// ---- catalog / model ops ----
[JsonSerializable(typeof(ModelLookupArgs))]
[JsonSerializable(typeof(ModelDownloadArgs))]
[JsonSerializable(typeof(ModelRegisterArgs))]
[JsonSerializable(typeof(ModelRegistrationMetadata))]
[JsonSerializable(typeof(CatalogListArgs))]
[JsonSerializable(typeof(ModelDetail))]
[JsonSerializable(typeof(ModelListItem))]
[JsonSerializable(typeof(IReadOnlyList<ModelListItem>))]
[JsonSerializable(typeof(ModelVariantRow))]
[JsonSerializable(typeof(IReadOnlyList<ModelVariantRow>))]
// ---- chat ops ----
[JsonSerializable(typeof(ChatCompleteArgs))]
[JsonSerializable(typeof(ChatCloseArgs))]
[JsonSerializable(typeof(EmbeddingGenerateArgs))]
[JsonSerializable(typeof(EmbeddingResult))]
[JsonSerializable(typeof(RankingRankArgs))]
[JsonSerializable(typeof(RankingResult))]
[JsonSerializable(typeof(DecisionDecideArgs))]
[JsonSerializable(typeof(DecisionResult))]
[JsonSerializable(typeof(ChatResponse))]
// ---- responses ops ----
[JsonSerializable(typeof(ResponsesCompleteArgs))]
[JsonSerializable(typeof(ResponsesDeleteArgs))]
[JsonSerializable(typeof(ResponsesOpenResponse))]
[JsonSerializable(typeof(ResponsesCloseArgs))]
[JsonSerializable(typeof(ResponseChunk))]
// ---- audio ops ----
[JsonSerializable(typeof(AudioTranscribeFileArgs))]
[JsonSerializable(typeof(AudioLiveOpenArgs))]
[JsonSerializable(typeof(AudioLiveOpenResponse))]
[JsonSerializable(typeof(AudioLiveAppendArgs))]
[JsonSerializable(typeof(AudioLiveStopArgs))]
[JsonSerializable(typeof(AudioLiveEventsArgs))]
[JsonSerializable(typeof(AudioLiveSupportedArgs))]
[JsonSerializable(typeof(AudioLiveSupportedResponse))]
[JsonSerializable(typeof(TranscriptionResult))]
[JsonSerializable(typeof(TranscriptionEvent))]
public sealed partial class IpcDtosJsonContext : JsonSerializerContext
{
}
