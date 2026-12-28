// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using System.Text;
using System.Text.Json;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Sdk;
using Foundry.Daemon.Sdk.Responses;
using Foundry.Daemon.Sdk.Sse;
using Xunit.Abstractions;

namespace Foundry.Daemon.Tests.Sdk.Responses;

[Trait("Category", "Integration")]
public sealed class ResponsesRuntimeIntegrationTests(ITestOutputHelper output)
{
    [Fact]
    public async Task CachedModel_OutputLimit_EmitsIncompleteAndMapsToLengthOrGenerationLimit()
    {
        var modelId = Environment.GetEnvironmentVariable("FOUNDRYLOCAL_INTEGRATION_RESPONSES_MODEL");
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var cancellationToken = timeout.Token;
        var logsDir = Path.Combine(Path.GetTempPath(), $"foundry-responses-{Guid.NewGuid():N}");
        try
        {
            await using var factory = new FoundryManagerFactory(port: 0, logsDir: logsDir);
            var manager = await factory.GetAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FOUNDRY_LOCAL_CUDA_EP_LIBRARY")))
            {
                // The native override registers an existing library instead of downloading an EP.
                var cuda = Assert.Single(manager.DiscoverEps(), ep =>
                    ep.Name is "CUDA" or "CUDAExecutionProvider");
                await manager.DownloadAndRegisterEpsAsync([cuda.Name], cancellationToken);
                Assert.Contains(manager.DiscoverEps(), ep => ep.Name == cuda.Name && ep.IsRegistered);
            }
            var catalog = await manager.GetCatalogAsync(cancellationToken);
            var model = await catalog.GetModelVariantAsync(modelId, cancellationToken);
            Assert.NotNull(model);
            Assert.True(await model.IsCachedAsync(cancellationToken), "Use an already-cached model; this test never downloads models.");
            await model.LoadAsync(cancellationToken);
            await manager.StartWebServiceAsync(cancellationToken);
            var baseUrl = ResponsesService.SelectLoopbackUrl(manager.Urls ?? []);

            using var http = new HttpClient();
            var liveClient = new ResponsesHttpClient(http);
            foreach (var maxTokens in new[] { 1, 8 })
            {
                const string prompt = "Count from 1 to 100, writing every number in order.";
                var body = JsonSerializer.Serialize(new
                {
                    model = model.Id,
                    input = prompt,
                    stream = true,
                    store = true,
                    max_output_tokens = maxTokens,
                    temperature = 0,
                });
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var response = await http.PostAsync(new Uri(baseUrl, "/v1/responses"), content, cancellationToken);
                var sse = await response.Content.ReadAsStringAsync(cancellationToken);
                Assert.True(response.IsSuccessStatusCode, sse);
                output.WriteLine($"max_output_tokens={maxTokens}\n{sse}");

                await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sse));
                var events = new List<SseEvent>();
                await foreach (var item in SseEventReader.ReadAsync(stream, cancellationToken))
                {
                    events.Add(item);
                }
                var terminal = Assert.Single(events, item =>
                    item.EventType is "response.incomplete" or "response.completed" or "response.failed" or "response.error");
                Assert.Equal("response.incomplete", terminal.EventType);
                using var document = JsonDocument.Parse(terminal.Data);
                var result = document.RootElement.GetProperty("response");
                var responseId = result.GetProperty("id").GetString();
                try
                {
                    Assert.Equal("incomplete", result.GetProperty("status").GetString());
                    Assert.Equal("max_output_tokens", result.GetProperty("incomplete_details").GetProperty("reason").GetString());
                    var visible = events.Any(item =>
                    {
                        if (item.EventType is not ("response.output_text.delta" or "response.refusal.delta"))
                        {
                            return false;
                        }
                        using var delta = JsonDocument.Parse(item.Data);
                        return !string.IsNullOrWhiteSpace(delta.RootElement.GetProperty("delta").GetString());
                    });

                    using var replayHttp = new HttpClient(new ReplayHandler(sse));
                    var client = new ResponsesHttpClient(replayHttp);
                    var chunks = new List<ResponseChunk>();
                    var error = await Record.ExceptionAsync(async () =>
                    {
                        await foreach (var chunk in client.StreamAsync(baseUrl, model.Id,
                            [new ResponseInputTurn
                            {
                                Role = ChatRole.User,
                                Items = [new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = prompt }],
                            }], null, new ChatCompletionOptions { MaxTokens = maxTokens }, cancellationToken))
                        {
                            chunks.Add(chunk);
                        }
                    });

                    if (visible)
                    {
                        Assert.Null(error);
                        var mapped = Assert.Single(chunks, chunk => chunk.ResponseId is not null);
                        Assert.Equal("length", mapped.FinishReason);
                        Assert.Equal(responseId, mapped.ResponseId);
                        Assert.Equal(result.GetProperty("usage").GetProperty("output_tokens").GetInt32(), mapped.OutputTokens);
                    }
                    else
                    {
                        var mapped = Assert.IsType<FoundryException>(error);
                        Assert.Equal(ErrorCode.GenerationLimit, mapped.ErrorCode);
                        Assert.Equal(7, mapped.ExitCode);
                        Assert.DoesNotContain(chunks, chunk => chunk.ResponseId is not null);
                    }
                }
                finally
                {
                    if (!string.IsNullOrWhiteSpace(responseId))
                    {
                        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await liveClient.DeleteAsync(baseUrl, responseId, cleanup.Token);
                    }
                }
            }
        }
        finally
        {
            if (Directory.Exists(logsDir))
            {
                Directory.Delete(logsDir, recursive: true);
            }
        }
    }

    private sealed class ReplayHandler(string sse) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            });
    }
}
