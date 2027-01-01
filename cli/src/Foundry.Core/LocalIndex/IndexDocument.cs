// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Core.LocalIndex;

internal sealed record IndexDocument(
    int Format,
    string Name,
    string Source,
    [property: JsonRequired] bool SourceIsDirectory,
    string Model,
    int Dimensions,
    string DocumentPrefix,
    string QueryPrefix,
    IReadOnlyList<IndexedFile> Files,
    int ChunkBytes = 1024,
    int OverlapBytes = 0,
    IReadOnlyList<string>? Include = null,
    IReadOnlyList<string>? Exclude = null);

internal sealed record IndexedFile(string Path, string Hash, IReadOnlyList<IndexedPassage> Passages);

internal sealed record IndexedPassage(int StartLine, int EndLine, string Text, float[] Vector)
{
    [JsonIgnore]
    public double Magnitude { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(IndexDocument))]
internal sealed partial class IndexDocumentJsonContext : JsonSerializerContext;
