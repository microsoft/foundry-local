// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Daemon.Sdk.Responses;

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Default,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ResponsesRequest))]
[JsonSerializable(typeof(ResponsesRequestTurn))]
[JsonSerializable(typeof(ResponsesRequestContent))]
[JsonSerializable(typeof(ResponsesStreamEvent))]
[JsonSerializable(typeof(ResponsesEventResponse))]
[JsonSerializable(typeof(ResponsesUsage))]
[JsonSerializable(typeof(ResponsesErrorEnvelope))]
[JsonSerializable(typeof(ResponsesErrorPayload))]
internal sealed partial class ResponsesJsonContext : JsonSerializerContext
{
}
