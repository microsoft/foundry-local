// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.Text.Json;
using Foundry.Cli.Commands.Embed;
using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Embed;

[Trait("Category", "Unit")]
[Collection(nameof(EmbedConsoleInputCollection))]
public sealed class EmbedCommandTests
{
    [Fact]
    public async Task ReadInput_Stdin_PreservesWholeDocument()
    {
        var input = await EmbedCommandTree.ReadInputAsync([], null, true, new StringReader("hello\nworld"), true);
        Assert.Equal("hello\nworld", Assert.Single(input));
    }

    [Theory]
    [InlineData(false, null, true, false)]
    [InlineData(false, null, false, true)]
    [InlineData(false, "file.txt", true, true)]
    public async Task ReadInput_InvalidSource_Throws(bool text, string? file, bool stdin, bool redirected)
    {
        await Assert.ThrowsAsync<Foundry.Core.Errors.FoundryException>(() =>
            EmbedCommandTree.ReadInputAsync(text ? ["hello"] : [], file, stdin, new StringReader("text"), redirected));
    }

    [Fact]
    public async Task ReadInput_Stdin_HonorsCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EmbedCommandTree.ReadInputAsync([], null, true, new StringReader("text"), true, cts.Token));
    }

    [Fact]
    public async Task ReadInput_JsonlFile_CancellationPrecedesOpeningFile()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EmbedCommandTree.ReadInputAsync([], "does-not-exist.jsonl", false,
                new StringReader(""), true, "jsonl", cts.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Embed_Batch_PreservesOrderAndUsesCanonicalModel(bool json)
    {
        var (catalog, embedding) = Services();
        var args = new List<string> { "embed", "embedding", "hello", "world" };
        if (json)
        {
            args.AddRange(["--output", "json"]);
        }

        var (code, output) = await InvokeAsync(catalog, embedding, args.ToArray());

        Assert.Equal(0, code);
        await embedding.Received(1).GenerateAsync(
            "embedding-cpu:1", Arg.Is<IReadOnlyList<string>>(x => x.SequenceEqual(new[] { "hello", "world" })),
            Arg.Any<CancellationToken>());
        await catalog.Received(1).LoadAsync("embedding-cpu:1", Arg.Any<CancellationToken>());
        if (json)
        {
            using var document = JsonDocument.Parse(output);
            Assert.Equal("embedding-cpu:1", document.RootElement.GetProperty("model").GetString());
            Assert.Equal(0.25f, document.RootElement.GetProperty("embeddings")[0][0].GetSingle());
            Assert.Equal(2, document.RootElement.GetProperty("embeddings").GetArrayLength());
        }
        else
        {
            Assert.Contains("0.25", output);
            Assert.Contains("-0.5", output);
        }
    }

    [Theory]
    [InlineData(false, "--normalise", "l2", false)]
    [InlineData(true, "--normalise", "l2", false)]
    [InlineData(false, "--execution-providr", "CPU", false)]
    [InlineData(true, "--execution-providr", "CPU", false)]
    [InlineData(false, "--normalise", "l2", true)]
    [InlineData(true, "--execution-providr", "CPU", true)]
    [InlineData(true, "-n", "l2", false)]
    [InlineData(false, "-verbose mode", "", false)]
    public async Task Embed_UnknownOption_RejectsBeforeCatalogOrInference(
        bool json, string option, string value, bool beforeModel)
    {
        var (catalog, embedding) = Services();
        var args = beforeModel
            ? new List<string> { "embed", option, value, "embedding", "hello" }
            : new List<string> { "embed", "embedding", "hello", option, value };
        if (json)
        {
            args.AddRange(["--output", "json"]);
        }

        var (code, output) = await InvokeAsync(catalog, embedding, args.ToArray());

        Assert.Equal(2, code);
        Assert.Contains(option, output);
        Assert.Empty(catalog.ReceivedCalls());
        Assert.Empty(embedding.ReceivedCalls());
    }

    [Fact]
    public async Task Embed_AtSignText_IsForwardedLiterally()
    {
        var (catalog, embedding) = Services();
        const string input = "@media queries in CSS";

        var (code, _) = await InvokeAsync(catalog, embedding, ["embed", "embedding", input]);

        Assert.Equal(0, code);
        await embedding.Received(1).GenerateAsync("embedding-cpu:1",
            Arg.Is<IReadOnlyList<string>>(text => text.Count == 1 && text[0] == input), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Embed_EndOfOptions_PreservesHyphenPrefixedTextsAndLiteralDelimiter(bool json)
    {
        var (catalog, embedding) = Services();
        var texts = new[] { "-hello", "--normalise", "l2", "--", "--execution-providr", "CPU" };
        var args = new List<string> { "embed", "embedding" };
        if (json)
        {
            args.AddRange(["--output", "json"]);
        }
        args.Add("--");
        args.AddRange(texts);

        var (code, output) = await InvokeAsync(catalog, embedding, args.ToArray(), expectedText: texts);

        Assert.True(code == 0, output);
        await embedding.Received(1).GenerateAsync("embedding-cpu:1",
            Arg.Is<IReadOnlyList<string>>(x => x.SequenceEqual(texts)), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Embed_ModelTypo_RejectsWithoutPromptOrLifecycleAndSuggestsAlias(bool json, bool provider)
    {
        var (catalog, embedding) = Services();
        catalog.GetAsync("embeddin", Arg.Any<CancellationToken>()).Returns((ModelDetail?)null);
        catalog.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ModelListItem
            {
                Alias = "embedding",
                Id = "embedding-cpu:1",
                DisplayName = "Embedding",
                Type = ModelType.Embedding,
                Cached = true,
            },
        });
        var prompts = new TestPromptService().EnqueueConfirm(true);
        var args = new List<string> { "embed", "embeddin", "hello" };
        if (json)
        {
            args.AddRange(["--output", "json"]);
        }
        if (provider)
        {
            args.AddRange(["--execution-provider", "CPUExecutionProvider"]);
        }

        var (code, output) = await InvokeAsync(catalog, embedding, args.ToArray(), prompts: prompts);

        Assert.Empty(prompts.PromptsAsked);
        Assert.Equal(3, code);
        Assert.Contains("embeddin", output);
        if (json)
        {
            using var document = JsonDocument.Parse(output);
            var error = document.RootElement.GetProperty("error");
            Assert.Equal("MODEL_NOT_FOUND", error.GetProperty("code").GetString());
            Assert.Contains("embedding", error.GetProperty("hint").GetString()!);
        }
        else
        {
            Assert.Contains("Did you mean", output);
            Assert.Contains("embedding", output);
        }
        await catalog.Received(1).GetAsync("embeddin", Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().GetAsync("embedding", Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().DownloadAsync(Arg.Any<string>(), Arg.Any<IProgress<double>>(),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().UnloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().RemoveFromCacheAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Empty(embedding.ReceivedCalls());
    }

    [Theory]
    [InlineData(ModelType.Chat)]
    [InlineData(ModelType.Speech)]
    [InlineData(ModelType.Multimodal)]
    public async Task Embed_WrongModel_RejectsBeforeLoadOrInference(ModelType type)
    {
        var (catalog, embedding) = Services(type);
        var (code, output) = await InvokeAsync(catalog, embedding, ["embed", "embedding", "hello", "--output", "json"]);

        Assert.Equal(2, code);
        Assert.Contains("embedding model", output);
        await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await embedding.DidNotReceive().GenerateAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Embed_EmptyInput_RejectsBeforeCatalog(string input)
    {
        var (catalog, embedding) = Services();
        var (code, output) = await InvokeAsync(catalog, embedding, ["embed", "embedding", input, "--output", "json"]);

        Assert.Equal(2, code);
        Assert.Contains("INVALID_ARGUMENT", output);
        await catalog.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Embed_File_ReadsWholeDocumentAsOneInput()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "hello\nworld");
            var (catalog, embedding) = Services();
            var (code, _) = await InvokeAsync(catalog, embedding, ["embed", "embedding", "--file", path]);

            Assert.Equal(0, code);
            await embedding.Received(1).GenerateAsync(
                "embedding-cpu:1", Arg.Is<IReadOnlyList<string>>(x => x.Count == 1 && x[0] == "hello\nworld"),
                Arg.Any<CancellationToken>());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("text", "FF", false)]
    [InlineData("text", "FF", true)]
    [InlineData("text", "E282", false)]
    [InlineData("text", "E282", true)]
    [InlineData("jsonl", "FF", false)]
    [InlineData("jsonl", "FF", true)]
    [InlineData("jsonl", "E282", false)]
    [InlineData("jsonl", "E282", true)]
    public async Task Embed_FileInvalidUtf8_RejectsBeforeCatalogOrInference(string format, string invalidBytes, bool json)
    {
        var path = Path.GetTempFileName();
        try
        {
            // Keep the malformed bytes inside a quoted string: replacement decoding
            // would produce valid JSONL, so JSON syntax validation cannot mask the bug.
            await File.WriteAllBytesAsync(path, [0x22, 0x68, .. Convert.FromHexString(invalidBytes), 0x22]);
            var (catalog, embedding) = Services();
            var args = new List<string> { "embed", "embedding", "--file", path, "--input-format", format };
            if (json)
            {
                args.AddRange(["--output", "json"]);
            }

            var (code, output) = await InvokeAsync(catalog, embedding, args.ToArray(), expectedText: []);

            Assert.Equal(2, code);
            if (json)
            {
                using var document = JsonDocument.Parse(output);
                Assert.Equal("INVALID_ARGUMENT", document.RootElement.GetProperty("error").GetProperty("code").GetString());
            }
            else
            {
                Assert.Contains("error:", output);
            }
            Assert.Empty(catalog.ReceivedCalls());
            Assert.Empty(embedding.ReceivedCalls());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Embed_MixedSources_RejectsBeforeReadingFile()
    {
        var (catalog, embedding) = Services();
        var (code, output) = await InvokeAsync(catalog, embedding,
            ["embed", "embedding", "hello", "--file", "does-not-exist.txt", "--output", "json"]);

        Assert.Equal(2, code);
        Assert.Contains("exactly one", output);
        await catalog.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("text", false)]
    [InlineData("text", true)]
    [InlineData("jsonl", false)]
    [InlineData("jsonl", true)]
    public async Task Embed_Utf8File_PreservesUnicodeWithOrWithoutBom(string format, bool bom)
    {
        var path = Path.GetTempFileName();
        try
        {
            const string text = "h\u00e9llo \u4e16\u754c";
            var contents = format == "jsonl" ? JsonSerializer.Serialize(text) : text;
            await File.WriteAllTextAsync(path, contents, new System.Text.UTF8Encoding(bom));
            var (catalog, embedding) = Services();
            var (code, output) = await InvokeAsync(catalog, embedding,
                ["embed", "embedding", "--file", path, "--input-format", format, "--output", "json"]);

            Assert.True(code == 0, output);
            await embedding.Received(1).GenerateAsync("embedding-cpu:1",
                Arg.Is<IReadOnlyList<string>>(input => input.Count == 1 && input[0] == text),
                Arg.Any<CancellationToken>());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Embed_InputFormatText_DefaultAndExplicitPreserveWholeDocument()
    {
        var path = Path.Combine(Path.GetTempPath(), $"foundry-embed-{Guid.NewGuid():N}.txt");
        try
        {
            const string input = "\"not decoded\"\nsecond line\n";
            await File.WriteAllTextAsync(path, input);
            foreach (var formatArgs in new[] { Array.Empty<string>(), new[] { "--input-format", "text" } })
            {
                var (catalog, embedding) = Services();
                var (code, output) = await InvokeAsync(catalog, embedding,
                    ["embed", "embedding", "--file", path, "--output", "json", .. formatArgs], expectedText: []);

                Assert.True(code == 0, output);
                await embedding.Received(1).GenerateAsync("embedding-cpu:1",
                    Arg.Is<IReadOnlyList<string>>(x => x.Count == 1 && x[0] == input),
                    Arg.Any<CancellationToken>());
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Embed_InputFormatJsonl_FileOrStdinDecodesStringsInOrder(bool stdin)
    {
        const string input = " \r\n\"hello\\nworld\"\r\n\t\r\n\"quote: \\\" and slash: \\\\\"\r\n\"こんにちは\"\r\n";
        var expected = new[] { "hello\nworld", "quote: \" and slash: \\", "こんにちは" };
        var (catalog, embedding) = Services();
        var (code, output) = await InvokeDocumentAsync(catalog, embedding, input, stdin,
            ["--input-format", "jsonl"]);

        Assert.True(code == 0, output);
        await embedding.Received(1).GenerateAsync("embedding-cpu:1",
            Arg.Is<IReadOnlyList<string>>(x => x.SequenceEqual(expected)), Arg.Any<CancellationToken>());
        using var document = JsonDocument.Parse(output);
        Assert.Equal(3, document.RootElement.GetProperty("embeddings").GetArrayLength());
    }

    [Theory]
    [InlineData(false, "\"valid\"\n\"unterminated")]
    [InlineData(true, "\"valid\"\n\"unterminated")]
    [InlineData(false, "\"valid\"\n{}")]
    [InlineData(true, "\"valid\"\n{}")]
    [InlineData(false, "\"valid\"\n[\"text\"]")]
    [InlineData(true, "\"valid\"\n[\"text\"]")]
    [InlineData(false, "\"valid\"\n123")]
    [InlineData(true, "\"valid\"\n123")]
    [InlineData(false, "\"valid\"\ntrue")]
    [InlineData(true, "\"valid\"\ntrue")]
    [InlineData(false, "\"valid\"\nnull")]
    [InlineData(true, "\"valid\"\nnull")]
    [InlineData(false, "\"valid\"\n\"\"")]
    [InlineData(true, "\"valid\"\n\"\"")]
    [InlineData(false, "\"valid\"\n\" \\t\\n\"")]
    [InlineData(true, "\"valid\"\n\" \\t\\n\"")]
    [InlineData(false, "\"valid\" \"extra\"")]
    [InlineData(true, "\"valid\" \"extra\"")]
    [InlineData(false, " \n\t\r\n")]
    [InlineData(true, " \n\t\r\n")]
    [InlineData(false, "")]
    [InlineData(true, "")]
    public async Task Embed_InputFormatJsonl_InvalidRecordRejectsBeforeModelOperations(bool stdin, string input)
    {
        var (catalog, embedding) = Services();
        var (code, output) = await InvokeDocumentAsync(catalog, embedding, input, stdin,
            ["--input-format", "jsonl"]);

        Assert.Equal(2, code);
        Assert.Contains("INVALID_ARGUMENT", output);
        Assert.DoesNotContain("Unrecognized", output, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(catalog.ReceivedCalls());
        Assert.Empty(embedding.ReceivedCalls());
    }

    [Fact]
    public async Task Embed_InputFormatJsonl_PositionalInputsRejectBeforeModelOperations()
    {
        var (catalog, embedding) = Services();
        var (code, output) = await InvokeAsync(catalog, embedding,
            ["embed", "embedding", "\"hello\"", "--input-format", "jsonl", "--output", "json"],
            expectedText: ["\"hello\""]);

        Assert.Equal(2, code);
        Assert.Contains("INVALID_ARGUMENT", output);
        Assert.DoesNotContain("Unrecognized", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("jsonl", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("positional", output, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(catalog.ReceivedCalls());
        Assert.Empty(embedding.ReceivedCalls());
    }

    [Theory]
    [InlineData("--input-format", "csv")]
    [InlineData("--normalize", "unit")]
    public async Task Embed_Options_UnknownValueRejectsBeforeModelOperations(string option, string value)
    {
        var (catalog, embedding) = Services();
        var (code, output) = await InvokeAsync(catalog, embedding,
            ["embed", "embedding", "hello", option, value, "--output", "json"], expectedText: ["hello"]);

        Assert.Equal(2, code);
        Assert.Contains("INVALID_ARGUMENT", output);
        Assert.DoesNotContain("Unrecognized", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(value, output);
        Assert.Empty(catalog.ReceivedCalls());
        Assert.Empty(embedding.ReceivedCalls());
    }

    [Fact]
    public async Task Embed_NormalizeNone_DefaultAndExplicitPreserveRawVectorsIncludingZero()
    {
        foreach (var normalizeArgs in new[] { Array.Empty<string>(), new[] { "--normalize", "none" } })
        {
            var (catalog, embedding) = Services();
            var vectors = new[] { new[] { 3f, 4f }, new[] { 0f, 0f } };
            var result = new EmbeddingResult("embedding-cpu:1", vectors, 7, 9);
            embedding.GenerateAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
                .Returns(result);
            var (code, output) = await InvokeAsync(catalog, embedding,
                ["embed", "embedding", "hello", "world", "--output", "json", .. normalizeArgs],
                expectedText: ["hello", "world"]);

            Assert.True(code == 0, output);
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            Assert.Equal(new[] { 3f, 4f }, root.GetProperty("embeddings")[0].EnumerateArray().Select(x => x.GetSingle()));
            Assert.Equal(new[] { 0f, 0f }, root.GetProperty("embeddings")[1].EnumerateArray().Select(x => x.GetSingle()));
            Assert.Equal(new[] { 3f, 4f }, vectors[0]);
            Assert.Equal(new[] { 0f, 0f }, vectors[1]);
            Assert.Equal(7, root.GetProperty("promptTokens").GetInt32());
            Assert.Equal(9, root.GetProperty("totalTokens").GetInt32());
        }
    }

    [Theory]
    [InlineData(3f, 4f)]
    [InlineData(3e30f, -4e30f)]
    [InlineData(3e-30f, 4e-30f)]
    public async Task Embed_NormalizeL2_UsesDoubleNormForEveryVectorWithoutMutatingBackend(float first, float second)
    {
        var (catalog, embedding) = Services();
        var vectors = new[] { new[] { first, second }, new[] { -5f, 12f } };
        var result = new EmbeddingResult("embedding-cpu:1", vectors, 7, 9);
        embedding.GenerateAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(result);
        var (code, output) = await InvokeAsync(catalog, embedding,
            ["embed", "embedding", "hello", "world", "--normalize", "l2", "--output", "json"],
            expectedText: ["hello", "world"]);

        Assert.True(code == 0, output);
        using var document = JsonDocument.Parse(output);
        var root = document.RootElement;
        var normalized = root.GetProperty("embeddings");
        var norm = Math.Sqrt((double)first * first + (double)second * second);
        Assert.Equal(first / norm, normalized[0][0].GetDouble(), 6);
        Assert.Equal(second / norm, normalized[0][1].GetDouble(), 6);
        Assert.Equal(-5d / 13, normalized[1][0].GetDouble(), 6);
        Assert.Equal(12d / 13, normalized[1][1].GetDouble(), 6);
        Assert.Equal(new[] { first, second }, vectors[0]);
        Assert.Equal(new[] { -5f, 12f }, vectors[1]);
        Assert.Equal("embedding-cpu:1", root.GetProperty("model").GetString());
        Assert.Equal(7, root.GetProperty("promptTokens").GetInt32());
        Assert.Equal(9, root.GetProperty("totalTokens").GetInt32());
        await embedding.Received(1).GenerateAsync("embedding-cpu:1",
            Arg.Is<IReadOnlyList<string>>(x => x.SequenceEqual(new[] { "hello", "world" })),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Embed_NormalizeL2_ZeroNormRejectsWithoutPartialOutputOrBackendMutation()
    {
        var (catalog, embedding) = Services();
        var vectors = new[] { new[] { 3f, 4f }, new[] { 0f, -0f } };
        embedding.GenerateAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new EmbeddingResult("embedding-cpu:1", vectors, 7, 9));
        var (code, output) = await InvokeAsync(catalog, embedding,
            ["embed", "embedding", "hello", "world", "--normalize", "l2", "--output", "json"],
            expectedText: ["hello", "world"]);

        Assert.NotEqual(0, code);
        Assert.DoesNotContain("Unrecognized", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("zero", output, StringComparison.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(output);
        Assert.False(document.RootElement.TryGetProperty("embeddings", out _));
        Assert.Equal(new[] { 3f, 4f }, vectors[0]);
        Assert.Equal(new[] { 0f, -0f }, vectors[1]);
        await embedding.Received(1).GenerateAsync("embedding-cpu:1",
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("Vendor.Accelerator-v2")]
    [InlineData("vendor.accelerator-V2")]
    public async Task Embed_ExecutionProvider_AliasSelectsUniqueMatchingVariant(string provider)
    {
        var (catalog, embedding) = ProviderServices();
        var (code, output) = await InvokeAsync(catalog, embedding,
            ["embed", "embedding", "hello", "--execution-provider", provider, "--output", "json"],
            expectedText: ["hello"]);

        Assert.True(code == 0, output);
        await catalog.Received(1).LoadAsync("embedding-accelerator:1", Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().LoadAsync("embedding-cpu:1", Arg.Any<CancellationToken>());
        await embedding.Received(1).GenerateAsync("embedding-accelerator:1",
            Arg.Is<IReadOnlyList<string>>(x => x.SequenceEqual(new[] { "hello" })), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("embedding-cpu:1", "CPUExecutionProvider", true)]
    [InlineData("embedding-cpu:1", "Vendor.Accelerator-v2", false)]
    [InlineData("embedding-cpu", "Vendor.Accelerator-v2", false)]
    [InlineData("embedding", "unknown-provider", false)]
    public async Task Embed_ExecutionProvider_ExplicitVariantNeverRetargets(string requested, string provider, bool succeeds)
    {
        var (catalog, embedding) = ProviderServices();
        var (code, output) = await InvokeAsync(catalog, embedding,
            ["embed", requested, "hello", "--execution-provider", provider, "--output", "json"],
            expectedText: ["hello"]);

        Assert.Equal(succeeds ? 0 : 2, code);
        if (succeeds)
        {
            await catalog.Received(1).LoadAsync("embedding-cpu:1", Arg.Any<CancellationToken>());
        }
        else
        {
            Assert.Contains("INVALID_ARGUMENT", output);
            await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
            await catalog.DidNotReceive().DownloadAsync(Arg.Any<string>(), Arg.Any<IProgress<double>>(),
                Arg.Any<bool>(), Arg.Any<CancellationToken>());
            Assert.Empty(embedding.ReceivedCalls());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Embed_ExecutionProvider_AmbiguousMatchRejectsEvenWhenDefaultMatches(bool defaultMatches)
    {
        var (catalog, embedding) = ProviderServices();
        var rows = new[]
        {
            ProviderRow("embedding-cpu:1", defaultMatches ? "Vendor.Accelerator-v2" : "CPUExecutionProvider"),
            ProviderRow("embedding-accelerator:1", "Vendor.Accelerator-v2"),
            ProviderRow("embedding-accelerator:2", "Vendor.Accelerator-v2"),
        };
        catalog.ListVariantsAsync(false, Arg.Any<CancellationToken>()).Returns(rows);
        var (code, output) = await InvokeAsync(catalog, embedding,
            ["embed", "embedding", "hello", "--execution-provider", "Vendor.Accelerator-v2", "--output", "json"],
            expectedText: ["hello"]);

        Assert.Equal(2, code);
        Assert.Contains("ambiguous", output, StringComparison.OrdinalIgnoreCase);
        await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Empty(embedding.ReceivedCalls());
    }

    [Theory]
    [InlineData(ModelType.Chat)]
    [InlineData(ModelType.Speech)]
    [InlineData(ModelType.Unknown)]
    public async Task Embed_ExecutionProvider_NonembeddingSelectedVariantRejects(ModelType type)
    {
        var (catalog, embedding) = ProviderServices();
        catalog.GetAsync("embedding-accelerator:1", Arg.Any<CancellationToken>())
            .Returns(ProviderDetail("embedding-accelerator:1", type));
        var (code, output) = await InvokeAsync(catalog, embedding,
            ["embed", "embedding", "hello", "--execution-provider", "Vendor.Accelerator-v2", "--output", "json"],
            expectedText: ["hello"]);

        Assert.Equal(2, code);
        Assert.Contains("embedding model", output);
        await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Empty(embedding.ReceivedCalls());
    }

    [Fact]
    public async Task Embed_ExecutionProvider_NonembeddingRowsCannotBeSelected()
    {
        var (catalog, embedding) = ProviderServices();
        catalog.ListVariantsAsync(false, Arg.Any<CancellationToken>()).Returns(new[]
        {
            ProviderRow("embedding-cpu:1", "CPUExecutionProvider"),
            ProviderRow("embedding-accelerator:1", "Vendor.Accelerator-v2", ModelType.Chat),
        });
        var (code, output) = await InvokeAsync(catalog, embedding,
            ["embed", "embedding", "hello", "--execution-provider", "Vendor.Accelerator-v2", "--output", "json"],
            expectedText: ["hello"]);

        Assert.Equal(2, code);
        await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Empty(embedding.ReceivedCalls());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Embed_ExecutionProvider_BlankRejectsBeforeCatalog(string provider)
    {
        var (catalog, embedding) = ProviderServices();
        catalog.ClearReceivedCalls();
        var (code, output) = await InvokeAsync(catalog, embedding,
            ["embed", "embedding", "hello", "--execution-provider", provider, "--output", "json"],
            expectedText: ["hello"]);

        Assert.Equal(2, code);
        Assert.Contains("INVALID_ARGUMENT", output);
        Assert.Empty(catalog.ReceivedCalls());
        Assert.Empty(embedding.ReceivedCalls());
    }

    [Theory]
    [InlineData("record")]
    [InlineData("document")]
    [InlineData("count")]
    public async Task Embed_InputFormatJsonl_BoundsRejectBeforeModelOperations(string limit)
    {
        var input = limit switch
        {
            "record" => "\"" + new string('x', 1_048_576) + "\"",
            "document" => new string('\n', 4_194_305),
            _ => string.Concat(Enumerable.Repeat("\"text\"\n", 4097)),
        };
        var (catalog, embedding) = Services();
        var (code, output) = await InvokeDocumentAsync(catalog, embedding, input, false,
            ["--input-format", "jsonl"]);

        Assert.Equal(2, code);
        Assert.Contains("limit", output, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(catalog.ReceivedCalls());
        Assert.Empty(embedding.ReceivedCalls());
    }

    private static ModelVariantRow ProviderRow(string id, string provider, ModelType type = ModelType.Embedding) => new()
    {
        Alias = "embedding",
        VariantName = id,
        VariantId = id,
        ExecutionProvider = provider,
        Type = type,
        Cached = true,
    };

    private static ModelDetail ProviderDetail(string id, ModelType type = ModelType.Embedding) => new()
    {
        Alias = "embedding",
        Id = id,
        DisplayName = id,
        Type = type,
        Cached = true,
    };

    private static (IModelCatalogService Catalog, IEmbeddingService Embedding) ProviderServices()
    {
        var (catalog, embedding) = Services();
        catalog.GetAsync("embedding-cpu:1", Arg.Any<CancellationToken>()).Returns(ProviderDetail("embedding-cpu:1"));
        catalog.GetAsync("embedding-cpu", Arg.Any<CancellationToken>()).Returns(ProviderDetail("embedding-cpu:1"));
        catalog.GetAsync("embedding-accelerator:1", Arg.Any<CancellationToken>())
            .Returns(ProviderDetail("embedding-accelerator:1"));
        catalog.ListVariantsAsync(false, Arg.Any<CancellationToken>()).Returns(new[]
        {
            ProviderRow("embedding-cpu:1", "CPUExecutionProvider"),
            ProviderRow("embedding-accelerator:1", "Vendor.Accelerator-v2"),
        });
        return (catalog, embedding);
    }

    private static async Task<(int Code, string Output)> InvokeDocumentAsync(
        IModelCatalogService catalog, IEmbeddingService embedding, string input, bool stdin, string[] options)
    {
        if (stdin)
        {
            var original = Console.In;
            using var reader = new StringReader(input);
            try
            {
                Console.SetIn(reader);
                return await InvokeAsync(catalog, embedding,
                    ["embed", "embedding", "--stdin", "--output", "json", .. options], expectedText: []);
            }
            finally
            {
                Console.SetIn(original);
            }
        }

        var path = Path.Combine(Path.GetTempPath(), $"foundry-embed-{Guid.NewGuid():N}.jsonl");
        try
        {
            await File.WriteAllTextAsync(path, input);
            return await InvokeAsync(catalog, embedding,
                ["embed", "embedding", "--file", path, "--output", "json", .. options], expectedText: []);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static (IModelCatalogService Catalog, IEmbeddingService Embedding) Services(ModelType type = ModelType.Embedding)
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("embedding", Arg.Any<CancellationToken>()).Returns(new ModelDetail
        {
            Id = "embedding-cpu:1",
            Alias = "embedding",
            DisplayName = "Embedding",
            Type = type,
            Cached = true,
        });
        var embedding = Substitute.For<IEmbeddingService>();
        embedding.GenerateAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => new EmbeddingResult("embedding-cpu:1",
                ((IReadOnlyList<string>)call[1]).Select(_ => new[] { 0.25f, -0.5f }).ToArray(), 4, 4));
        return (catalog, embedding);
    }

    [CollectionDefinition(nameof(EmbedConsoleInputCollection), DisableParallelization = true)]
    public sealed class EmbedConsoleInputCollection;

    private static async Task<(int Code, string Output)> InvokeAsync(
        IModelCatalogService catalog, IEmbeddingService embedding, string[] args, string[]? expectedText = null,
        TestPromptService? prompts = null)
    {
        var output = new StringWriter();
        var console = new TestConsole();
        Func<OutputMode, ServiceProvider> factory = mode =>
        {
            var services = new ServiceCollection();
            services.AddSingleton(catalog);
            services.AddSingleton(embedding);
            services.AddSingleton<IPromptService>(prompts ?? new TestPromptService());
            services.AddSingleton<IOutputRenderer>(mode == OutputMode.Json
                ? new JsonRenderer(output)
                : new Foundry.Cli.Output.TextRenderer(console, output));
            return services.BuildServiceProvider();
        };
        var root = Program.BuildRootCommand(factory);
        if (expectedText is not null)
        {
            // Unknown options can be swallowed by the variadic text argument.
            // Do not let source-validation errors masquerade as JSONL validation,
            // or let option tokens inflate the requested embedding batch.
            var command = root.Subcommands.Single(x => x.Name == "embed");
            var text = (Argument<string[]>)command.Arguments.Single(x => x.Name == "text");
            Assert.Equal(expectedText, root.Parse(args).GetValue(text) ?? []);
        }
        var code = await Program.InvokeAsync(args, errorWriter: output, rootCommand: root);
        return (code, output + console.Output);
    }
}
