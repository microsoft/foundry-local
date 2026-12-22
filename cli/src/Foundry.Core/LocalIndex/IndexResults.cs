// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.LocalIndex;

public sealed record IndexCreateOptions(
    string Name,
    string Source,
    string Model,
    string DocumentPrefix = "",
    string QueryPrefix = "",
    int ChunkBytes = 1024,
    int OverlapBytes = 0,
    IReadOnlyList<string>? Include = null,
    IReadOnlyList<string>? Exclude = null,
    int BatchSize = 8,
    string? ExecutionProvider = null);

public sealed record IndexUpdateOptions(bool Prune = false, int BatchSize = 8);

public sealed record IndexRebuildOptions(
    int? ChunkBytes = null,
    int? OverlapBytes = null,
    IReadOnlyList<string>? Include = null,
    IReadOnlyList<string>? Exclude = null,
    string? Model = null,
    string? DocumentPrefix = null,
    string? QueryPrefix = null,
    int BatchSize = 8,
    string? ExecutionProvider = null);

public sealed record IndexSearchOptions(int Top = 5, double? MinScore = null, string? Path = null);

public sealed record IndexFileChange(string Path, string Status, int Passages);

public sealed record IndexUpdatePreview(
    string Name, string Model, string Source, string IndexPath,
    int AddedFiles, int ChangedFiles, int UnchangedFiles, int MissingFiles, int PrunedFiles,
    int SkippedFiles, int PlannedPassages, IReadOnlyList<IndexFileChange> Changes);

public sealed record IndexBuildResult(
    string Name,
    string Model,
    string Source,
    string IndexPath,
    int Files,
    int Passages,
    int EmbeddedPassages,
    int UnchangedFiles,
    int MissingFiles,
    int PrunedFiles,
    int SkippedFiles);

public sealed record IndexMatch(string Path, int StartLine, int EndLine, string Text, double Score);

public sealed record IndexSearchResult(string Name, string Model, string Query, IReadOnlyList<IndexMatch> Matches);
