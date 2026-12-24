// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Tests.Sdk.Dtos;

[Trait("Category", "Unit")]
public class ChatResponseTests
{
    [Fact]
    public void DefaultConstructor_HasEmptyContentDelta()
    {
        var sut = new ChatResponse();
        Assert.Equal(string.Empty, sut.ContentDelta);
    }

    [Fact]
    public void ContentDelta_NullViaJson_BecomesEmptyString()
    {
        // Source-gen JSON deserialization under Native AOT can skip property
        // initializers when the JSON omits a property. The ContentDelta
        // null-coalescing accessor protects every consumer that does
        // chunk.ContentDelta.Length / .Append(...) from NullReferenceException.
        var sut = JsonSerializer.Deserialize("{}", SdkJsonContext.Default.ChatResponse);
        Assert.NotNull(sut);
        Assert.Equal(string.Empty, sut!.ContentDelta);
    }

    [Fact]
    public void ContentDelta_ExplicitNullInJson_BecomesEmptyString()
    {
        var sut = JsonSerializer.Deserialize("{\"ContentDelta\":null}", SdkJsonContext.Default.ChatResponse);
        Assert.NotNull(sut);
        Assert.Equal(string.Empty, sut!.ContentDelta);
    }

    [Fact]
    public void ContentDelta_RoundTripsValueWhenSet()
    {
        var original = new ChatResponse { ContentDelta = "hello world", FinishReason = "stop" };
        var json = JsonSerializer.Serialize(original, SdkJsonContext.Default.ChatResponse);
        var roundtripped = JsonSerializer.Deserialize(json, SdkJsonContext.Default.ChatResponse);

        Assert.NotNull(roundtripped);
        Assert.Equal("hello world", roundtripped!.ContentDelta);
        Assert.Equal("stop", roundtripped.FinishReason);
    }
}
