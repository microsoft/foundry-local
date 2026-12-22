// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using System.Text;
using System.Text.Json;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Lifecycle.Contracts;
using Foundry.Daemon.Sdk;
using Foundry.Daemon.Sdk.Responses;
using Microsoft.AI.Foundry.Local;
using NSubstitute;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class ResponsesServiceTests
{
    [Theory]
    [InlineData(false, "http://127.0.0.1:5273", "/v1/responses")]
    [InlineData(true, "http://127.0.0.1:5273", "/catalogs/local/v1/responses")]
    [InlineData(false, "http://127.0.0.1:5273/proxy", "/proxy/v1/responses")]
    [InlineData(true, "http://127.0.0.1:5273/proxy", "/proxy/catalogs/local/v1/responses")]
    [InlineData(false, "http://127.0.0.1:5273/proxy/", "/proxy/v1/responses")]
    [InlineData(true, "http://127.0.0.1:5273/proxy/", "/proxy/catalogs/local/v1/responses")]
    public async Task StreamResponseAsync_RoutesResolvedCatalog_AndPreservesBasePrefix(
        bool isLocal, string webUrl, string expectedPath)
    {
        using var cancellation = new CancellationTokenSource();
        var publicCatalog = Substitute.For<ICatalog>();
        var localCatalog = Substitute.For<ICatalog>();
        publicCatalog.Name.Returns("public");
        localCatalog.Name.Returns("local");
        foreach (var catalog in new[] { publicCatalog, localCatalog })
        {
            catalog.GetModelAsync("model:1", cancellation.Token).Returns((IModel?)null);
            catalog.GetModelVariantAsync("model:1", cancellation.Token).Returns((IModel?)null);
        }
        var model = Substitute.For<IModel>();
        model.Id.Returns("resolved-model:1");
        var resolvedCatalog = isLocal ? localCatalog : publicCatalog;
        resolvedCatalog.GetModelAsync("model:1", cancellation.Token).Returns(model);
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, cancellation.Token).Returns(publicCatalog);
        provider.GetCatalogAsync(CatalogType.Local, cancellation.Token).Returns(localCatalog);
        var sdk = Substitute.For<ISdkBootstrap>();
        sdk.GetWebUrls().Returns([webUrl]);
        using var handler = new CapturingHandler();
        using var http = new HttpClient(handler);
        var service = new ResponsesService(provider, sdk, new ResponsesHttpClient(http));
        await using var session = await service.CreateSessionAsync("model:1", cancellation.Token);
        var input = new[]
        {
            new ResponseInputTurn
            {
                Role = ChatRole.User,
                Items = [new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "hi" }],
            },
        };
        var chunks = new List<ResponseChunk>();

        await foreach (var chunk in session.StreamResponseAsync(
            input, "resp_previous", new ChatCompletionOptions { MaxTokens = 42 }, cancellation.Token))
        {
            chunks.Add(chunk);
        }

        Assert.Equal(expectedPath, handler.RequestUri!.AbsolutePath);
        Assert.Equal("resp_done", Assert.Single(chunks).ResponseId);
        Assert.Equal(isLocal ? "local" : "public", chunks[0].CatalogName);
        using var body = JsonDocument.Parse(handler.RequestBody!);
        Assert.Equal("resolved-model:1", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("resp_previous", body.RootElement.GetProperty("previous_response_id").GetString());
        Assert.Equal(42, body.RootElement.GetProperty("max_output_tokens").GetInt32());
        await model.Received(1).LoadAsync(cancellation.Token);
    }

    [Theory]
    [InlineData(null, "/proxy/v1/responses/resp_root")]
    [InlineData("public", "/proxy/v1/responses/resp_root")]
    [InlineData("local", "/proxy/catalogs/local/v1/responses/resp_root")]
    public async Task DeleteResponseAsync_UsesOwningCatalogWithoutResolvingModel(
        string? catalogName, string expectedPath)
    {
        var provider = Substitute.For<ICatalogProvider>();
        var sdk = Substitute.For<ISdkBootstrap>();
        sdk.GetWebUrls().Returns(["http://127.0.0.1:5273/proxy/"]);
        using var handler = new CapturingHandler();
        using var http = new HttpClient(handler);
        var service = new ResponsesService(provider, sdk, new ResponsesHttpClient(http));

        await service.DeleteResponseAsync("resp_root", catalogName);

        Assert.Equal(HttpMethod.Delete, handler.Method);
        Assert.Equal(expectedPath, handler.RequestUri!.AbsolutePath);
        Assert.Empty(provider.ReceivedCalls());
    }

    [Theory]
    [InlineData("private")]
    [InlineData("../local")]
    public async Task DeleteResponseAsync_UnknownCatalog_RejectsBeforeSending(string catalogName)
    {
        var provider = Substitute.For<ICatalogProvider>();
        var sdk = Substitute.For<ISdkBootstrap>();
        sdk.GetWebUrls().Returns(["http://127.0.0.1:5273"]);
        using var handler = new CapturingHandler();
        using var http = new HttpClient(handler);
        var service = new ResponsesService(provider, sdk, new ResponsesHttpClient(http));

        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => service.DeleteResponseAsync("resp_root", catalogName));

        Assert.Null(handler.RequestUri);
        Assert.Empty(provider.ReceivedCalls());
    }

    [Fact]
    public async Task DeleteResponseAsync_WithoutCatalog_UsesPublicStoreAndPreservesPrefix()
    {
        var provider = Substitute.For<ICatalogProvider>();
        var sdk = Substitute.For<ISdkBootstrap>();
        sdk.GetWebUrls().Returns(["http://127.0.0.1:5273/proxy"]);
        using var handler = new CapturingHandler();
        using var http = new HttpClient(handler);
        var service = new ResponsesService(provider, sdk, new ResponsesHttpClient(http));

        await service.DeleteResponseAsync("resp_root");

        Assert.Equal(HttpMethod.Delete, handler.Method);
        Assert.Equal("/proxy/v1/responses/resp_root", handler.RequestUri!.AbsolutePath);
        Assert.Empty(provider.ReceivedCalls());
    }

    [Fact]
    public void SelectLoopbackUrl_Returns_First_Http_Url()
    {
        var url = ResponsesService.SelectLoopbackUrl(new[] { "http://127.0.0.1:5273" });
        Assert.Equal("http://127.0.0.1:5273/", url.AbsoluteUri);
    }

    [Fact]
    public void SelectLoopbackUrl_Skips_Empty_Entries()
    {
        var url = ResponsesService.SelectLoopbackUrl(new[] { string.Empty, "  ", "http://localhost:5274" });
        Assert.Equal("http://localhost:5274/", url.AbsoluteUri);
    }

    [Fact]
    public void SelectLoopbackUrl_Throws_When_Array_Is_Empty()
    {
        var ex = Assert.Throws<ServerException>(() => ResponsesService.SelectLoopbackUrl(Array.Empty<string>()));
        Assert.Contains("isn't listening", ex.Message);
        Assert.True(ex.IsDaemonHealthFailure);
    }

    [Fact]
    public void SelectLoopbackUrl_Throws_When_Array_Is_Null()
    {
        var ex = Assert.Throws<ServerException>(() => ResponsesService.SelectLoopbackUrl(null!));
        Assert.Contains("isn't listening", ex.Message);
        Assert.True(ex.IsDaemonHealthFailure);
    }

    [Fact]
    public void SelectLoopbackUrl_Throws_When_No_Http_Url_Present()
    {
        var ex = Assert.Throws<ServerException>(() =>
            ResponsesService.SelectLoopbackUrl(new[] { "ws://127.0.0.1:1234", "not a url" }));
        Assert.Contains("http://127.0.0.1", ex.Message);
        Assert.True(ex.IsDaemonHealthFailure);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public Uri? RequestUri { get; private set; }
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            RequestUri = request.RequestUri;
            RequestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "event: response.completed\ndata: {\"response\":{\"id\":\"resp_done\"}}\n\n",
                    Encoding.UTF8,
                    "text/event-stream"),
            };
        }
    }
}
