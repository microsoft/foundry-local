// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Chat;

internal sealed record GenerationUsage(long PromptTokens, long CompletionTokens, long TotalTokens)
{
    public static GenerationUsage Zero { get; } = new(0, 0, 0);

    public static GenerationUsage operator +(GenerationUsage left, GenerationUsage right) =>
        new(
            checked(left.PromptTokens + right.PromptTokens),
            checked(left.CompletionTokens + right.CompletionTokens),
            checked(left.TotalTokens + right.TotalTokens));
}

internal sealed record GenerationTiming(
    TimeSpan? TimeToFirstToken,
    TimeSpan Elapsed,
    double? OutputTokensPerSecond);

internal sealed record GenerationResult(
    string Text,
    string Refusal,
    string? FinishReason,
    GenerationUsage? Usage,
    GenerationTiming Timing,
    string? ResponseId);

internal sealed class GenerationStreamCollector
{
    private readonly TimeProvider _timeProvider;

    public GenerationStreamCollector(TimeProvider timeProvider) =>
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    public Task<GenerationResult> CollectChatAsync(
        IAsyncEnumerable<ChatResponse> chunks,
        Action<string>? onText = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        return CollectAsync(
            chunks,
            static chunk => new NormalizedChunk(
                chunk.IsTerminal,
                chunk.ContentDelta,
                Refusal: null,
                chunk.FinishReason,
                chunk.PromptTokens,
                chunk.CompletionTokens,
                TotalTokens: null,
                ResponseId: null),
            terminalContentIsSuffix: false,
            onText,
            cancellationToken);
    }

    public Task<GenerationResult> CollectResponsesAsync(
        IAsyncEnumerable<ResponseChunk> chunks,
        Action<string>? onText = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        return CollectAsync(
            chunks,
            static chunk => new NormalizedChunk(
                IsTerminal: !string.IsNullOrWhiteSpace(chunk.ResponseId),
                chunk.ContentDelta,
                chunk.Refusal,
                chunk.FinishReason,
                chunk.InputTokens,
                chunk.OutputTokens,
                chunk.TotalTokens,
                chunk.ResponseId),
            terminalContentIsSuffix: true,
            onText,
            cancellationToken);
    }

    private async Task<GenerationResult> CollectAsync<T>(
        IAsyncEnumerable<T> chunks,
        Func<T, NormalizedChunk> normalize,
        bool terminalContentIsSuffix,
        Action<string>? onText,
        CancellationToken cancellationToken)
    {
        var startedAt = _timeProvider.GetTimestamp();
        long? firstGeneratedAt = null;
        long? completedAt = null;
        var text = new StringBuilder();
        var refusal = new StringBuilder();
        var pendingLeadingWhitespace = new StringBuilder();
        var sawVisibleText = false;
        NormalizedChunk? terminal = null;

        await foreach (var rawChunk in chunks
            .WithCancellation(cancellationToken)
            .ConfigureAwait(false))
        {
            var chunk = normalize(rawChunk);
            if (chunk.IsTerminal)
            {
                if (terminal is not null)
                {
                    throw new ServerException("The generation stream produced more than one terminal response.");
                }

                terminal = chunk;
                completedAt = _timeProvider.GetTimestamp();
                if (!sawVisibleText)
                {
                    if (terminalContentIsSuffix && pendingLeadingWhitespace.Length > 0)
                    {
                        pendingLeadingWhitespace.Append(chunk.Content);
                        AppendLeadingText(pendingLeadingWhitespace.ToString(), completedAt);
                    }
                    else
                    {
                        AppendLeadingText(chunk.Content, completedAt);
                    }
                    pendingLeadingWhitespace.Clear();
                }
                else if (terminalContentIsSuffix && chunk.Content.Length > 0)
                {
                    AppendText(chunk.Content);
                }
                if (!string.IsNullOrEmpty(chunk.Refusal))
                {
                    refusal.Append(chunk.Refusal);
                    firstGeneratedAt ??= completedAt;
                }
                continue;
            }

            if (terminal is not null)
            {
                throw new ServerException("The generation stream produced a frame after its terminal response.");
            }

            if (!string.IsNullOrEmpty(chunk.Refusal))
            {
                firstGeneratedAt ??= _timeProvider.GetTimestamp();
                refusal.Append(chunk.Refusal);
            }

            if (string.IsNullOrEmpty(chunk.Content))
            {
                continue;
            }

            firstGeneratedAt ??= _timeProvider.GetTimestamp();
            if (!sawVisibleText && string.IsNullOrWhiteSpace(chunk.Content))
            {
                pendingLeadingWhitespace.Append(chunk.Content);
                continue;
            }

            if (!sawVisibleText)
            {
                pendingLeadingWhitespace.Append(chunk.Content);
                AppendLeadingText(pendingLeadingWhitespace.ToString(), firstGeneratedAt);
                pendingLeadingWhitespace.Clear();
                continue;
            }

            AppendText(chunk.Content);
        }

        if (terminal is null || completedAt is null)
        {
            throw new ServerException("The generation stream ended without a terminal response.");
        }

        var finishReason = string.IsNullOrWhiteSpace(terminal.FinishReason)
            ? null
            : terminal.FinishReason;
        if (finishReason is not null &&
            (finishReason.Equals("error", StringComparison.OrdinalIgnoreCase) ||
             finishReason.Equals("failed", StringComparison.OrdinalIgnoreCase) ||
             finishReason.Equals("cancelled", StringComparison.OrdinalIgnoreCase) ||
             finishReason.Equals("canceled", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ServerException("The model failed to complete the generation response.");
        }

        if (string.IsNullOrWhiteSpace(text.ToString()) &&
            string.IsNullOrWhiteSpace(refusal.ToString()))
        {
            if (IsOutputLimitFinishReason(finishReason))
            {
                throw new FoundryException(
                    ErrorCode.GenerationLimit,
                    "The model reached the output-token limit before producing visible assistant text.",
                    "Increase --max-tokens and try again.");
            }

            throw new ServerException("The model completed without producing visible assistant text.");
        }

        var usage = CreateUsage(
            terminal.PromptTokens,
            terminal.CompletionTokens,
            terminal.TotalTokens);
        var elapsed = _timeProvider.GetElapsedTime(startedAt, completedAt.Value);
        TimeSpan? timeToFirstToken = firstGeneratedAt is long first
            ? _timeProvider.GetElapsedTime(startedAt, first)
            : null;
        double? rate = terminal.CompletionTokens is >= 0 && elapsed > TimeSpan.Zero
            ? terminal.CompletionTokens.Value / elapsed.TotalSeconds
            : null;

        return new GenerationResult(
            text.ToString(),
            refusal.ToString(),
            finishReason,
            usage,
            new GenerationTiming(timeToFirstToken, elapsed, rate),
            terminal.ResponseId);

        void AppendLeadingText(string value, long? generatedAt)
        {
            var normalized = NormalizeLeadingWhitespace(value);
            if (string.IsNullOrWhiteSpace(normalized))
            {
                return;
            }

            firstGeneratedAt ??= generatedAt;
            sawVisibleText = true;
            AppendText(normalized);
        }

        void AppendText(string value)
        {
            text.Append(value);
            onText?.Invoke(value);
        }
    }

    private static string NormalizeLeadingWhitespace(string value)
    {
        if (value.Length == 0)
        {
            return value;
        }

        var firstVisible = -1;
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsWhiteSpace(value[i]))
            {
                firstVisible = i;
                break;
            }
        }

        if (firstVisible < 0)
        {
            return string.Empty;
        }

        var start = 0;
        for (var i = 0; i < firstVisible; i++)
        {
            if (value[i] is '\r' or '\n')
            {
                start = i + 1;
            }
        }

        return value[start..];
    }

    private static bool IsOutputLimitFinishReason(string? finishReason)
    {
        var classified = finishReason?.Trim();
        return classified is not null &&
            (classified.Equals("length", StringComparison.OrdinalIgnoreCase) ||
             classified.Equals("max_tokens", StringComparison.OrdinalIgnoreCase) ||
             classified.Equals("max_output_tokens", StringComparison.OrdinalIgnoreCase));
    }

    private static GenerationUsage? CreateUsage(
        int? promptTokens,
        int? completionTokens,
        int? totalTokens)
    {
        if (promptTokens is not >= 0 || completionTokens is not >= 0)
        {
            return null;
        }

        var total = totalTokens is >= 0
            ? totalTokens.Value
            : (long)promptTokens.Value + completionTokens.Value;
        return new GenerationUsage(promptTokens.Value, completionTokens.Value, total);
    }

    private sealed record NormalizedChunk(
        bool IsTerminal,
        string Content,
        string? Refusal,
        string? FinishReason,
        int? PromptTokens,
        int? CompletionTokens,
        int? TotalTokens,
        string? ResponseId);
}

internal sealed class GenerationMetricsWriter
{
    private readonly TextWriter _writer;

    public GenerationMetricsWriter(TextWriter writer) =>
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));

    public void Write(GenerationResult result) => _writer.WriteLine(Format(result));

    internal static string Format(GenerationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var parts = new List<string>(6);
        if (result.Usage is GenerationUsage usage)
        {
            parts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{usage.PromptTokens} prompt"));
            parts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"{usage.CompletionTokens} completion"));
        }

        if (FormatHumanFinishReason(result.FinishReason) is string finishReason)
        {
            parts.Add(finishReason);
        }

        parts.AddRange(FormatTimingParts(result.Timing));
        return $"Generation: {string.Join(" | ", parts)}";
    }

    internal static string? FormatHumanFinishReason(string? finishReason)
    {
        if (string.IsNullOrWhiteSpace(finishReason))
        {
            return null;
        }

        var singleLine = FormatSingleLine(finishReason);
        if (singleLine.Equals("stop", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (singleLine.Equals("length", StringComparison.OrdinalIgnoreCase) ||
            singleLine.Equals("max_tokens", StringComparison.OrdinalIgnoreCase) ||
            singleLine.Equals("max_output_tokens", StringComparison.OrdinalIgnoreCase))
        {
            return "Output limit reached.";
        }

        return $"finish {singleLine}";
    }

    internal static string FormatTiming(GenerationTiming timing) =>
        string.Join(" | ", FormatTimingParts(timing));

    private static IEnumerable<string> FormatTimingParts(GenerationTiming timing)
    {
        ArgumentNullException.ThrowIfNull(timing);
        if (timing.TimeToFirstToken is TimeSpan ttft)
        {
            yield return $"TTFT {FormatDuration(ttft)}";
        }

        yield return $"elapsed {FormatDuration(timing.Elapsed)}";
        if (timing.OutputTokensPerSecond is double rate)
        {
            yield return string.Create(
                CultureInfo.InvariantCulture,
                $"output {rate:0.##} tokens/sec");
        }
    }

    private static string FormatDuration(TimeSpan duration) =>
        Math.Abs(duration.TotalMilliseconds) < 1000
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{duration.TotalMilliseconds:0.###} ms")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{duration.TotalSeconds:0.##} s");

    private static string FormatSingleLine(string value) =>
        value.Trim().Replace('\r', ' ').Replace('\n', ' ');
}
