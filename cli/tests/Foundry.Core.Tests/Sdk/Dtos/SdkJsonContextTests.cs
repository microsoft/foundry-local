// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Tests.Sdk.Dtos;

/// <summary>
/// Roundtrip tests for SDK DTOs through the source-generated
/// <see cref="SdkJsonContext"/>. Catches accidental [JsonIgnore] additions,
/// missing JsonSerializable entries, or enum casing regressions.
/// </summary>
public sealed class SdkJsonContextTests
{
    [Fact]
    public void ModelListItem_Roundtrips()
    {
        var original = new ModelListItem
        {
            Alias = "phi-4-mini",
            Id = "phi-4-mini-cuda-fp16",
            DisplayName = "Phi-4 Mini",
            Type = ModelType.Chat,
            Device = DeviceKind.Gpu,
            FileSizeMb = 2048,
            Cached = true,
        };

        var json = JsonSerializer.Serialize(original, SdkJsonContext.Default.ModelListItem);
        var roundTripped = JsonSerializer.Deserialize(json, SdkJsonContext.Default.ModelListItem)!;

        Assert.Equal(original.Alias, roundTripped.Alias);
        Assert.Equal(original.Id, roundTripped.Id);
        Assert.Equal(original.DisplayName, roundTripped.DisplayName);
        Assert.Equal(original.Type, roundTripped.Type);
        Assert.Equal(original.Device, roundTripped.Device);
        Assert.Equal(original.FileSizeMb, roundTripped.FileSizeMb);
        Assert.Equal(original.Cached, roundTripped.Cached);
    }

    [Fact]
    public void ModelDetail_Roundtrips_With_Variants()
    {
        var original = new ModelDetail
        {
            Alias = "whisper",
            Id = "whisper-v3",
            DisplayName = "Whisper v3",
            Type = ModelType.Speech,
            Device = DeviceKind.Cpu,
            Publisher = "OpenAI",
            License = "MIT",
            Capabilities = "transcription",
            FileSizeMb = 1500,
            ContextLength = 32768,
            SupportsToolCalling = false,
            Cached = false,
            Variants = new[]
            {
                new ModelVariantInfo
                {
                    Id = "whisper-v3-cpu",
                    DisplayName = "Whisper v3 (CPU)",
                    Device = DeviceKind.Cpu,
                    ExecutionProvider = "CpuExecutionProvider",
                    FileSizeMb = 1500,
                    Cached = false,
                },
            },
        };

        var json = JsonSerializer.Serialize(original, SdkJsonContext.Default.ModelDetail);
        var roundTripped = JsonSerializer.Deserialize(json, SdkJsonContext.Default.ModelDetail)!;

        Assert.Equal(original.Alias, roundTripped.Alias);
        Assert.Equal(original.Type, roundTripped.Type);
        Assert.Equal(original.ContextLength, roundTripped.ContextLength);
        Assert.Single(roundTripped.Variants);
        Assert.Equal("whisper-v3-cpu", roundTripped.Variants[0].Id);
        Assert.Equal("CpuExecutionProvider", roundTripped.Variants[0].ExecutionProvider);
    }

    [Fact]
    public void Enums_Serialize_As_Strings()
    {
        var item = new ModelListItem
        {
            Alias = "a",
            Id = "b",
            DisplayName = "c",
            Type = ModelType.Embedding,
            Device = DeviceKind.Npu,
        };

        var json = JsonSerializer.Serialize(item, SdkJsonContext.Default.ModelListItem);

        Assert.Contains("\"Embedding\"", json);
        Assert.Contains("\"Npu\"", json);
    }

    [Fact]
    public void Null_Properties_Are_Omitted()
    {
        var item = new ModelListItem
        {
            Alias = "a",
            Id = "b",
            DisplayName = "c",
            FileSizeMb = null,
        };

        var json = JsonSerializer.Serialize(item, SdkJsonContext.Default.ModelListItem);

        Assert.DoesNotContain("FileSizeMb", json);
    }

    [Fact]
    public void ChatMessage_Roundtrips()
    {
        var original = new ChatMessage { Role = ChatRole.Assistant, Content = "hello" };
        var json = JsonSerializer.Serialize(original, SdkJsonContext.Default.ChatMessage);
        var roundTripped = JsonSerializer.Deserialize(json, SdkJsonContext.Default.ChatMessage)!;

        Assert.Equal(ChatRole.Assistant, roundTripped.Role);
        Assert.Equal("hello", roundTripped.Content);
    }

    [Fact]
    public void ServerStatus_Roundtrips()
    {
        var original = new ServerStatus
        {
            Running = true,
            Urls = new[] { "http://localhost:5273", "http://127.0.0.1:5273" },
        };

        var json = JsonSerializer.Serialize(original, SdkJsonContext.Default.ServerStatus);
        var roundTripped = JsonSerializer.Deserialize(json, SdkJsonContext.Default.ServerStatus)!;

        Assert.True(roundTripped.Running);
        Assert.Equal(2, roundTripped.Urls.Count);
    }
}
