// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Lifecycle.Contracts;
using Foundry.Daemon.Sdk.Responses;

namespace Foundry.Daemon.Sdk;

/// <summary>
/// Daemon-side implementation of <see cref="IResponsesService"/>. Resolves
/// + loads the model via the Foundry Local SDK (same path
/// <see cref="ChatService"/> uses) and then forwards each call to
/// <see cref="ResponsesHttpClient"/>, which talks to the SDK's loopback
/// Responses server. The HTTP/SSE layer is unit-tested on
/// <see cref="ResponsesHttpClient"/>; this class is the SDK glue and
/// exercised end-to-end by the integration suite.
/// </summary>
internal sealed class ResponsesService : IResponsesService
{
    private readonly ICatalogProvider _catalogProvider;
    private readonly ISdkBootstrap _sdk;
    private readonly ResponsesHttpClient _http;

    public ResponsesService(ICatalogProvider catalogProvider, ISdkBootstrap sdk, ResponsesHttpClient http)
    {
        ArgumentNullException.ThrowIfNull(catalogProvider);
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(http);
        _catalogProvider = catalogProvider;
        _sdk = sdk;
        _http = http;
    }

    public Task<IResponsesSession> CreateSessionAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        return Task.FromResult<IResponsesSession>(new Session(_catalogProvider, _sdk, _http, aliasOrId));
    }

    public Task DeleteResponseAsync(string responseId, CancellationToken cancellationToken = default) =>
        DeleteResponseAsync(responseId, catalogName: null, cancellationToken);

    public Task DeleteResponseAsync(
        string responseId,
        string? catalogName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(responseId);
        if (catalogName is not null &&
            !string.Equals(catalogName, "public", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(catalogName, "local", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The Responses catalog must be 'public' or 'local'.", nameof(catalogName));
        }

        var webUrl = GetCatalogUrl(SelectLoopbackUrl(_sdk.GetWebUrls()), catalogName);
        return _http.DeleteAsync(webUrl, responseId, cancellationToken);
    }

    private static Uri GetCatalogUrl(Uri webUrl, string? catalogName) =>
        string.Equals(catalogName, "local", StringComparison.OrdinalIgnoreCase)
            ? new UriBuilder(webUrl)
            {
                Path = $"{webUrl.AbsolutePath.TrimEnd('/')}/catalogs/local/",
            }.Uri
            : webUrl;

    private sealed class Session : IResponsesSession
    {
        private readonly ICatalogProvider _catalogProvider;
        private readonly ISdkBootstrap _sdk;
        private readonly ResponsesHttpClient _http;
        private readonly string _aliasOrId;

        public Session(ICatalogProvider catalogProvider, ISdkBootstrap sdk, ResponsesHttpClient http, string aliasOrId)
        {
            _catalogProvider = catalogProvider;
            _sdk = sdk;
            _http = http;
            _aliasOrId = aliasOrId;
        }

        public async IAsyncEnumerable<ResponseChunk> StreamResponseAsync(
            IReadOnlyList<ResponseInputTurn> input,
            string? previousResponseId,
            ChatCompletionOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);

            var resolution = await ModelCatalogService
                .ResolveModelAsync(_catalogProvider, _aliasOrId, cancellationToken)
                .ConfigureAwait(false);
            var model = resolution.Model ?? throw new ModelNotFoundException(_aliasOrId);

            await model.LoadAsync(cancellationToken).ConfigureAwait(false);

            var catalogName = string.Equals(resolution.Catalog?.Name, "local", StringComparison.OrdinalIgnoreCase)
                ? "local"
                : "public";
            var webUrl = GetCatalogUrl(SelectLoopbackUrl(_sdk.GetWebUrls()), catalogName);

            await foreach (var chunk in _http
                .StreamAsync(webUrl, model.Id, input, previousResponseId, options, cancellationToken)
                .ConfigureAwait(false))
            {
                yield return chunk.ResponseId is null ? chunk : new ResponseChunk
                {
                    ResponseId = chunk.ResponseId,
                    CatalogName = catalogName,
                    ContentDelta = chunk.ContentDelta,
                    FinishReason = chunk.FinishReason,
                    Refusal = chunk.Refusal,
                    InputTokens = chunk.InputTokens,
                    OutputTokens = chunk.OutputTokens,
                    TotalTokens = chunk.TotalTokens,
                };
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal static Uri SelectLoopbackUrl(string[] webUrls)
    {
        if (webUrls is null || webUrls.Length == 0)
        {
            throw new ServerException(
                "The local Responses web service isn't listening. Restart the daemon ('foundry server restart').",
                isDaemonHealthFailure: true);
        }
        foreach (var raw in webUrls)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttp)
            {
                return uri;
            }
        }
        throw new ServerException(
            "The local Responses web service did not report an http://127.0.0.1 URL. " +
            "Restart the daemon ('foundry server restart').",
            isDaemonHealthFailure: true);
    }
}
