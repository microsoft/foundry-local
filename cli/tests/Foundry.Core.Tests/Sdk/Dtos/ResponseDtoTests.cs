// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Tests.Sdk.Dtos;

[Trait("Category", "Unit")]
public class ResponseDtoTests
{
    // ---- ResponseChunk -------------------------------------------------

    [Fact]
    public void ResponseChunk_Default_HasEmptyContentDelta()
    {
        var sut = new ResponseChunk();
        Assert.Equal(string.Empty, sut.ContentDelta);
    }

    [Fact]
    public void ResponseChunk_ContentDelta_NullViaJson_BecomesEmptyString()
    {
        var sut = JsonSerializer.Deserialize("{}", SdkJsonContext.Default.ResponseChunk);
        Assert.NotNull(sut);
        Assert.Equal(string.Empty, sut!.ContentDelta);
    }

    [Fact]
    public void ResponseChunk_TerminalShape_Roundtrips()
    {
        var original = new ResponseChunk
        {
            ContentDelta = "",
            FinishReason = "stop",
            ResponseId = "resp_abc",
            InputTokens = 12,
            OutputTokens = 7,
            TotalTokens = 19,
        };

        var json = JsonSerializer.Serialize(original, SdkJsonContext.Default.ResponseChunk);
        var roundtripped = JsonSerializer.Deserialize(json, SdkJsonContext.Default.ResponseChunk)!;

        Assert.Equal("stop", roundtripped.FinishReason);
        Assert.Equal("resp_abc", roundtripped.ResponseId);
        Assert.Equal(12, roundtripped.InputTokens);
        Assert.Equal(7, roundtripped.OutputTokens);
        Assert.Equal(19, roundtripped.TotalTokens);
    }

    [Fact]
    public void ResponseChunk_Refusal_Roundtrips()
    {
        var original = new ResponseChunk { Refusal = "I can't help with that." };
        var json = JsonSerializer.Serialize(original, SdkJsonContext.Default.ResponseChunk);
        var roundtripped = JsonSerializer.Deserialize(json, SdkJsonContext.Default.ResponseChunk)!;

        Assert.Equal("I can't help with that.", roundtripped.Refusal);
    }

    // ---- ResponseInputItem --------------------------------------------

    [Fact]
    public void ResponseInputItem_Text_Roundtrips()
    {
        var original = new ResponseInputItem
        {
            Kind = ResponseInputItemKind.Text,
            Text = "describe this image",
        };

        var json = JsonSerializer.Serialize(original, SdkJsonContext.Default.ResponseInputItem);
        var roundtripped = JsonSerializer.Deserialize(json, SdkJsonContext.Default.ResponseInputItem)!;

        Assert.Equal(ResponseInputItemKind.Text, roundtripped.Kind);
        Assert.Equal("describe this image", roundtripped.Text);
        Assert.Null(roundtripped.ImageMimeType);
        Assert.Null(roundtripped.ImageBase64);
    }

    [Fact]
    public void ResponseInputItem_ImageBase64_Roundtrips()
    {
        var original = new ResponseInputItem
        {
            Kind = ResponseInputItemKind.ImageBase64,
            ImageMimeType = "image/png",
            ImageBase64 = "iVBORw0KGgo=",
        };

        var json = JsonSerializer.Serialize(original, SdkJsonContext.Default.ResponseInputItem);
        var roundtripped = JsonSerializer.Deserialize(json, SdkJsonContext.Default.ResponseInputItem)!;

        Assert.Equal(ResponseInputItemKind.ImageBase64, roundtripped.Kind);
        Assert.Equal("image/png", roundtripped.ImageMimeType);
        Assert.Equal("iVBORw0KGgo=", roundtripped.ImageBase64);
        Assert.Null(roundtripped.Text);
    }

    [Fact]
    public void ResponseInputItem_KindSerializesAsString()
    {
        var item = new ResponseInputItem { Kind = ResponseInputItemKind.ImageBase64 };
        var json = JsonSerializer.Serialize(item, SdkJsonContext.Default.ResponseInputItem);
        Assert.Contains("\"ImageBase64\"", json);
    }

    // ---- ResponseInputTurn --------------------------------------------

    [Fact]
    public void ResponseInputTurn_MixedItems_Roundtrips()
    {
        var original = new ResponseInputTurn
        {
            Role = ChatRole.User,
            Items = new[]
            {
                new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "What is this?" },
                new ResponseInputItem
                {
                    Kind = ResponseInputItemKind.ImageBase64,
                    ImageMimeType = "image/jpeg",
                    ImageBase64 = "/9j/AA==",
                },
            },
        };

        var json = JsonSerializer.Serialize(original, SdkJsonContext.Default.ResponseInputTurn);
        var roundtripped = JsonSerializer.Deserialize(json, SdkJsonContext.Default.ResponseInputTurn)!;

        Assert.Equal(ChatRole.User, roundtripped.Role);
        Assert.Equal(2, roundtripped.Items.Count);
        Assert.Equal(ResponseInputItemKind.Text, roundtripped.Items[0].Kind);
        Assert.Equal("What is this?", roundtripped.Items[0].Text);
        Assert.Equal(ResponseInputItemKind.ImageBase64, roundtripped.Items[1].Kind);
        Assert.Equal("image/jpeg", roundtripped.Items[1].ImageMimeType);
        Assert.Equal("/9j/AA==", roundtripped.Items[1].ImageBase64);
    }

    [Fact]
    public void ResponseInputTurn_List_Roundtrips()
    {
        var original = new List<ResponseInputTurn>
        {
            new()
            {
                Role = ChatRole.System,
                Items = new[] { new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "You are helpful." } },
            },
            new()
            {
                Role = ChatRole.User,
                Items = new[] { new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "hi" } },
            },
        };

        var json = JsonSerializer.Serialize<IReadOnlyList<ResponseInputTurn>>(original, SdkJsonContext.Default.IReadOnlyListResponseInputTurn);
        var roundtripped = JsonSerializer.Deserialize(json, SdkJsonContext.Default.IReadOnlyListResponseInputTurn)!;

        Assert.Equal(2, roundtripped.Count);
        Assert.Equal(ChatRole.System, roundtripped[0].Role);
        Assert.Equal(ChatRole.User, roundtripped[1].Role);
    }
}
