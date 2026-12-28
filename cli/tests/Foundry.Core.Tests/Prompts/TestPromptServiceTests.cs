// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Prompts;

namespace Foundry.Core.Tests.Prompts;

public class TestPromptServiceTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task SelectAsync_ReturnsEnqueuedAnswer()
    {
        var prompts = new TestPromptService().EnqueueSelect("phi-4-mini");

        var result = await prompts.SelectAsync(
            "Select a model:",
            new[] { "phi-4-mini", "qwen2.5-coder-7b" });

        Assert.Equal("phi-4-mini", result);
        Assert.Equal(new[] { "Select a model:" }, prompts.PromptsAsked);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfirmAsync_ReturnsEnqueuedAnswer()
    {
        var prompts = new TestPromptService().EnqueueConfirm(true);

        var result = await prompts.ConfirmAsync("Delete cache?");

        Assert.True(result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TextInputAsync_ReturnsEnqueuedAnswer()
    {
        var prompts = new TestPromptService().EnqueueText("a fast coding model");

        var result = await prompts.TextInputAsync("Describe what you need:");

        Assert.Equal("a fast coding model", result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SelectAsync_QueueEmpty_ThrowsHelpfulError()
    {
        var prompts = new TestPromptService();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            prompts.SelectAsync("Select a model:", new[] { "a", "b" }));

        Assert.Contains("SelectAsync", ex.Message);
        Assert.Contains("Select a model:", ex.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SelectAsync_TypeMismatch_ThrowsHelpfulError()
    {
        var prompts = new TestPromptService().EnqueueSelect(42); // int

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            prompts.SelectAsync("pick:", new[] { "a", "b" }));

        Assert.Contains("Int32", ex.Message);
        Assert.Contains("String", ex.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfirmAsync_QueueEmpty_ThrowsHelpfulError()
    {
        var prompts = new TestPromptService();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            prompts.ConfirmAsync("Proceed?"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TextInputAsync_QueueEmpty_ThrowsHelpfulError()
    {
        var prompts = new TestPromptService();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            prompts.TextInputAsync("Name:"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PromptsAreReturnedInFifoOrder()
    {
        var prompts = new TestPromptService()
            .EnqueueText("first")
            .EnqueueText("second");

        Assert.Equal("first", await prompts.TextInputAsync("a"));
        Assert.Equal("second", await prompts.TextInputAsync("b"));
        Assert.Equal(new[] { "a", "b" }, prompts.PromptsAsked);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CancellationToken_CancelledBeforeCall_Throws()
    {
        var prompts = new TestPromptService().EnqueueConfirm(true);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            prompts.ConfirmAsync("?", cts.Token));
    }
}
