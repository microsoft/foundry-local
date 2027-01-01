// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Sdk;
using Microsoft.AI.Foundry.Local;
using NSubstitute;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class ModelMapperTests
{
    [Theory]
    [InlineData("chat-completion")]
    [InlineData("coding")]
    [InlineData(" Coding ")]
    public void Classify_ChatTasks_TakePrecedenceOverModelTypeFallback(string task)
    {
        var info = Info(task: task, modelType: "VLM");

        Assert.Equal(ModelType.Chat, ModelMapper.ClassifyTask(task));
        Assert.Equal(ModelType.Chat, ModelMapper.Classify(info));
    }

    [Theory]
    [InlineData("feature-extraction")]
    [InlineData("sentence-similarity")]
    [InlineData("text-embedding")]
    [InlineData("text-embeddings")]
    [InlineData("embedding")]
    [InlineData("embeddings")]
    [InlineData(" Embeddings ")]
    public void ClassifyTask_EmbeddingTasks_ReturnsEmbedding(string task)
    {
        Assert.Equal(ModelType.Embedding, ModelMapper.ClassifyTask(task));
    }

    [Theory]
    [InlineData("ranking", ModelType.Ranking)]
    [InlineData("decision", ModelType.Decision)]
    public void ClassifyTask_PredictiveTasks_ReturnExpectedType(string task, ModelType expected)
    {
        Assert.Equal(expected, ModelMapper.ClassifyTask(task));
    }

    [Theory]
    [InlineData("text-ranking")]
    [InlineData("typed-decision")]
    public void ClassifyTask_LegacyPredictiveTasks_ReturnUnknown(string task)
    {
        Assert.Equal(ModelType.Unknown, ModelMapper.ClassifyTask(task));
    }

    [Theory]
    [InlineData("vision-speech-language")]
    [InlineData("vision-language")]
    [InlineData("visual-language")]
    [InlineData("audio-language")]
    [InlineData("speech-language")]
    [InlineData("image-text-to-text")]
    [InlineData("visual-question-answering")]
    [InlineData(" Vision-Speech-Language ")]
    public void ClassifyTask_MultimodalLanguageTasks_ReturnsMultimodal(string task)
    {
        Assert.Equal(ModelType.Multimodal, ModelMapper.ClassifyTask(task));
    }

    [Theory]
    [InlineData("VSLM")]
    [InlineData("VLM")]
    [InlineData("VisionSpeechLanguageModel")]
    [InlineData("vision_language_model")]
    [InlineData("multimodal")]
    public void Classify_ModelTypeFallback_ReturnsMultimodal(string sdkModelType)
    {
        var info = Info(task: string.Empty, modelType: sdkModelType);

        Assert.Equal(ModelType.Multimodal, ModelMapper.Classify(info));
    }

    [Fact]
    public void Classify_ModelTypeFallback_ReturnsChatForLanguageModels()
    {
        var info = Info(task: string.Empty, modelType: "SLM");

        Assert.Equal(ModelType.Chat, ModelMapper.Classify(info));
    }

    [Fact]
    public void Classify_ModalityFallback_ReturnsMultimodalForVisionSpeechLanguageModels()
    {
        var info = Info(
            task: string.Empty,
            modelType: string.Empty,
            inputModalities: "text, image, audio",
            outputModalities: "text");

        Assert.Equal(ModelType.Multimodal, ModelMapper.Classify(info));
    }

    [Fact]
    public void Classify_ModalityFallback_ReturnsSpeechForAudioToTextModels()
    {
        var info = Info(
            task: string.Empty,
            modelType: string.Empty,
            inputModalities: "audio",
            outputModalities: "text");

        Assert.Equal(ModelType.Speech, ModelMapper.Classify(info));
    }

    [Fact]
    public void ToListItem_WithCachedSet_AnyVariantPresent_ReturnsCachedTrue()
    {
        // Snapshot says "not cached" but the real-time set knows otherwise:
        // the authoritative set must win (regression for "model list shows
        // stale cached state after `cache remove` or fresh download").
        var v1 = StubVariant("model:v1", cached: false);
        var v2 = StubVariant("model:v2", cached: false);
        var parent = StubParent("alias", "model:v1", cached: false, v1, v2);
        var cached = Set("model:v2");

        var item = ModelMapper.ToListItem(parent, cached);

        Assert.True(item.Cached);
    }

    [Fact]
    public void ToListItem_WithCachedSelectedVariantOutsideVariants_ReturnsCachedTrue()
    {
        var selected = StubVariant("model:selected", cached: false);
        var sibling = StubVariant("model:sibling", cached: false);
        var parent = StubParentWithVariants("alias", selected, sibling);

        var item = ModelMapper.ToListItem(parent, cachedVariantIds: Set(selected.Id));

        Assert.True(item.Cached);
    }

    [Fact]
    public void ToListItem_WithCachedSet_NoVariantPresent_OverridesStaleTrue()
    {
        // Snapshot says cached, set says not — the set is the source of truth.
        var v1 = StubVariant("model:v1", cached: true);
        var parent = StubParent("alias", "model:v1", cached: true, v1);
        var cached = Set(/* empty */);

        var item = ModelMapper.ToListItem(parent, cached);

        Assert.False(item.Cached);
    }

    [Fact]
    public void ToListItem_NullCachedSet_FallsBackToSnapshot()
    {
        var v1 = StubVariant("model:v1", cached: true);
        var parent = StubParent("alias", "model:v1", cached: true, v1);

        var item = ModelMapper.ToListItem(parent, cachedVariantIds: null);

        Assert.True(item.Cached);
    }

    [Fact]
    public void ToDetail_ParentCached_UsesSelectedVariantMembership_NotAny()
    {
        // For operation flows (`model load <alias>` skip-download), the
        // detail must report Cached only when the SELECTED variant (the one
        // we'd actually load) is on disk — not when some unrelated variant
        // happens to be cached.
        var v1 = StubVariant("model:cuda", cached: false);
        var v2 = StubVariant("model:cpu", cached: false);
        var parent = StubParent("alias", selectedId: "model:cpu", cached: false, v1, v2);
        var cached = Set("model:cuda");

        var detail = ModelMapper.ToDetail(parent, cached);

        Assert.False(detail.Cached);
        Assert.Equal("model:cuda", Assert.Single(detail.Variants, v => v.Cached).Id);
    }

    [Fact]
    public void ToVariant_UsesVariantIdMembership()
    {
        var v = StubVariant("model:cuda", cached: false);
        var cached = Set("model:cuda");

        var dto = ModelMapper.ToVariant(v, cached);

        Assert.True(dto.Cached);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ToListItem_SdkSelectedCpu_ProjectsParentInfoEvenWithGpuSibling(bool selectedOutsideVariants)
    {
        var cpu = StubVariant(MakeInfo("model:cpu", cached: true) with
        {
            DisplayName = "SDK selected CPU",
            Task = "embedding",
            FileSizeMb = 512,
            License = "MIT",
            SupportsToolCalling = false,
            Runtime = new Runtime { DeviceType = DeviceType.CPU, ExecutionProvider = "CPUExecutionProvider" },
        });
        var webgpu = StubVariant(MakeInfo("model:webgpu", cached: false) with
        {
            DisplayName = "WebGPU",
            Task = "chat",
            Runtime = new Runtime { DeviceType = DeviceType.GPU, ExecutionProvider = "WebGpuExecutionProvider" },
        });
        var parent = StubParentWithVariants("alias", cpu, selectedOutsideVariants ? [webgpu] : [cpu, webgpu]);

        var item = ModelMapper.ToListItem(parent, cachedVariantIds: Set("model:cpu"));

        Assert.Equal("alias", item.Alias);
        Assert.Equal("model:cpu", item.Id);
        Assert.Equal("SDK selected CPU", item.DisplayName);
        Assert.Equal(ModelType.Embedding, item.Type);
        Assert.Equal(DeviceKind.Cpu, item.Device);
        Assert.Equal("CPUExecutionProvider", item.ExecutionProvider);
        Assert.Equal(512, item.FileSizeMb);
        Assert.Equal("MIT", item.License);
        Assert.False(item.SupportsToolCalling);
        Assert.True(item.Cached);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ToDetail_SdkSelectedCpu_ProjectsParentInfoAndPreservesVariants(bool selectedOutsideVariants)
    {
        var cpu = StubVariant(MakeInfo("model:cpu", cached: true) with
        {
            DisplayName = "CPU",
            Task = "embedding",
            Publisher = "CPU Publisher",
            Capabilities = "cpu",
            ContextLength = 512,
            SupportsToolCalling = false,
            Runtime = new Runtime { DeviceType = DeviceType.CPU, ExecutionProvider = "CPUExecutionProvider" },
        });
        var webgpu = StubVariant(MakeInfo("model:webgpu", cached: false) with
        {
            DisplayName = "WebGPU",
            Task = "chat",
            Publisher = "WebGPU Publisher",
            Capabilities = "webgpu",
            ContextLength = 2048,
            SupportsToolCalling = true,
            Runtime = new Runtime { DeviceType = DeviceType.GPU, ExecutionProvider = "WebGpuExecutionProvider" },
        });
        var parent = StubParentWithVariants("alias", cpu, selectedOutsideVariants ? [webgpu] : [cpu, webgpu]);

        var detail = ModelMapper.ToDetail(parent, cachedVariantIds: Set("model:cpu"));

        Assert.Equal("alias", detail.Alias);
        Assert.Equal("model:cpu", detail.Id);
        Assert.Equal("CPU", detail.DisplayName);
        Assert.Equal(ModelType.Embedding, detail.Type);
        Assert.Equal(DeviceKind.Cpu, detail.Device);
        Assert.Equal("CPU Publisher", detail.Publisher);
        Assert.Equal("cpu", detail.Capabilities);
        Assert.Equal(512, detail.ContextLength);
        Assert.False(detail.SupportsToolCalling);
        Assert.True(detail.Cached);
        Assert.Equal(selectedOutsideVariants ? ["model:webgpu"] : new[] { "model:cpu", "model:webgpu" },
            detail.Variants.Select(variant => variant.Id));
        var gpu = Assert.Single(detail.Variants, variant => variant.Id == "model:webgpu");
        Assert.Equal("WebGpuExecutionProvider", gpu.ExecutionProvider);
        Assert.False(gpu.Cached);
    }

    [Fact]
    public async Task ToListItemAsync_WithCachePath_PreservesExecutionProvider()
    {
        var model = StubVariant(MakeInfo("model:webgpu", cached: true) with
        {
            Runtime = new Runtime { DeviceType = DeviceType.GPU, ExecutionProvider = "WebGpuExecutionProvider" },
        });
        model.GetPathAsync(Arg.Any<CancellationToken>()).Returns("/cache/model.onnx");

        var item = await ModelMapper.ToListItemAsync(
            model,
            includeCachePath: true,
            CancellationToken.None,
            cachedVariantIds: Set("model:webgpu"));

        Assert.Equal("WebGpuExecutionProvider", item.ExecutionProvider);
        Assert.Equal("/cache/model.onnx", item.CachePath);
    }

    private static IModel StubVariant(string id, bool cached)
        => StubVariant(MakeInfo(id, cached));

    private static IModel StubVariant(ModelInfo info)
    {
        var model = Substitute.For<IModel>();
        model.Id.Returns(info.Id);
        model.Alias.Returns("alias");
        model.Info.Returns(info);
        model.Variants.Returns([model]);
        return model;
    }

    private static IModel StubParent(string alias, string selectedId, bool cached, params IModel[] variants)
    {
        var info = MakeInfo(selectedId, cached);
        var parent = Substitute.For<IModel>();
        parent.Id.Returns(selectedId);
        parent.Alias.Returns(alias);
        parent.Info.Returns(info);
        parent.Variants.Returns(variants);
        return parent;
    }

    private static IModel StubParentWithVariants(string alias, IModel selected, params IModel[] variants)
    {
        // Capture the selected variant's members into locals before configuring
        // the parent — NSubstitute's Returns() misroutes if a substitute call
        // (selected.Info) is evaluated as the argument.
        var selectedId = selected.Id;
        var selectedInfo = selected.Info;
        var parent = Substitute.For<IModel>();
        parent.Id.Returns(selectedId);
        parent.Alias.Returns(alias);
        parent.Info.Returns(selectedInfo);
        parent.Variants.Returns(variants);
        return parent;
    }

    private static IReadOnlySet<string> Set(params string[] ids) =>
        new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);

    private static ModelInfo MakeInfo(string id, bool cached) => new()
    {
        Id = id,
        Name = id,
        Alias = "alias",
        ProviderType = "provider",
        Uri = "uri",
        Task = string.Empty,
        ModelType = string.Empty,
        Cached = cached,
    };

    private static ModelInfo Info(
        string task,
        string modelType,
        string? inputModalities = null,
        string? outputModalities = null) => new()
        {
            Id = "id",
            Name = "name",
            Alias = "alias",
            ProviderType = "provider",
            Uri = "uri",
            Task = task,
            ModelType = modelType,
            InputModalities = inputModalities,
            OutputModalities = outputModalities,
        };
}
