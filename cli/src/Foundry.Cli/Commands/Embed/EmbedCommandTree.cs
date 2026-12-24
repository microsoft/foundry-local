// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using System.Text;
using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Models;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Cli.Commands.Embed;

internal static class EmbedCommandTree
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);

    internal static Command Build(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("embed", "Generate local text embedding vectors");
        var model = new Argument<string>("model") { Description = "Embedding model alias or variant id." };
        var text = new Argument<string[]>("text")
        {
            Description = "One or more texts, quoted separately for batch input.",
            Arity = ArgumentArity.ZeroOrMore,
        };
        var file = new Option<string?>("--file", "-f")
        {
            Description = "Read a UTF-8 file as one text input.",
            HelpName = "path",
        };
        var stdin = new Option<bool>("--stdin") { Description = "Read redirected standard input as one text input." };
        var inputFormat = new Option<string>("--input-format")
        {
            Description = "File/stdin format: text (whole document) or jsonl (one JSON string per record).",
            DefaultValueFactory = _ => "text",
        };
        inputFormat.AcceptOnlyFromAmong("text", "jsonl");
        var normalize = new Option<string>("--normalize")
        {
            Description = "Vector postprocessing: none (raw) or l2.",
            DefaultValueFactory = _ => "none",
        };
        normalize.AcceptOnlyFromAmong("none", "l2");
        var executionProvider = new Option<string?>("--execution-provider")
        {
            Description = "Select an existing embedding variant by its discovered execution-provider descriptor.",
            HelpName = "descriptor",
        };
        command.Add(model);
        command.Add(text);
        command.Add(file);
        command.Add(stdin);
        command.Add(inputFormat);
        command.Add(normalize);
        command.Add(executionProvider);
        command.SetAction(async (parseResult, ct) =>
        {
            var inputTokens = new HashSet<Token>(parseResult.GetResult(model)!.Tokens, ReferenceEqualityComparer.Instance);
            inputTokens.UnionWith(parseResult.GetResult(text)?.Tokens ?? []);
            foreach (var token in parseResult.Tokens)
            {
                if (token.Type == TokenType.DoubleDash)
                {
                    break;
                }
                if (token.Value.Length > 1 && token.Value[0] == '-' &&
                    inputTokens.Contains(token))
                {
                    throw new FoundryException(ErrorCode.InvalidArgument,
                        $"Unknown option '{token.Value}'. Put literal hyphen-prefixed texts after '--'.");
                }
            }
            var requested = parseResult.GetValue(model)!;
            var provider = parseResult.GetValue(executionProvider);
            if (provider is not null && string.IsNullOrWhiteSpace(provider))
            {
                throw new FoundryException(ErrorCode.InvalidArgument,
                    "--execution-provider requires a non-blank descriptor.");
            }
            var input = await ReadInputAsync(
                parseResult.GetValue(text) ?? [], parseResult.GetValue(file),
                parseResult.GetValue(stdin), Console.In, Console.IsInputRedirected,
                parseResult.GetValue(inputFormat)!, ct).ConfigureAwait(false);
            EmbeddingValidation.ValidateInput(requested, input);

            var mode = parseResult.GetValue(Program.OutputOption);
            await using var sp = serviceFactory(mode);
            var catalog = sp.GetRequiredService<IModelCatalogService>();
            var detail = await ModelResolution.ResolveNonInteractiveAsync(catalog, requested, ct).ConfigureAwait(false);
            if (provider is not null)
            {
                detail = (await EmbeddingModelResolution.ResolveAsync(catalog, requested, provider, ct).ConfigureAwait(false)).Model;
            }
            if (detail.Type != ModelType.Embedding)
            {
                throw new FoundryException(ErrorCode.InvalidArgument,
                    $"'{detail.Alias}' is not an embedding model.",
                    "Use 'foundry model list --type embedding' to find embedding models.");
            }

            await ModelPreparation.EnsureCachedAndLoadedAsync(sp, catalog, detail, ct).ConfigureAwait(false);
            var result = await sp.GetRequiredService<IEmbeddingService>()
                .GenerateAsync(detail.Id, input, ct).ConfigureAwait(false);
            EmbeddingValidation.ValidateResult(result, input.Count);
            if (parseResult.GetValue(normalize) == "l2")
            {
                result = EmbeddingNormalization.ApplyL2(result, ct);
            }
            sp.GetRequiredService<IOutputRenderer>().RenderJson(result, EmbedCommandJsonContext.Default.EmbeddingResult);
            return 0;
        });
        return command;
    }

    internal static Task<IReadOnlyList<string>> ReadInputAsync(
        string[] text,
        string? file,
        bool stdin,
        TextReader reader,
        bool inputRedirected,
        CancellationToken cancellationToken = default)
        => ReadInputAsync(text, file, stdin, reader, inputRedirected, "text", cancellationToken);

    internal static async Task<IReadOnlyList<string>> ReadInputAsync(
        string[] text,
        string? file,
        bool stdin,
        TextReader reader,
        bool inputRedirected,
        string inputFormat,
        CancellationToken cancellationToken = default)
    {
        if (inputFormat is not ("text" or "jsonl"))
        {
            throw new FoundryException(ErrorCode.InvalidArgument, "--input-format must be text or jsonl.");
        }
        var sources = (text.Length > 0 ? 1 : 0) + (file is not null ? 1 : 0) + (stdin ? 1 : 0);
        if (sources != 1)
        {
            throw new FoundryException(ErrorCode.InvalidArgument,
                "Specify exactly one input source: text arguments, --file, or --stdin.");
        }
        if (inputFormat == "jsonl" && text.Length > 0)
        {
            throw new FoundryException(ErrorCode.InvalidArgument,
                "--input-format jsonl cannot be used with positional inputs; use --file or --stdin.");
        }
        if (stdin && !inputRedirected)
        {
            throw new FoundryException(ErrorCode.InvalidArgument,
                "--stdin requires redirected input.", "Pipe text to 'foundry embed <model> --stdin'.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (file is not null)
        {
            try
            {
                using var fileReader = new StreamReader(file, StrictUtf8, detectEncodingFromByteOrderMarks: false);
                if (inputFormat == "jsonl")
                {
                    return await EmbedJsonlInput.ReadAsync(fileReader, cancellationToken).ConfigureAwait(false);
                }
                return [await fileReader.ReadToEndAsync(cancellationToken).ConfigureAwait(false)];
            }
            catch (DecoderFallbackException ex)
            {
                throw new FoundryException(ErrorCode.InvalidArgument,
                    $"Input file '{file}' is not valid UTF-8.", innerException: ex);
            }
        }
        if (stdin)
        {
            if (inputFormat == "jsonl")
            {
                return await EmbedJsonlInput.ReadAsync(reader, cancellationToken).ConfigureAwait(false);
            }
            return [await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false)];
        }
        return text;
    }
}
