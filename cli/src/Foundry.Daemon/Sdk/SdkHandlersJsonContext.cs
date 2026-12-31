// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Daemon.Sdk;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(EmptyArgs))]
[JsonSerializable(typeof(ModelLookupArgs))]
[JsonSerializable(typeof(ModelDownloadArgs))]
[JsonSerializable(typeof(ModelRegisterArgs))]
[JsonSerializable(typeof(ModelRegistrationMetadata))]
[JsonSerializable(typeof(CatalogListArgs))]
[JsonSerializable(typeof(ChatCompleteArgs))]
[JsonSerializable(typeof(ChatCloseArgs))]
[JsonSerializable(typeof(EmbeddingGenerateArgs))]
[JsonSerializable(typeof(EmbeddingResult))]
[JsonSerializable(typeof(RankingRankArgs))]
[JsonSerializable(typeof(RankingResult))]
[JsonSerializable(typeof(DecisionDecideArgs))]
[JsonSerializable(typeof(DecisionResult))]
[JsonSerializable(typeof(ResponsesCompleteArgs))]
[JsonSerializable(typeof(ResponsesDeleteArgs))]
[JsonSerializable(typeof(ResponsesOpenResponse))]
[JsonSerializable(typeof(ResponsesCloseArgs))]
[JsonSerializable(typeof(AudioTranscribeFileArgs))]
[JsonSerializable(typeof(AudioLiveOpenArgs))]
[JsonSerializable(typeof(AudioLiveOpenResponse))]
[JsonSerializable(typeof(AudioLiveAppendArgs))]
[JsonSerializable(typeof(AudioLiveStopArgs))]
[JsonSerializable(typeof(AudioLiveEventsArgs))]
[JsonSerializable(typeof(AudioLiveSupportedArgs))]
[JsonSerializable(typeof(AudioLiveSupportedResponse))]
[JsonSerializable(typeof(IReadOnlyList<ModelListItem>))]
[JsonSerializable(typeof(IReadOnlyList<ModelVariantRow>))]
[JsonSerializable(typeof(ModelDetail))]
[JsonSerializable(typeof(ChatResponse))]
[JsonSerializable(typeof(ResponseChunk))]
[JsonSerializable(typeof(TranscriptionResult))]
[JsonSerializable(typeof(TranscriptionEvent))]
internal sealed partial class SdkHandlersJsonContext : JsonSerializerContext
{
}
