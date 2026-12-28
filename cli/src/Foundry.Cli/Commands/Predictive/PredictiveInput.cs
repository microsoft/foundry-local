// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using System.Text.Json;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Predictive;

internal static class PredictiveInput
{
    private const int MaxJsonCharacters = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static StreamReader CreateStandardInputReader(Stream? stream = null) =>
        new(stream ?? Console.OpenStandardInput(), StrictUtf8, detectEncodingFromByteOrderMarks: false);

    public static async Task<RankingRequest> ReadRankingAsync(
        string[] answers,
        string? question,
        string? context,
        float? temperature,
        string? file,
        bool stdin,
        TextReader reader,
        bool inputRedirected,
        CancellationToken cancellationToken)
    {
        var flagOptions = new List<string>();
        if (answers.Length > 0) flagOptions.Add("--answer");
        if (question is not null) flagOptions.Add("--question");
        if (context is not null) flagOptions.Add("--context");
        var mode = ValidateMode(flagOptions, file, stdin, inputRedirected);
        RankingRequest request;
        if (mode == InputMode.Flags)
        {
            request = new RankingRequest(
                ParseOptionalJson(context, "--context"),
                question,
                answers,
                temperature);
        }
        else
        {
            var json = await ReadJsonAsync(file, reader, cancellationToken).ConfigureAwait(false);
            request = DeserializeRequest(
                json, PredictiveCommandJsonContext.Default.RankingRequest, "ranking", decision: false);
            if (temperature is not null)
            {
                request = request with { Temperature = temperature };
            }
        }
        PredictiveValidation.ValidateRanking("input", request);
        return request;
    }

    public static async Task<DecisionRequest> ReadDecisionAsync(
        string? state,
        string[] noul,
        string[] choice,
        string[] score,
        float? temperature,
        string? file,
        bool stdin,
        TextReader reader,
        bool inputRedirected,
        CancellationToken cancellationToken)
    {
        var flagOptions = new List<string>();
        if (state is not null) flagOptions.Add("--state");
        if (noul.Length > 0) flagOptions.Add("--noul");
        if (choice.Length > 0) flagOptions.Add("--choice");
        if (score.Length > 0) flagOptions.Add("--score");
        var mode = ValidateMode(flagOptions, file, stdin, inputRedirected);
        DecisionRequest request;
        if (mode == InputMode.Flags)
        {
            var questions = new Dictionary<string, DecisionQuestion>(StringComparer.Ordinal);
            foreach (var value in noul)
            {
                var (id, instructions) = SplitQuestion(value, "--noul");
                AddQuestion(questions, id, new DecisionQuestion("noul", Instructions: JsonString(instructions)));
            }
            foreach (var value in choice)
            {
                var (id, criteria) = SplitQuestion(value, "--choice");
                AddQuestion(questions, id, new DecisionQuestion(
                    "choice", ParseRequiredJson(criteria, "--choice", JsonValueKind.Object)));
            }
            foreach (var value in score)
            {
                var (id, criteria) = SplitQuestion(value, "--score");
                AddQuestion(questions, id, new DecisionQuestion(
                    "score", ParseRequiredJson(criteria, "--score", JsonValueKind.Array)));
            }
            request = new DecisionRequest(ParseOptionalJson(state, "--state"), questions, temperature);
        }
        else
        {
            var json = await ReadJsonAsync(file, reader, cancellationToken).ConfigureAwait(false);
            request = DeserializeRequest(
                json, PredictiveCommandJsonContext.Default.DecisionRequest, "decision", decision: true);
            if (temperature is not null)
            {
                request = request with { Temperature = temperature };
            }
        }
        PredictiveValidation.ValidateDecision("input", request);
        return request;
    }

    private static InputMode ValidateMode(
        IReadOnlyList<string> flagOptions,
        string? file,
        bool stdin,
        bool inputRedirected)
    {
        var sources = new List<string>();
        if (flagOptions.Count > 0)
        {
            sources.Add($"request flags ({string.Join(", ", flagOptions)})");
        }
        if (file is not null)
        {
            sources.Add("--file");
        }
        if (stdin)
        {
            sources.Add("--stdin");
        }
        if (sources.Count == 0)
        {
            Invalid("Missing predictive input. Specify request flags, --file <path>, or --stdin.");
        }
        if (sources.Count > 1)
        {
            Invalid($"Conflicting predictive input sources: {string.Join(" and ", sources)}. " +
                "Use request flags, --file, or --stdin, but not more than one.");
        }
        if (stdin && !inputRedirected)
        {
            Invalid("--stdin requires redirected input.");
        }
        return flagOptions.Count > 0 ? InputMode.Flags : InputMode.Json;
    }

    private static async Task<string> ReadJsonAsync(
        string? file, TextReader reader, CancellationToken cancellationToken)
    {
        try
        {
            if (file is not null)
            {
                try
                {
                    using var fileReader = new StreamReader(file, StrictUtf8, detectEncodingFromByteOrderMarks: false);
                    return await ReadBoundedAsync(fileReader, cancellationToken).ConfigureAwait(false);
                }
                catch (FileNotFoundException ex)
                {
                    throw MissingFile(file, ex);
                }
                catch (DirectoryNotFoundException ex)
                {
                    throw MissingFile(file, ex);
                }
                catch (UnauthorizedAccessException ex)
                {
                    throw UnreadableFile(file, ex);
                }
                catch (IOException ex)
                {
                    throw UnreadableFile(file, ex);
                }
                catch (ArgumentException ex) when (ex is not DecoderFallbackException)
                {
                    throw new FoundryException(
                        ErrorCode.InvalidArgument,
                        $"Predictive input file '{file}' has an invalid path: {ex.Message}",
                        innerException: ex);
                }
            }
            return await ReadBoundedAsync(reader, cancellationToken).ConfigureAwait(false);
        }
        catch (DecoderFallbackException ex)
        {
            throw new FoundryException(ErrorCode.InvalidArgument, "Predictive input is not valid UTF-8.", innerException: ex);
        }
    }

    private static async Task<string> ReadBoundedAsync(
        TextReader reader,
        CancellationToken cancellationToken)
    {
        var buffer = new char[8192];
        var builder = new StringBuilder();
        var firstRead = true;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return builder.ToString();
            }
            var offset = firstRead && buffer[0] == '\uFEFF' ? 1 : 0;
            firstRead = false;
            var count = read - offset;
            if (builder.Length > MaxJsonCharacters - count)
            {
                Invalid($"Predictive request JSON cannot exceed {MaxJsonCharacters} characters.");
            }
            builder.Append(buffer, offset, count);
        }
    }

    private static T DeserializeRequest<T>(
        string json,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type,
        string label,
        bool decision)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            ValidateJsonEnvelope(document.RootElement, decision);
            return JsonSerializer.Deserialize(document.RootElement, type)
                ?? throw new JsonException("The request cannot be null.");
        }
        catch (FoundryException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument, $"Invalid {label} request JSON: {ex.Message}", innerException: ex);
        }
    }

    private static void ValidateJsonEnvelope(JsonElement root, bool decision)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            Invalid("Predictive request JSON must be an object.");
        }
        JsonElement? questions = null;
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, "model", StringComparison.OrdinalIgnoreCase))
            {
                Invalid("Request JSON must omit model; the positional model selects the session.");
            }
            if (!decision || !string.Equals(property.Name, "questions", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (questions is not null)
            {
                Invalid("Decision request JSON must contain exactly one questions object.");
            }
            questions = property.Value;
        }
        if (questions is not { ValueKind: JsonValueKind.Object } questionsObject)
        {
            return;
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in questionsObject.EnumerateObject())
        {
            if (!ids.Add(property.Name))
            {
                Invalid($"Duplicate decision question ID '{property.Name}'.");
            }
        }
    }

    private static JsonElement? ParseOptionalJson(string? value, string option) =>
        value is null ? null : ParseRequiredJson(value, option);

    private static JsonElement ParseRequiredJson(
        string value, string option, JsonValueKind? requiredKind = null)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            if (requiredKind is { } kind && document.RootElement.ValueKind != kind)
            {
                Invalid($"{option} requires a JSON {kind.ToString().ToLowerInvariant()}.");
            }
            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new FoundryException(ErrorCode.InvalidArgument, $"{option} contains invalid JSON: {ex.Message}", innerException: ex);
        }
    }

    private static JsonElement JsonString(string value) =>
        JsonSerializer.SerializeToElement(value, PredictiveCommandJsonContext.Default.String);

    private static (string Id, string Value) SplitQuestion(string value, string option)
    {
        var separator = value.IndexOf('=');
        if (separator <= 0 || separator == value.Length - 1)
        {
            Invalid($"{option} requires '<id>=<value>'.");
        }
        return (value[..separator], value[(separator + 1)..]);
    }

    private static void AddQuestion(
        Dictionary<string, DecisionQuestion> questions, string id, DecisionQuestion question)
    {
        if (!questions.TryAdd(id, question))
        {
            Invalid($"Duplicate decision question ID '{id}'.");
        }
    }

    private static void Invalid(string message) =>
        throw new FoundryException(ErrorCode.InvalidArgument, message);

    private static FoundryException UnreadableFile(string file, Exception exception) =>
        new(
            ErrorCode.InvalidArgument,
            $"Predictive input file '{file}' could not be read: {exception.Message}",
            innerException: exception);

    private static FoundryException MissingFile(string file, Exception exception) =>
        new(
            ErrorCode.InvalidArgument,
            $"Predictive input file '{file}' does not exist.",
            innerException: exception);

    private enum InputMode
    {
        Flags,
        Json,
    }
}
