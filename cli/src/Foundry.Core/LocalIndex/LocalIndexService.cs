// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using System.Text.Json;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.LocalIndex;

/// <summary>Small, local document collections with persisted vectors and exact cosine search.</summary>
public sealed class LocalIndexService(
    IModelCatalogService catalog, IEmbeddingService embedding,
    IModelDownloadProgressReporter? downloadProgress = null, IOutputRenderer? renderer = null)
{
    private const int MaximumPassages = 10000;
    private const long MaximumIndexBytes = 128 * 1024 * 1024;
    private const int MaximumBatchBytes = 16 * 1024;
    private readonly IModelDownloadProgressReporter _downloadProgress = downloadProgress ?? new NullModelDownloadProgressReporter();

    private readonly record struct SearchCandidate(IndexMatch Match, int Order);

    private static readonly IComparer<SearchCandidate> WorstFirst = Comparer<SearchCandidate>.Create((left, right) =>
    {
        var score = left.Match.Score.CompareTo(right.Match.Score);
        if (score != 0)
        {
            return score;
        }
        var path = StringComparer.Ordinal.Compare(right.Match.Path, left.Match.Path);
        if (path != 0)
        {
            return path;
        }
        var line = right.Match.StartLine.CompareTo(left.Match.StartLine);
        return line != 0 ? line : right.Order.CompareTo(left.Order);
    });

    public async Task<IndexBuildResult> CreateAsync(
        string directory,
        IndexCreateOptions options,
        IProgressReporter? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var path = GetIndexPath(directory, options.Name);
        if (string.IsNullOrWhiteSpace(options.Source) || string.IsNullOrWhiteSpace(options.Model))
        {
            throw Invalid("A source path and embedding model are required.");
        }
        ValidatePrefix(options.DocumentPrefix);
        ValidatePrefix(options.QueryPrefix);
        ValidateChunking(options.ChunkBytes, options.OverlapBytes, options.DocumentPrefix, options.QueryPrefix);
        ValidateBatchSize(options.BatchSize);
        var filter = new IndexPathFilter(options.Include, options.Exclude);
        cancellationToken.ThrowIfCancellationRequested();
        using var indexLock = AcquireLock(path, createDirectory: true);
        if (File.Exists(path))
        {
            throw Invalid($"Index '{options.Name}' already exists.", "Use 'foundry index update' or choose a different name.");
        }
        var source = Path.GetFullPath(options.Source);
        IndexSources.EnsureNoLinks(source);
        var isDirectory = Directory.Exists(source);
        if (!isDirectory && !File.Exists(source))
        {
            throw Invalid($"Source '{source}' does not exist.");
        }
        var scan = await IndexSources.ReadAsync(source, isDirectory, filter, cancellationToken).ConfigureAwait(false);
        if (!scan.Files.Any(file => !string.IsNullOrWhiteSpace(file.Text)))
        {
            throw Invalid("No non-empty supported source files were found.");
        }
        var detail = await PrepareModelAsync(options.Model, exact: false, options.ExecutionProvider, cancellationToken).ConfigureAwait(false);
        var document = new IndexDocument(2, options.Name, source, isDirectory, detail.Id, 0,
            options.DocumentPrefix, options.QueryPrefix, [], options.ChunkBytes, options.OverlapBytes,
            options.Include?.ToArray(), options.Exclude?.ToArray());
        var (built, embedded) = await BuildWithProgressAsync("Indexing documents",
            document, scan, prune: false, options.BatchSize, progress, cancellationToken).ConfigureAwait(false);
        await SaveAsync(path, built, overwrite: false, cancellationToken).ConfigureAwait(false);
        return Summary(path, built, embedded, 0, 0, 0, scan.SkippedFiles);
    }

    public Task<IndexBuildResult> UpdateAsync(
        string directory,
        string name,
        bool prune = false,
        IProgressReporter? progress = null,
        CancellationToken cancellationToken = default) =>
        UpdateAsync(directory, name, new IndexUpdateOptions(prune), progress, cancellationToken);

    public async Task<IndexBuildResult> UpdateAsync(
        string directory,
        string name,
        IndexUpdateOptions options,
        IProgressReporter? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateBatchSize(options.BatchSize);
        var path = GetIndexPath(directory, name);
        cancellationToken.ThrowIfCancellationRequested();
        using var indexLock = AcquireLock(path, createDirectory: false);
        var document = await ReadAsync(path, name, cancellationToken).ConfigureAwait(false);
        var scan = await ScanAsync(document, cancellationToken).ConfigureAwait(false);
        var present = scan.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        var missing = document.Files.Count(file => !present.Contains(file.Path));
        var old = document.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var unchanged = scan.Files.Count(file => old.TryGetValue(file.Path, out var previous) && previous.Hash == file.Hash);
        var needsEmbedding = scan.Files.Any(file =>
            (!old.TryGetValue(file.Path, out var previous) || previous.Hash != file.Hash) &&
            !string.IsNullOrWhiteSpace(file.Text));
        if (needsEmbedding)
        {
            await PrepareModelAsync(document.Model, exact: true, executionProvider: null, cancellationToken).ConfigureAwait(false);
        }
        if (unchanged == scan.Files.Count && (!options.Prune || missing == 0))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Summary(path, document, 0, unchanged, missing, 0, scan.SkippedFiles);
        }
        var (built, embedded) = await BuildWithProgressAsync("Updating index",
            document, scan, options.Prune, options.BatchSize, progress, cancellationToken).ConfigureAwait(false);
        await SaveAsync(path, built, overwrite: true, cancellationToken).ConfigureAwait(false);
        return Summary(path, built, embedded, unchanged, missing, options.Prune ? missing : 0, scan.SkippedFiles);
    }

    public static async Task<IndexUpdatePreview> PreviewUpdateAsync(
        string directory, string name, bool prune = false, CancellationToken cancellationToken = default)
    {
        var path = GetIndexPath(directory, name);
        cancellationToken.ThrowIfCancellationRequested();
        using var indexLock = AcquireLock(path, createDirectory: false);
        var document = await ReadAsync(path, name, cancellationToken).ConfigureAwait(false);
        var scan = await ScanAsync(document, cancellationToken).ConfigureAwait(false);
        var previous = document.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var changes = new List<IndexFileChange>();
        var added = 0;
        var changed = 0;
        var unchanged = 0;
        var planned = 0;
        foreach (var file in scan.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (previous.Remove(file.Path, out var old) && old.Hash == file.Hash)
            {
                unchanged++;
                changes.Add(new IndexFileChange(file.Path, "unchanged", old.Passages.Count));
            }
            else
            {
                var count = TextChunker.Split(file.Text,
                    document.ChunkBytes - Encoding.UTF8.GetByteCount(document.DocumentPrefix), document.OverlapBytes, cancellationToken).Count;
                if (old is null)
                {
                    added++;
                }
                else
                {
                    changed++;
                }
                planned += count;
                changes.Add(new IndexFileChange(file.Path, old is null ? "added" : "changed", count));
            }
        }
        changes.AddRange(previous.Values.Select(file =>
            new IndexFileChange(file.Path, prune ? "pruned" : "retained", file.Passages.Count)));
        var total = planned + changes.Where(change => change.Status is "unchanged" or "retained").Sum(change => change.Passages);
        if (total > MaximumPassages || changes.Count(change => change.Status != "pruned") > MaximumPassages)
        {
            throw Invalid("The index exceeds the 10,000-file/passage limit.", "Prune missing files or use a smaller source.");
        }
        return new IndexUpdatePreview(name, document.Model, document.Source, path, added, changed, unchanged,
            previous.Count, prune ? previous.Count : 0, scan.SkippedFiles, planned,
            changes.OrderBy(change => change.Path, StringComparer.Ordinal).ToArray());
    }

    public async Task<IndexBuildResult> RebuildAsync(
        string directory, string name, IndexRebuildOptions options,
        IProgressReporter? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateBatchSize(options.BatchSize);
        var path = GetIndexPath(directory, name);
        cancellationToken.ThrowIfCancellationRequested();
        using var indexLock = AcquireLock(path, createDirectory: false);
        var previous = await ReadAsync(path, name, cancellationToken).ConfigureAwait(false);
        var document = previous with
        {
            Format = 2,
            ChunkBytes = options.ChunkBytes ?? previous.ChunkBytes,
            OverlapBytes = options.OverlapBytes ?? previous.OverlapBytes,
            Include = options.Include?.ToArray() ?? previous.Include,
            Exclude = options.Exclude?.ToArray() ?? previous.Exclude,
            DocumentPrefix = options.DocumentPrefix ?? previous.DocumentPrefix,
            QueryPrefix = options.QueryPrefix ?? previous.QueryPrefix,
            Files = [],
            Dimensions = 0,
        };
        ValidatePrefix(document.DocumentPrefix);
        ValidatePrefix(document.QueryPrefix);
        ValidateChunking(document.ChunkBytes, document.OverlapBytes, document.DocumentPrefix, document.QueryPrefix);
        var scan = await ScanAsync(document, cancellationToken).ConfigureAwait(false);
        if (!scan.Files.Any(file => !string.IsNullOrWhiteSpace(file.Text)))
        {
            throw Invalid("No non-empty supported source files were found; the existing index was preserved.");
        }
        var detail = await PrepareModelAsync(options.Model ?? previous.Model,
            exact: options.Model is null, options.ExecutionProvider, cancellationToken).ConfigureAwait(false);
        document = document with { Model = detail.Id };
        var present = scan.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        var missing = previous.Files.Count(file => !present.Contains(file.Path));
        var (built, embedded) = await BuildWithProgressAsync("Rebuilding index",
            document, scan, prune: true, options.BatchSize, progress, cancellationToken).ConfigureAwait(false);
        await SaveAsync(path, built, overwrite: true, cancellationToken).ConfigureAwait(false);
        return Summary(path, built, embedded, 0, missing, missing, scan.SkippedFiles);
    }

    public Task<IndexSearchResult> SearchAsync(
        string directory,
        string name,
        string query,
        int top = 5,
        CancellationToken cancellationToken = default) =>
        SearchAsync(directory, name, query, new IndexSearchOptions(top), cancellationToken);

    public async Task<IndexSearchResult> SearchAsync(
        string directory, string name, string query, IndexSearchOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var path = GetIndexPath(directory, name);
        if (string.IsNullOrWhiteSpace(query) || query.Contains('\0', StringComparison.Ordinal) || options.Top is < 1 or > 100 ||
            (options.MinScore is { } threshold && (!double.IsFinite(threshold) || threshold is < -1 or > 1)))
        {
            throw Invalid("A non-empty query, --top between 1 and 100, and a finite --min-score between -1 and 1 are required.");
        }
        var searchPath = IndexPathFilter.NormalizeSearchPath(options.Path);
        cancellationToken.ThrowIfCancellationRequested();
        IndexDocument document;
        using (AcquireLock(path, createDirectory: false))
        {
            document = await ReadAsync(path, name, cancellationToken).ConfigureAwait(false);
        }
        if (Encoding.UTF8.GetByteCount(document.QueryPrefix) + Encoding.UTF8.GetByteCount(query) > document.ChunkBytes)
        {
            throw Invalid($"The search query, including its saved prefix, exceeds {document.ChunkBytes} UTF-8 bytes.");
        }
        var selected = document.Files.Where(file => IndexPathFilter.InSubtree(file.Path, searchPath)).ToArray();
        if (!selected.Any(file => file.Passages.Count != 0))
        {
            return new IndexSearchResult(name, document.Model, query, []);
        }
        await PrepareModelAsync(document.Model, exact: true, executionProvider: null, cancellationToken).ConfigureAwait(false);
        var vector = await EmbedAsync(document.Model, document.QueryPrefix + query, document.Dimensions, cancellationToken).ConfigureAwait(false);
        var queryNorm = Norm(vector);
        var matches = new PriorityQueue<SearchCandidate, SearchCandidate>(WorstFirst);
        var order = 0;
        foreach (var file in selected)
        {
            foreach (var passage in file.Passages)
            {
                var passageOrder = order++;
                cancellationToken.ThrowIfCancellationRequested();
                var dot = 0d;
                for (var i = 0; i < vector.Length; i++)
                {
                    dot += (double)vector[i] * passage.Vector[i];
                }
                var score = Math.Clamp(dot / (queryNorm * passage.Magnitude), -1d, 1d);
                if (options.MinScore is { } minimum && score < minimum)
                {
                    continue;
                }
                if (matches.Count == options.Top && score < matches.Peek().Match.Score)
                {
                    continue;
                }
                var match = new SearchCandidate(
                    new IndexMatch(file.Path, passage.StartLine, passage.EndLine, passage.Text, score), passageOrder);
                if (matches.Count < options.Top)
                {
                    matches.Enqueue(match, match);
                }
                else if (WorstFirst.Compare(match, matches.Peek()) > 0)
                {
                    matches.DequeueEnqueue(match, match);
                }
            }
        }
        return new IndexSearchResult(name, document.Model, query,
            matches.UnorderedItems.Select(item => item.Element).OrderByDescending(candidate => candidate.Match.Score)
                .ThenBy(candidate => candidate.Match.Path, StringComparer.Ordinal)
                .ThenBy(candidate => candidate.Match.StartLine).ThenBy(candidate => candidate.Order)
                .Select(candidate => candidate.Match).ToArray());
    }

    private static Task<SourceScan> ScanAsync(IndexDocument document, CancellationToken cancellationToken) =>
        IndexSources.ReadAsync(document.Source, document.SourceIsDirectory,
            new IndexPathFilter(document.Include, document.Exclude), cancellationToken);

    private static string GetIndexPath(string directory, string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 100 || !char.IsAsciiLetterOrDigit(name[0]) ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
        {
            throw Invalid("Index names must start with an ASCII letter or digit and contain only letters, digits, '-' or '_' (up to 100 characters).");
        }
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw Invalid("An index directory is required.");
        }
        return Path.GetFullPath(Path.Combine(directory, name + ".json"));
    }

    private async Task<ModelDetail> PrepareModelAsync(
        string model, bool exact, string? executionProvider, CancellationToken cancellationToken = default)
    {
        renderer?.RenderActionHeader("Preparing", model);
        var selection = await EmbeddingModelResolution.ResolveAsync(catalog, model, executionProvider, cancellationToken).ConfigureAwait(false);
        var detail = selection.Model;
        if (exact && !string.Equals(detail.Id, model, StringComparison.Ordinal))
        {
            throw Invalid("The saved embedding model no longer resolves to the same variant.",
                "Create a new index with the replacement model; existing vectors cannot be mixed.");
        }
        if (!detail.Cached)
        {
            var totalBytes = detail.FileSizeMb is > 0 ? (long?)detail.FileSizeMb.Value * 1024L * 1024L : null;
            await _downloadProgress.TrackAsync(detail.Id, totalBytes,
                progress => catalog.DownloadAsync(detail.Id, progress, cancellationToken: cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        var loaded = await catalog.ListLoadedAsync(cancellationToken).ConfigureAwait(false);
        if (!loaded.Any(item => string.Equals(item.Id, detail.Id, StringComparison.Ordinal)))
        {
            await catalog.LoadAsync(detail.Id, cancellationToken).ConfigureAwait(false);
        }
        return detail;
    }

    private async Task<(IndexDocument Document, int Embedded)> BuildWithProgressAsync(
        string description, IndexDocument document, SourceScan scan, bool prune, int batchSize,
        IProgressReporter? progress, CancellationToken cancellationToken = default)
    {
        if (renderer is null || progress is not null)
        {
            return await BuildAsync(document, scan, prune, batchSize, progress, cancellationToken).ConfigureAwait(false);
        }
        (IndexDocument Document, int Embedded) result = default;
        // Model preparation finishes before opening the indexing widget; Spectre live displays cannot nest.
        await renderer.RenderProgressAsync(description, async (reporter, token) =>
        {
            result = await BuildAsync(document, scan, prune, batchSize, reporter, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<(IndexDocument Document, int Embedded)> BuildAsync(
        IndexDocument document, SourceScan scan, bool prune, int batchSize,
        IProgressReporter? progress, CancellationToken cancellationToken = default)
    {
        var previous = document.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var files = new List<IndexedFile>();
        var dimensions = document.Dimensions;
        var embedded = 0;
        var count = 0;
        var pending = new List<(List<IndexedPassage> Destination, TextPassage Passage)>();
        foreach (var file in scan.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (previous.Remove(file.Path, out var old) && old.Hash == file.Hash)
            {
                files.Add(old);
                count += old.Passages.Count;
            }
            else
            {
                var chunks = TextChunker.Split(file.Text,
                    document.ChunkBytes - Encoding.UTF8.GetByteCount(document.DocumentPrefix), document.OverlapBytes, cancellationToken);
                if (count + chunks.Count > MaximumPassages)
                {
                    throw Invalid("The index exceeds the 10,000-passage limit.", "Choose a smaller source directory.");
                }
                var passages = new List<IndexedPassage>();
                pending.AddRange(chunks.Select(chunk => (passages, chunk)));
                files.Add(new IndexedFile(file.Path, file.Hash, passages));
                count += chunks.Count;
            }
        }
        if (!prune)
        {
            files.AddRange(previous.Values);
        }
        if (files.Count > MaximumPassages ||
            count + (prune ? 0 : previous.Values.Sum(file => file.Passages.Count)) > MaximumPassages)
        {
            throw Invalid("The index exceeds the 10,000-passage limit.", "Prune missing files or use a smaller source.");
        }
        while (embedded < pending.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var inputs = new List<string>();
            var bytes = 0;
            for (var i = embedded; i < pending.Count && inputs.Count < batchSize; i++)
            {
                var input = document.DocumentPrefix + pending[i].Passage.Text;
                var size = Encoding.UTF8.GetByteCount(input);
                if (inputs.Count > 0 && bytes + size > MaximumBatchBytes)
                {
                    break;
                }
                inputs.Add(input);
                bytes += size;
            }
            var result = await embedding.GenerateAsync(document.Model, inputs, cancellationToken).ConfigureAwait(false);
            EmbeddingValidation.ValidateResult(result, inputs.Count);
            for (var i = 0; i < inputs.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var vector = result.Embeddings[i];
                var magnitude = ValidateVector(result.Model, document.Model, vector, dimensions);
                dimensions = vector.Length;
                var (destination, passage) = pending[embedded + i];
                destination.Add(new IndexedPassage(passage.StartLine, passage.EndLine, passage.Text, vector.ToArray())
                {
                    Magnitude = magnitude,
                });
            }
            embedded += inputs.Count;
            progress?.Report(100d * embedded / pending.Count, $"Embedded {embedded} of {pending.Count} passages");
        }
        return (document with { Format = 2, Files = files.OrderBy(file => file.Path, StringComparer.Ordinal).ToArray(), Dimensions = dimensions },
            embedded);
    }

    private async Task<float[]> EmbedAsync(string model, string text, int dimensions, CancellationToken cancellationToken = default)
    {
        var result = await embedding.GenerateAsync(model, [text], cancellationToken).ConfigureAwait(false);
        EmbeddingValidation.ValidateResult(result, 1);
        var vector = result.Embeddings[0];
        ValidateVector(result.Model, model, vector, dimensions);
        return vector.ToArray();
    }

    private static double ValidateVector(string returnedModel, string model, float[] vector, int dimensions)
    {
        var magnitude = Norm(vector);
        if (!string.Equals(returnedModel, model, StringComparison.Ordinal) ||
            (dimensions != 0 && vector.Length != dimensions) || vector.Length > 65536 || magnitude == 0)
        {
            throw new FoundryException(ErrorCode.InternalError,
                "Embedding model identity, vector dimensions, or vector magnitude does not match this index.",
                "Create a new index if the embedding model or configuration has changed.");
        }
        return magnitude;
    }

    private static double Norm(float[] vector)
    {
        var sum = 0d;
        foreach (var value in vector)
        {
            sum += (double)value * value;
        }
        return Math.Sqrt(sum);
    }

    private static FileStream AcquireLock(string path, bool createDirectory)
    {
        IndexSources.EnsureNoLinks(path);
        if (createDirectory)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        }
        else if (!File.Exists(path))
        {
            throw Invalid($"Index '{Path.GetFileNameWithoutExtension(path)}' does not exist.",
                "Use 'foundry index create' first.");
        }
        var lockPath = path + ".lock";
        IndexSources.EnsureNoLinks(lockPath);
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new FoundryException(ErrorCode.FileIoError, $"Cannot lock index '{path}'.",
                "Wait for another index operation to finish and retry.", ex);
        }
    }

    private static async Task<IndexDocument> ReadAsync(string path, string name, CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(path);
        if (stream.Length > MaximumIndexBytes)
        {
            throw Invalid("The index exceeds the 128 MiB storage limit.");
        }
        IndexDocument? document;
        try
        {
            document = await JsonSerializer.DeserializeAsync(stream,
                IndexDocumentJsonContext.Default.IndexDocument, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new FoundryException(ErrorCode.FileIoError, $"Index '{name}' is not valid JSON.",
                "Restore a backup or create a new index.", ex);
        }
        if (document is null || document.Format is not (1 or 2) || document.Name != name ||
            string.IsNullOrWhiteSpace(document.Source) || !Path.IsPathFullyQualified(document.Source) ||
            string.IsNullOrWhiteSpace(document.Model) || document.Dimensions is < 1 or > 65536 ||
            !ValidPrefix(document.DocumentPrefix) || !ValidPrefix(document.QueryPrefix) || document.Files is null ||
            document.Files.Count > MaximumPassages)
        {
            throw Corrupt(name);
        }
        try
        {
            ValidateChunking(document.ChunkBytes, document.OverlapBytes, document.DocumentPrefix, document.QueryPrefix);
            _ = new IndexPathFilter(document.Include, document.Exclude);
            if (document.Format == 1 && (document.ChunkBytes != 1024 || document.OverlapBytes != 0 ||
                document.Include is { Count: > 0 } || document.Exclude is { Count: > 0 }))
            {
                throw Corrupt(name);
            }
        }
        catch (FoundryException)
        {
            throw Corrupt(name);
        }
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var passages = 0;
        foreach (var file in document.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file is null || string.IsNullOrWhiteSpace(file.Path) || Path.IsPathRooted(file.Path) ||
                file.Path.Split(['\\', '/']).Any(part => part is "" or "." or "..") || !paths.Add(file.Path) ||
                file.Hash is null || file.Hash.Length != 64 || file.Hash.Any(c => !char.IsAsciiHexDigit(c)) || file.Passages is null)
            {
                throw Corrupt(name);
            }
            passages += file.Passages.Count;
            if (passages > MaximumPassages)
            {
                throw Corrupt(name);
            }
            foreach (var passage in file.Passages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (passage is null || passage.StartLine < 1 || passage.EndLine < passage.StartLine ||
                    string.IsNullOrWhiteSpace(passage.Text) || passage.Vector is null ||
                    passage.Vector.Length != document.Dimensions || passage.Vector.Any(value => !float.IsFinite(value)))
                {
                    throw Corrupt(name);
                }
                passage.Magnitude = Norm(passage.Vector);
                if (passage.Magnitude == 0)
                {
                    throw Corrupt(name);
                }
            }
        }
        return document;
    }

    private static async Task SaveAsync(string path, IndexDocument document, bool overwrite, CancellationToken cancellationToken = default)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = IndexStorage.CreateTemporaryFile(temporary))
            {
                await JsonSerializer.SerializeAsync(stream, document,
                    IndexDocumentJsonContext.Default.IndexDocument, cancellationToken).ConfigureAwait(false);
                if (stream.Length > MaximumIndexBytes)
                {
                    throw Invalid("The index exceeds the 128 MiB storage limit.", "Choose a smaller source directory.");
                }
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (overwrite)
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));
                }
                File.Replace(temporary, path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temporary, path, overwrite: false);
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static IndexBuildResult Summary(
        string path, IndexDocument document, int embedded, int unchanged, int missing, int pruned, int skipped) =>
        new(document.Name, document.Model, document.Source, path, document.Files.Count,
            document.Files.Sum(file => file.Passages.Count), embedded, unchanged, missing, pruned, skipped);

    private static void ValidatePrefix(string prefix)
    {
        if (!ValidPrefix(prefix))
        {
            throw Invalid("Embedding prefixes must contain at most 256 UTF-8 bytes and no NUL characters.");
        }
    }

    private static void ValidateChunking(int chunkBytes, int overlapBytes, string documentPrefix, string queryPrefix)
    {
        var available = chunkBytes - Encoding.UTF8.GetByteCount(documentPrefix);
        if (chunkBytes is < 4 or > 65536 || available < 4 || overlapBytes < 0 || overlapBytes >= available ||
            chunkBytes - Encoding.UTF8.GetByteCount(queryPrefix) < 4)
        {
            throw Invalid("Chunk size must be 4-65,536 UTF-8 bytes, leave at least 4 bytes after prefixes, and exceed the nonnegative overlap.");
        }
    }

    private static void ValidateBatchSize(int batchSize)
    {
        if (batchSize is < 1 or > 128)
        {
            throw Invalid("--batch-size must be between 1 and 128.");
        }
    }

    private static bool ValidPrefix(string? prefix) =>
        prefix is not null && Encoding.UTF8.GetByteCount(prefix) <= 256 && !prefix.Contains('\0', StringComparison.Ordinal);

    private static FoundryException Invalid(string message, string? hint = null) => new(ErrorCode.InvalidArgument, message, hint);
    private static FoundryException Corrupt(string name) => new(ErrorCode.FileIoError,
        $"Index '{name}' contains unsupported or inconsistent metadata or vectors.", "Restore a backup or create a new index.");
}
