// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Cli.Commands.Models;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Models;

/// <summary>
/// E2E-ish coverage for the fuzzy-suggestion ladder in
/// <see cref="ModelResolution.ResolveOrSuggestAsync"/>, exercised through
/// the <c>model info</c> command path so the wiring is asserted end-to-end.
/// </summary>
[Trait("Category", "Unit")]
public sealed class FuzzyResolutionTests
{
    [Fact]
    public async Task Info_TypoOneAway_TextMode_PromptsAndResolves()
    {
        var catalog = MakeCatalogWith("phi-4-mini");
        catalog.GetAsync("phi-4-mimi", Arg.Any<CancellationToken>()).Returns((ModelDetail?)null);
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>()).Returns(Detail("phi-4-mini"));

        var prompts = new TestPromptService().EnqueueConfirm(true);

        var (exitCode, _, _) = await InvokeAsync(catalog, prompts,
            new[] { "model", "info", "phi-4-mimi" });

        Assert.Equal(0, exitCode);
        Assert.Contains(prompts.PromptsAsked, p => p.Contains("phi-4-mini", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Info_TypoOneAway_TextMode_UserDeclines_ExitsThree()
    {
        var catalog = MakeCatalogWith("phi-4-mini");
        catalog.GetAsync("phi-4-mimi", Arg.Any<CancellationToken>()).Returns((ModelDetail?)null);

        var prompts = new TestPromptService().EnqueueConfirm(false);

        // Run in text mode so ResolveOrSuggestAsync actually hits the confirm
        // prompt; declining surfaces a MODEL_NOT_FOUND with exit code 3.
        var (exitCode, _, errorWriter) = await InvokeAsync(catalog, prompts,
            new[] { "model", "info", "phi-4-mimi" });

        Assert.Equal(3, exitCode);
        // The decline branch is the one we wanted to exercise — confirm the
        // prompt was actually surfaced and named the suggested alias, and the
        // text-mode error envelope mentions the requested input.
        Assert.Contains(prompts.PromptsAsked, p => p.Contains("phi-4-mini", StringComparison.Ordinal));
        Assert.Contains("phi-4-mimi", errorWriter.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Info_TypoMany_TextMode_OffersPicker()
    {
        // Two close candidates → resolver should hit the SelectAsync path.
        var catalog = MakeCatalogWith("phi-4-mini", "phi-4-cpu");
        catalog.GetAsync("phi-4-min", Arg.Any<CancellationToken>()).Returns((ModelDetail?)null);
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>()).Returns(Detail("phi-4-mini"));

        // Pick the first non-cancel candidate — recording prompt always
        // returns index 0 of whatever it was handed.
        var prompts = new RecordingPromptService(answer: 0);

        var (exitCode, _, _) = await InvokeAsync(catalog, prompts,
            new[] { "model", "info", "phi-4-min" });

        Assert.Equal(0, exitCode);
        Assert.NotNull(prompts.LastChoices);
        var labels = prompts.LastChoices!.Cast<ModelResolution.FuzzyChoice>().ToArray();
        // Cancel sentinel sits at the bottom of the list.
        Assert.True(labels[^1].IsCancel);
        Assert.Contains(labels, c => c.Value == "phi-4-mini");
    }

    [Fact]
    public async Task Info_TypoOneAway_JsonMode_ExitsThreeWithCandidateHint()
    {
        var catalog = MakeCatalogWith("phi-4-mini");
        catalog.GetAsync("phi-4-mimi", Arg.Any<CancellationToken>()).Returns((ModelDetail?)null);

        var (exitCode, _, jsonWriter) = await InvokeAsync(catalog, prompts: new TestPromptService(),
            new[] { "--output", "json", "model", "info", "phi-4-mimi" });

        Assert.Equal(3, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("MODEL_NOT_FOUND", error.GetProperty("code").GetString());
        var hint = error.GetProperty("hint").GetString() ?? string.Empty;
        Assert.Contains("phi-4-mini", hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Info_NoMatchesAtAll_ExitsThree_GenericHint()
    {
        var catalog = MakeCatalogWith("phi-4-mini");
        catalog.GetAsync("totally-unrelated-blob", Arg.Any<CancellationToken>()).Returns((ModelDetail?)null);

        var (exitCode, _, jsonWriter) = await InvokeAsync(catalog, prompts: new TestPromptService(),
            new[] { "--output", "json", "model", "info", "totally-unrelated-blob" });

        Assert.Equal(3, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("MODEL_NOT_FOUND", error.GetProperty("code").GetString());
        // No candidate hint when nothing is close enough — falls back to the
        // default "Run 'foundry model list'..." hint baked into ModelNotFoundException.
        var hint = error.GetProperty("hint").GetString() ?? string.Empty;
        Assert.DoesNotContain("Did you mean", hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Info_NonInteractiveTerminal_FallsBackToCandidateHint()
    {
        // Spectre throws NotSupportedException when there's no real TTY —
        // our resolver should treat that the same as JSON mode (no prompt,
        // candidates folded into the hint). Run in text mode so the
        // catch-and-fallback branch of the resolver is exercised and the
        // rendered text error includes the candidate.
        var catalog = MakeCatalogWith("phi-4-mini");
        catalog.GetAsync("phi-4-mimi", Arg.Any<CancellationToken>()).Returns((ModelDetail?)null);

        var prompts = new ThrowingPromptService(new NotSupportedException("not interactive"));

        var (exitCode, _, errorWriter) = await InvokeAsync(catalog, prompts,
            new[] { "model", "info", "phi-4-mimi" });

        Assert.Equal(3, exitCode);
        Assert.Contains("phi-4-mini", errorWriter.ToString(), StringComparison.Ordinal);
    }

    private static IModelCatalogService MakeCatalogWith(params string[] aliases)
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListAsync(Arg.Any<CancellationToken>())
            .Returns(aliases.Select(ListItem).ToArray());
        return catalog;
    }

    private static ModelDetail Detail(string alias) => new()
    {
        Alias = alias,
        Id = alias + "-id",
        DisplayName = alias.ToUpperInvariant(),
        Type = ModelType.Chat,
        Device = DeviceKind.Gpu,
        FileSizeMb = 1024,
        Cached = true,
        Variants = Array.Empty<ModelVariantInfo>(),
    };

    private static ModelListItem ListItem(string alias) => new()
    {
        Alias = alias,
        Id = alias + "-id",
        DisplayName = alias,
        Type = ModelType.Chat,
        Device = DeviceKind.Gpu,
        Cached = false,
    };

    private static async Task<(int ExitCode, TestConsole Console, StringWriter JsonWriter)> InvokeAsync(
        IModelCatalogService catalog,
        IPromptService? prompts,
        string[] args)
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Capabilities.ColorSystem = ColorSystem.TrueColor;
        console.Profile.Width = 200;
        var jsonWriter = new StringWriter();

        Func<OutputMode, ServiceProvider> factory = mode =>
        {
            var services = new ServiceCollection();
            services.AddSingleton(catalog);
            services.AddSingleton<IPromptService>(prompts ?? new TestPromptService());
            if (mode == OutputMode.Json)
            {
                services.AddSingleton<IOutputRenderer>(_ => new Foundry.Core.Output.JsonRenderer(jsonWriter));
            }
            else
            {
                services.AddSingleton<IOutputRenderer>(_ => new Foundry.Cli.Output.TextRenderer(console, jsonWriter));
            }
            return services.BuildServiceProvider();
        };

        var exitCode = await Foundry.Cli.Program.InvokeAsync(
            args,
            errorWriter: jsonWriter,
            rootCommand: Foundry.Cli.Program.BuildRootCommand(factory));
        return (exitCode, console, jsonWriter);
    }

    private sealed class RecordingPromptService : IPromptService
    {
        private readonly int _answerIndex;
        public System.Collections.IEnumerable? LastChoices { get; private set; }

        public RecordingPromptService(int answer) => _answerIndex = answer;

        public Task<T> SelectAsync<T>(string title, IEnumerable<T> choices, CancellationToken cancellationToken = default)
            where T : notnull
        {
            var materialized = choices.ToArray();
            LastChoices = materialized;
            return Task.FromResult(materialized[_answerIndex]);
        }

        public Task<bool> ConfirmAsync(string question, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<string> TextInputAsync(string prompt, string? placeholder = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class ThrowingPromptService : IPromptService
    {
        private readonly Exception _toThrow;
        public ThrowingPromptService(Exception toThrow) => _toThrow = toThrow;

        public Task<T> SelectAsync<T>(string title, IEnumerable<T> choices, CancellationToken cancellationToken = default)
            where T : notnull => throw _toThrow;

        public Task<bool> ConfirmAsync(string question, CancellationToken cancellationToken = default) =>
            throw _toThrow;

        public Task<string> TextInputAsync(string prompt, string? placeholder = null, CancellationToken cancellationToken = default) =>
            throw _toThrow;
    }
}
