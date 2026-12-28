// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Core.Daemon.Ipc.Contracts;

public sealed record EmbeddingGenerateArgs(
    [property: JsonPropertyName("alias_or_id")] string AliasOrId,
    [property: JsonPropertyName("input")] IReadOnlyList<string> Input);
