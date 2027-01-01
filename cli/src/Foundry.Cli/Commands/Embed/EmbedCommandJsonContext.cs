// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Embed;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(EmbeddingResult))]
[JsonSerializable(typeof(string))]
internal sealed partial class EmbedCommandJsonContext : JsonSerializerContext
{
}
