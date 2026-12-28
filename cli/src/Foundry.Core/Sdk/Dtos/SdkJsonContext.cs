// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Core.Sdk.Dtos;

/// <summary>
/// Source-generated <see cref="JsonSerializerContext"/> for SDK DTOs. Required
/// because Foundry.Core enables <c>EnableTrimAnalyzer</c> / <c>EnableAotAnalyzer</c>
/// and treats IL3050 as an error.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ModelListItem))]
[JsonSerializable(typeof(IReadOnlyList<ModelListItem>))]
[JsonSerializable(typeof(ModelDetail))]
[JsonSerializable(typeof(ModelVariantInfo))]
[JsonSerializable(typeof(IReadOnlyList<ModelVariantInfo>))]
[JsonSerializable(typeof(ChatMessage))]
[JsonSerializable(typeof(IReadOnlyList<ChatMessage>))]
[JsonSerializable(typeof(ChatResponse))]
[JsonSerializable(typeof(ChatCompletionOptions))]
[JsonSerializable(typeof(ResponseInputItem))]
[JsonSerializable(typeof(ResponseInputTurn))]
[JsonSerializable(typeof(IReadOnlyList<ResponseInputTurn>))]
[JsonSerializable(typeof(ResponseChunk))]
[JsonSerializable(typeof(TranscriptionResult))]
[JsonSerializable(typeof(TranscriptionEvent))]
[JsonSerializable(typeof(RankingRequest))]
[JsonSerializable(typeof(RankingResult))]
[JsonSerializable(typeof(RankingCandidate))]
[JsonSerializable(typeof(DecisionRequest))]
[JsonSerializable(typeof(DecisionQuestion))]
[JsonSerializable(typeof(DecisionResult))]
[JsonSerializable(typeof(DecisionAnswer))]
[JsonSerializable(typeof(DecisionUsage))]
[JsonSerializable(typeof(ServerStatus))]
[JsonSerializable(typeof(SystemDiagnostics))]
public partial class SdkJsonContext : JsonSerializerContext
{
}
