// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;
using Microsoft.AI.Foundry.Local;
using Microsoft.Extensions.Logging;
using SdkDeviceType = Microsoft.AI.Foundry.Local.DeviceType;

namespace Foundry.Daemon.Sdk;

internal static class ModelMapper
{
    // The `cachedVariantIds` argument is the authoritative real-time set of
    // cached variant ids (sourced from `ICatalog.GetCachedModelsAsync`). When
    // supplied it overrides the snapshot `ModelInfo.Cached` flag, which the
    // SDK refreshes only every ~6 hours and can therefore go stale after the
    // user runs `cache remove` / `model download`. Tests and legacy paths may
    // still pass `null` to fall back to the snapshot.

    public static ModelListItem ToListItem(
        IModel model,
        IReadOnlySet<string>? cachedVariantIds = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var info = model.Info;
        return new ModelListItem
        {
            Alias = model.Alias,
            Id = model.Id,
            DisplayName = info.DisplayName ?? info.Name ?? model.Id,
            Type = Classify(info),
            Device = MapDevice(info.Runtime?.DeviceType),
            ExecutionProvider = info.Runtime?.ExecutionProvider,
            FileSizeMb = info.FileSizeMb,
            // List-display semantics: "at least one variant present on disk".
            // Mirrors the user's mental model when scanning `model list`.
            Cached = IsAnyVariantCached(model, cachedVariantIds, fallback: info.Cached),
            License = info.License,
            SupportsToolCalling = info.SupportsToolCalling,
        };
    }

    public static async Task<ModelListItem> ToListItemAsync(
        IModel model,
        bool includeCachePath,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? cachedVariantIds = null,
        ILogger? logger = null)
    {
        var item = ToListItem(model, cachedVariantIds);
        var selectedCached = cachedVariantIds is null
            ? model.Info.Cached
            : cachedVariantIds.Contains(model.Id);
        if (!includeCachePath || !selectedCached)
        {
            return item;
        }

        return WithCachePath(item, await TryGetPathAsync(model, logger, cancellationToken).ConfigureAwait(false));
    }

    public static ModelDetail ToDetail(
        IModel model,
        IReadOnlySet<string>? cachedVariantIds = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var info = model.Info;
        var variants = model.Variants is { Count: > 0 } v
            ? v.Select(variant => ToVariant(variant, cachedVariantIds)).ToArray()
            : Array.Empty<ModelVariantInfo>();

        return new ModelDetail
        {
            Alias = model.Alias,
            Id = model.Id,
            DisplayName = info.DisplayName ?? info.Name ?? model.Id,
            Type = Classify(info),
            Device = MapDevice(info.Runtime?.DeviceType),
            Publisher = info.Publisher,
            License = info.License,
            Capabilities = info.Capabilities,
            FileSizeMb = info.FileSizeMb,
            ContextLength = info.ContextLength,
            SupportsToolCalling = info.SupportsToolCalling,
            // Operation-targeting semantics: `model.Id` is the SDK-selected
            // variant for download / load / chat. Use
            // exact-variant membership so callers like `model load <alias>` can
            // correctly skip download only when that variant is on disk.
            Cached = cachedVariantIds is null
                ? info.Cached
                : cachedVariantIds.Contains(model.Id),
            Variants = variants,
        };
    }

    public static ModelVariantInfo ToVariant(IModel variant, IReadOnlySet<string>? cachedVariantIds = null)
    {
        ArgumentNullException.ThrowIfNull(variant);
        var info = variant.Info;
        return new ModelVariantInfo
        {
            Id = variant.Id,
            DisplayName = info.DisplayName ?? info.Name ?? variant.Id,
            Device = MapDevice(info.Runtime?.DeviceType),
            ExecutionProvider = info.Runtime?.ExecutionProvider,
            FileSizeMb = info.FileSizeMb,
            Cached = cachedVariantIds is null
                ? info.Cached
                : cachedVariantIds.Contains(variant.Id),
        };
    }

    public static async Task<IReadOnlyList<ModelVariantRow>> ToVariantRowsAsync(
        IModel model,
        bool includeCachePath,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? cachedVariantIds = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(model);

        var rows = new List<ModelVariantRow>();
        var parentInfo = model.Info;
        var parentType = Classify(parentInfo);
        var parentLicense = parentInfo.License;

        if (model.Variants is { Count: > 0 } variants)
        {
            foreach (var variant in variants)
            {
                var info = variant.Info;
                var cached = cachedVariantIds is null
                    ? info.Cached
                    : cachedVariantIds.Contains(variant.Id);
                rows.Add(new ModelVariantRow
                {
                    Alias = model.Alias,
                    VariantName = info.DisplayName ?? info.Name ?? variant.Id,
                    VariantId = variant.Id,
                    Type = parentType,
                    Device = MapDevice(info.Runtime?.DeviceType),
                    ExecutionProvider = info.Runtime?.ExecutionProvider,
                    FileSizeMb = info.FileSizeMb,
                    Cached = cached,
                    CachePath = includeCachePath && cached
                        ? await TryGetPathAsync(variant, logger, cancellationToken).ConfigureAwait(false)
                        : null,
                    License = parentLicense,
                });
            }
            return rows;
        }

        var parentCached = cachedVariantIds is null
            ? parentInfo.Cached
            : cachedVariantIds.Contains(model.Id);
        rows.Add(new ModelVariantRow
        {
            Alias = model.Alias,
            VariantName = parentInfo.DisplayName ?? parentInfo.Name ?? model.Id,
            VariantId = model.Id,
            Type = parentType,
            Device = MapDevice(parentInfo.Runtime?.DeviceType),
            ExecutionProvider = parentInfo.Runtime?.ExecutionProvider,
            FileSizeMb = parentInfo.FileSizeMb,
            Cached = parentCached,
            CachePath = includeCachePath && parentCached
                ? await TryGetPathAsync(model, logger, cancellationToken).ConfigureAwait(false)
                : null,
            License = parentLicense,
        });
        return rows;
    }

    internal static async Task<string?> TryGetPathAsync(
        IModel model,
        ILogger? logger,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await model.GetPathAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (FoundryLocalException exception) when (
            !cancellationToken.IsCancellationRequested &&
            !IsCancellation(exception))
        {
            // A path is optional display metadata, not evidence that a model
            // operation succeeded or that catalog cache membership changed.
            logger?.LogWarning(
                exception,
                "Could not resolve the path for model {ModelId}; returning metadata without a path. " +
                "Check the model files or local registration. SDK diagnostic: {Diagnostic}",
                model.Id,
                exception.Message);
            return null;
        }
    }

    private static bool IsCancellation(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException or
                FoundryLocalException { ErrorCode: FoundryLocalErrorCode.OperationCancelled })
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsAnyVariantCached(
        IModel model,
        IReadOnlySet<string>? cachedVariantIds,
        bool fallback)
    {
        if (cachedVariantIds is null)
        {
            return fallback;
        }

        if (cachedVariantIds.Contains(model.Id))
        {
            return true;
        }

        if (model.Variants is { Count: > 0 } variants)
        {
            foreach (var variant in variants)
            {
                if (cachedVariantIds.Contains(variant.Id))
                {
                    return true;
                }
            }
            return false;
        }

        return false;
    }

    private static ModelListItem WithCachePath(ModelListItem item, string? cachePath) => new()
    {
        Alias = item.Alias,
        Id = item.Id,
        DisplayName = item.DisplayName,
        Type = item.Type,
        Device = item.Device,
        ExecutionProvider = item.ExecutionProvider,
        FileSizeMb = item.FileSizeMb,
        Cached = item.Cached,
        Loaded = item.Loaded,
        CachePath = cachePath,
        License = item.License,
        SupportsToolCalling = item.SupportsToolCalling,
    };

    public static ModelType ClassifyTask(string? task)
        => ClassifyTypeValue(task);

    internal static ModelType Classify(ModelInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);

        var fromTask = ClassifyTypeValue(info.Task);
        if (fromTask != ModelType.Unknown)
        {
            return fromTask;
        }

        var fromSdkModelType = ClassifyTypeValue(info.ModelType);
        if (fromSdkModelType != ModelType.Unknown)
        {
            return fromSdkModelType;
        }

        return ClassifyModalities(info.InputModalities, info.OutputModalities);
    }

    private static ModelType ClassifyTypeValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return ModelType.Unknown;
        }

        return NormalizeTypeValue(value) switch
        {
            "chat"
                or "chatcompletion"
                or "coding"
                or "conversational"
                or "language"
                or "llm"
                or "slm"
                or "textgeneration" => ModelType.Chat,
            "asr"
                or "automaticspeechrecognition"
                or "speech"
                or "speechrecognition" => ModelType.Speech,
            "embedding"
                or "embeddings"
                or "featureextraction"
                or "sentencesimilarity"
                or "textembedding"
                or "textembeddings" => ModelType.Embedding,
            "ranking" => ModelType.Ranking,
            "decision" => ModelType.Decision,
            "audiolanguage"
                or "imagetexttotext"
                or "multimodal"
                or "speechlanguage"
                or "visionlanguage"
                or "visionlanguagechat"
                or "visionlanguagemodel"
                or "visionspeechlanguage"
                or "visionspeechlanguagemodel"
                or "visuallanguage"
                or "visuallanguagemodel"
                or "visualquestionanswering"
                or "vlm"
                or "vslm" => ModelType.Multimodal,
            _ => ModelType.Unknown,
        };
    }

    private static ModelType ClassifyModalities(string? inputModalities, string? outputModalities)
    {
        var inputs = SplitModalities(inputModalities);
        var outputs = SplitModalities(outputModalities);
        var all = inputs.Concat(outputs).ToArray();

        var hasImage = all.Any(IsImageModality);
        var hasAudio = all.Any(IsAudioModality);
        var hasText = all.Any(IsTextModality);

        if (hasImage && (hasText || hasAudio))
        {
            return ModelType.Multimodal;
        }

        if (hasAudio && outputs.Any(IsTextModality))
        {
            return ModelType.Speech;
        }

        return ModelType.Unknown;
    }

    private static string NormalizeTypeValue(string value)
    {
        Span<char> buffer = stackalloc char[value.Length];
        var length = 0;
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer[length++] = char.ToLowerInvariant(ch);
            }
        }

        return new string(buffer[..length]);
    }

    private static IReadOnlyList<string> SplitModalities(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Array.Empty<string>();
        }

        var result = new List<string>();
        Span<char> buffer = stackalloc char[value.Length];
        var length = 0;
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer[length++] = char.ToLowerInvariant(ch);
                continue;
            }

            AddToken(result, buffer[..length]);
            length = 0;
        }

        AddToken(result, buffer[..length]);
        return result;
    }

    private static void AddToken(List<string> result, ReadOnlySpan<char> token)
    {
        if (token.Length > 0)
        {
            result.Add(new string(token));
        }
    }

    private static bool IsImageModality(string modality) =>
        modality is "image" or "images" or "vision" or "visual" or "video";

    private static bool IsAudioModality(string modality) =>
        modality is "audio" or "speech";

    private static bool IsTextModality(string modality) =>
        modality is "language" or "text" or "texts";

    private static DeviceKind MapDevice(SdkDeviceType? device) => device switch
    {
        SdkDeviceType.CPU => DeviceKind.Cpu,
        SdkDeviceType.GPU => DeviceKind.Gpu,
        SdkDeviceType.NPU => DeviceKind.Npu,
        _ => DeviceKind.Unknown,
    };
}
