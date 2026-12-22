// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;
using Foundry.Core.LocalIndex;

namespace Foundry.Cli.Commands.Index;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(IndexBuildResult))]
[JsonSerializable(typeof(IndexSearchResult))]
[JsonSerializable(typeof(IndexUpdatePreview))]
internal sealed partial class IndexCommandJsonContext : JsonSerializerContext;
