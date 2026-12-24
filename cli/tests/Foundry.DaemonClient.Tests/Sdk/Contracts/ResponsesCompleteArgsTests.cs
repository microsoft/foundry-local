// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Sdk;

namespace Foundry.DaemonClient.Tests.Sdk.Contracts;

[Trait("Category", "Unit")]
public class ResponsesCompleteArgsTests
{
    [Fact]
    public void UsesSnakeCasePropertyNames()
    {
        var args = new ResponsesCompleteArgs(
            AliasOrId: "phi-vision",
            Input: new[]
            {
                new ResponseInputTurn
                {
                    Role = ChatRole.User,
                    Items = new[] { new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "hi" } },
                },
            },
            PreviousResponseId: "resp_prior",
            Options: new ChatCompletionOptions { MaxTokens = 256 });

        var json = JsonSerializer.Serialize(args, IpcDtosJsonContext.Default.ResponsesCompleteArgs);

        Assert.Contains("\"alias_or_id\"", json);
        Assert.Contains("\"input\"", json);
        Assert.Contains("\"previous_response_id\"", json);
        Assert.Contains("\"options\"", json);
    }

    [Fact]
    public void Roundtrips_WithNullPreviousResponseId()
    {
        var args = new ResponsesCompleteArgs(
            AliasOrId: "phi-vision",
            Input: new[]
            {
                new ResponseInputTurn
                {
                    Role = ChatRole.User,
                    Items = new[] { new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "hi" } },
                },
            },
            PreviousResponseId: null,
            Options: null);

        var json = JsonSerializer.Serialize(args, IpcDtosJsonContext.Default.ResponsesCompleteArgs);
        var roundtripped = JsonSerializer.Deserialize(json, IpcDtosJsonContext.Default.ResponsesCompleteArgs)!;

        Assert.Equal("phi-vision", roundtripped.AliasOrId);
        Assert.Null(roundtripped.PreviousResponseId);
        Assert.Null(roundtripped.Options);
        Assert.Single(roundtripped.Input);
        Assert.Equal(ChatRole.User, roundtripped.Input[0].Role);
    }

    [Fact]
    public void DeleteArgs_UseSnakeCaseAndRoundtrip()
    {
        var args = new ResponsesDeleteArgs("resp_root");

        var json = JsonSerializer.Serialize(args, IpcDtosJsonContext.Default.ResponsesDeleteArgs);
        var roundtripped = JsonSerializer.Deserialize(
            json,
            IpcDtosJsonContext.Default.ResponsesDeleteArgs);

        Assert.Equal("{\"response_id\":\"resp_root\"}", json);
        Assert.Equal("resp_root", roundtripped!.ResponseId);
        Assert.Null(roundtripped.CatalogName);
    }

    [Fact]
    public void DeleteArgs_LocalCatalog_UsesSnakeCaseAndRoundtrips()
    {
        var args = new ResponsesDeleteArgs("resp_root", "local");

        var json = JsonSerializer.Serialize(args, IpcDtosJsonContext.Default.ResponsesDeleteArgs);
        var roundtripped = JsonSerializer.Deserialize(json, IpcDtosJsonContext.Default.ResponsesDeleteArgs);

        using var document = JsonDocument.Parse(json);
        Assert.Equal("local", document.RootElement.GetProperty("catalog_name").GetString());
        Assert.Equal("resp_root", roundtripped!.ResponseId);
        Assert.Equal("local", roundtripped.CatalogName);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"response_id\":\"resp_root\"}")]
    public void DeleteArgs_LegacyPayload_DefaultsToNoCatalog(string json)
    {
        var args = JsonSerializer.Deserialize(json, IpcDtosJsonContext.Default.ResponsesDeleteArgs);

        Assert.NotNull(args);
        Assert.Null(args.CatalogName);
    }
}
