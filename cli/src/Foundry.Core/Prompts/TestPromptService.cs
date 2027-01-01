// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Concurrent;

namespace Foundry.Core.Prompts;

/// <summary>
/// Test-double <see cref="IPromptService"/>. Returns predetermined values from
/// FIFO queues — one per prompt method — so command unit tests can script an
/// entire interactive session deterministically.
/// </summary>
/// <remarks>
/// <para>
/// Each prompt method dequeues one value. If the queue is empty, the method
/// throws <see cref="InvalidOperationException"/> with the prompt label so the
/// failing test points at a missing scripted answer instead of hanging.
/// </para>
/// <para>
/// The service is intended for single-threaded test scripting (one prompt at
/// a time, in order). The answer queues use <see cref="ConcurrentQueue{T}"/>
/// for safe enqueue/dequeue, but <see cref="PromptsAsked"/> is backed by a
/// plain <see cref="List{T}"/> and is not safe to read while another thread
/// is invoking a prompt method.
/// </para>
/// </remarks>
public sealed class TestPromptService : IPromptService
{
    private readonly ConcurrentQueue<object> _selectAnswers = new();
    private readonly ConcurrentQueue<bool> _confirmAnswers = new();
    private readonly ConcurrentQueue<string> _textAnswers = new();

    /// <summary>
    /// Records the title/question/prompt of every call, in order. Useful for
    /// tests that want to assert "this command asked X then Y".
    /// </summary>
    public IReadOnlyList<string> PromptsAsked => _promptsAsked;
    private readonly List<string> _promptsAsked = new();

    /// <summary>Enqueues the answer the next <see cref="SelectAsync{T}"/> call will return.</summary>
    public TestPromptService EnqueueSelect<T>(T answer) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(answer);
        _selectAnswers.Enqueue(answer);
        return this;
    }

    /// <summary>Enqueues the answer the next <see cref="ConfirmAsync"/> call will return.</summary>
    public TestPromptService EnqueueConfirm(bool answer)
    {
        _confirmAnswers.Enqueue(answer);
        return this;
    }

    /// <summary>Enqueues the answer the next <see cref="TextInputAsync"/> call will return.</summary>
    public TestPromptService EnqueueText(string answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        _textAnswers.Enqueue(answer);
        return this;
    }

    /// <inheritdoc />
    public Task<T> SelectAsync<T>(
        string title,
        IEnumerable<T> choices,
        CancellationToken cancellationToken = default)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(choices);
        cancellationToken.ThrowIfCancellationRequested();
        _promptsAsked.Add(title);

        if (!_selectAnswers.TryDequeue(out var raw))
        {
            throw new InvalidOperationException(
                $"TestPromptService: no scripted answer for SelectAsync('{title}'). " +
                "Call EnqueueSelect(...) before invoking the code under test.");
        }

        if (raw is not T typed)
        {
            throw new InvalidOperationException(
                $"TestPromptService: scripted answer for SelectAsync('{title}') has type " +
                $"{raw.GetType().Name}, expected {typeof(T).Name}.");
        }

        return Task.FromResult(typed);
    }

    /// <inheritdoc />
    public Task<bool> ConfirmAsync(string question, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(question);
        cancellationToken.ThrowIfCancellationRequested();
        _promptsAsked.Add(question);

        if (!_confirmAnswers.TryDequeue(out var answer))
        {
            throw new InvalidOperationException(
                $"TestPromptService: no scripted answer for ConfirmAsync('{question}'). " +
                "Call EnqueueConfirm(...) before invoking the code under test.");
        }

        return Task.FromResult(answer);
    }

    /// <inheritdoc />
    public Task<string> TextInputAsync(
        string prompt,
        string? placeholder = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        cancellationToken.ThrowIfCancellationRequested();
        _promptsAsked.Add(prompt);

        if (!_textAnswers.TryDequeue(out var answer))
        {
            throw new InvalidOperationException(
                $"TestPromptService: no scripted answer for TextInputAsync('{prompt}'). " +
                "Call EnqueueText(...) before invoking the code under test.");
        }

        return Task.FromResult(answer);
    }
}
