// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Transcribe;

/// <summary>
/// Test double for <see cref="IChatService"/>: hands back a single
/// <see cref="FakeChatSession"/> per call so tests can pre-script the
/// streamed token sequence and assert on the wire messages observed.
/// </summary>
internal sealed class FakeChatService : IChatService
{
    public FakeChatSession Session { get; } = new();
    public List<string> CreateSessionCalls { get; } = new();

    public Task<IChatSession> CreateSessionAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        CreateSessionCalls.Add(aliasOrId);
        return Task.FromResult<IChatSession>(Session);
    }
}

internal sealed class FakeChatSession : IChatSession
{
    private readonly Queue<ResponsePlan> _responses = new();
    public List<IReadOnlyList<ChatMessage>> Calls { get; } = new();
    public int Disposes { get; private set; }

    public void EnqueueResponse(params string[] tokens) =>
        _responses.Enqueue(new(tokens, FinishReason: "stop", Failure: null));

    public void EnqueueResponseWithFinishReason(string finishReason, params string[] tokens) =>
        _responses.Enqueue(new(tokens, finishReason, Failure: null));

    public void EnqueueFailure(Exception exception) =>
        _responses.Enqueue(new([], FinishReason: null, exception));

    public void EnqueueResponseThenFailure(Exception exception, params string[] tokens) =>
        _responses.Enqueue(new(tokens, FinishReason: null, exception));

    public async IAsyncEnumerable<ChatResponse> StreamCompletionAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatCompletionOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Calls.Add(messages);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_responses.TryDequeue(out var response))
        {
            yield break;
        }
        foreach (var token in response.Tokens)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return new ChatResponse { ContentDelta = token };
        }
        if (response.Failure is not null)
        {
            throw response.Failure;
        }
        yield return new ChatResponse
        {
            IsTerminal = true,
            FinishReason = response.FinishReason,
        };
    }

    public ValueTask DisposeAsync()
    {
        Disposes++;
        return ValueTask.CompletedTask;
    }

    private sealed record ResponsePlan(
        string[] Tokens,
        string? FinishReason,
        Exception? Failure);
}
