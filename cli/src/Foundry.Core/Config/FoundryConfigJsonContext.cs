// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Core.Config;

/// <summary>
/// Source-generated <see cref="System.Text.Json.Serialization.JsonSerializerContext"/>
/// for <see cref="FoundryConfig"/>. Required because the project enables
/// <c>EnableTrimAnalyzer</c> / <c>EnableAotAnalyzer</c> and treats IL3050 as an
/// error — reflection-based serialization would not survive trimming.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FoundryConfig))]
internal partial class FoundryConfigJsonContext : JsonSerializerContext
{
}
