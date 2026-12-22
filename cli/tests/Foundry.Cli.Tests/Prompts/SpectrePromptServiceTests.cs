// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Prompts;
using Foundry.Core.Errors;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Prompts;

/// <summary>
/// Drives <see cref="SpectrePromptService"/> through Spectre's <see cref="TestConsole"/>,
/// pushing scripted keystrokes via <c>Input</c>. This validates the production
/// path end-to-end without the singleton <c>AnsiConsole.Console</c>.
/// </summary>
public class SpectrePromptServiceTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task SelectAsync_DefaultEnter_PicksFirstChoice()
    {
        var console = new TestConsole().Interactive();
        // Selection prompt: just press Enter to take the highlighted (first) item.
        console.Input.PushKey(ConsoleKey.Enter);
        var service = new SpectrePromptService(console, () => true);

        var result = await service.SelectAsync(
            "Select a model:",
            new[] { "phi-4-mini", "qwen2.5-coder-7b" });

        Assert.Equal("phi-4-mini", result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SelectAsync_DownThenEnter_PicksSecondChoice()
    {
        var console = new TestConsole().Interactive();
        console.Input.PushKey(ConsoleKey.DownArrow);
        console.Input.PushKey(ConsoleKey.Enter);
        var service = new SpectrePromptService(console, () => true);

        var result = await service.SelectAsync(
            "Pick:",
            new[] { "first", "second" });

        Assert.Equal("second", result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfirmAsync_TypingY_ReturnsTrue()
    {
        var console = new TestConsole().Interactive();
        console.Input.PushTextWithEnter("y");
        var service = new SpectrePromptService(console, () => true);

        var result = await service.ConfirmAsync("Proceed?");

        Assert.True(result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfirmAsync_TypingN_ReturnsFalse()
    {
        var console = new TestConsole().Interactive();
        console.Input.PushTextWithEnter("n");
        var service = new SpectrePromptService(console, () => true);

        var result = await service.ConfirmAsync("Proceed?");

        Assert.False(result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfirmAsync_PlainEnter_DefaultsToFalse()
    {
        // Confirmations gate destructive actions; default-on-Enter must be NO.
        var console = new TestConsole().Interactive();
        console.Input.PushKey(ConsoleKey.Enter);
        var service = new SpectrePromptService(console, () => true);

        var result = await service.ConfirmAsync("Delete cache?");

        Assert.False(result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TextInputAsync_ReturnsTypedText()
    {
        var console = new TestConsole().Interactive();
        console.Input.PushTextWithEnter("hello world");
        var service = new SpectrePromptService(console, () => true);

        var result = await service.TextInputAsync("What:");

        Assert.Equal("hello world", result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TextInputAsync_EmptyEnterWithPlaceholder_ReturnsPlaceholder()
    {
        var console = new TestConsole().Interactive();
        console.Input.PushKey(ConsoleKey.Enter);
        var service = new SpectrePromptService(console, () => true);

        var result = await service.TextInputAsync("Name:", placeholder: "anonymous");

        Assert.Equal("anonymous", result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SelectAsync_PreCancelledToken_Throws()
    {
        var console = new TestConsole().Interactive();
        var service = new SpectrePromptService(console, () => true);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.SelectAsync("pick", new[] { "a" }, cts.Token));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SelectAsync_ChoicesContainingBrackets_DoNotCrashSpectreMarkup()
    {
        // Regression: ToString() output like "phi-4-mini  [Loaded]" used to
        // be parsed by Spectre's markup engine and threw on the literal '['.
        // SelectAsync now escapes choice labels for rendering so any string
        // is safe.
        var console = new TestConsole().Interactive();
        console.Input.PushKey(ConsoleKey.Enter);
        var service = new SpectrePromptService(console, () => true);

        var result = await service.SelectAsync(
            "Select:",
            new[] { "phi-4-mini  [Loaded]  Chat", "qwen-7b  [Cached]  Chat" });

        Assert.Equal("phi-4-mini  [Loaded]  Chat", result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfirmAsync_NonInteractiveStdin_ThrowsInvalidArgumentWithForceHint()
    {
        // Regression: piped/redirected stdin used to crash Spectre's prompt with
        // an opaque "internal error" (exit 1). It must fail fast and actionably.
        var service = new SpectrePromptService(new TestConsole(), () => false);

        var ex = await Assert.ThrowsAsync<FoundryException>(() => service.ConfirmAsync("Proceed?"));

        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("--force", ex.Hint!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SelectAsync_NonInteractiveStdin_ThrowsInvalidArgument()
    {
        var service = new SpectrePromptService(new TestConsole(), () => false);

        var ex = await Assert.ThrowsAsync<FoundryException>(
            () => service.SelectAsync("pick", new[] { "a", "b" }));

        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TextInputAsync_NonInteractiveStdin_ThrowsInvalidArgument()
    {
        var service = new SpectrePromptService(new TestConsole(), () => false);

        var ex = await Assert.ThrowsAsync<FoundryException>(() => service.TextInputAsync("Name:"));

        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }
}
