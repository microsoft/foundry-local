// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Cli.Sdk;
using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Cli.Tests.Output;

/// <summary>
/// Verifies the DI composition root selects the right <see cref="IOutputRenderer"/>
/// per <c>--output</c> mode and exposes <see cref="IPromptService"/> regardless.
/// </summary>
public class RendererSelectionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigureServices_DefaultMode_ResolvesTextRenderer()
    {
        using var services = Program.ConfigureServices();
        var renderer = services.GetRequiredService<IOutputRenderer>();
        Assert.IsType<Foundry.Cli.Output.TextRenderer>(renderer);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigureServices_TextMode_ResolvesTextRenderer()
    {
        using var services = Program.ConfigureServices(OutputMode.Text);
        Assert.IsType<Foundry.Cli.Output.TextRenderer>(services.GetRequiredService<IOutputRenderer>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigureServices_JsonMode_ResolvesJsonRenderer()
    {
        using var services = Program.ConfigureServices(OutputMode.Json);
        Assert.IsType<JsonRenderer>(services.GetRequiredService<IOutputRenderer>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigureServices_OutputRendererIsSingleton()
    {
        using var services = Program.ConfigureServices(OutputMode.Json);
        var first = services.GetRequiredService<IOutputRenderer>();
        var second = services.GetRequiredService<IOutputRenderer>();
        Assert.Same(first, second);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigureServices_RegistersPromptService()
    {
        using var services = Program.ConfigureServices();
        var prompts = services.GetRequiredService<IPromptService>();
        Assert.IsType<Foundry.Cli.Prompts.SpectrePromptService>(prompts);
    }

    /// <summary>
    /// DI selection: text mode must override the default null EP-progress
    /// reporter with the Spectre-backed one so first-run EP downloads render
    /// a live progress widget.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigureServices_TextMode_OverridesEpProgressReporterWithSpectreImplementation()
    {
        using var services = Program.ConfigureServices(OutputMode.Text);
        var reporter = services.GetRequiredService<IEpDownloadProgressReporter>();
        Assert.IsType<SpectreEpDownloadProgressReporter>(reporter);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigureServices_JsonMode_KeepsNullEpProgressReporter()
    {
        using var services = Program.ConfigureServices(OutputMode.Json);
        var reporter = services.GetRequiredService<IEpDownloadProgressReporter>();
        // Intermediate progress would corrupt the JSON envelope, so JSON mode
        // must NOT override with the Spectre reporter — the default null
        // implementation registered by the daemon-client composition wins.
        Assert.IsNotType<SpectreEpDownloadProgressReporter>(reporter);
        Assert.Equal(
            "Foundry.Core.Sdk.NullEpDownloadProgressReporter",
            reporter.GetType().FullName);
    }

    /// <summary>
    /// End-to-end check that errors funneled through the centralized handler
    /// come out as the canonical JSON envelope when <c>--output json</c> is set.
    /// This is the harness equivalent of "foundry model list --output json |
    /// ConvertFrom-Json succeeds" called for in 1.3.4.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task Invoke_UnknownCommandWithJsonMode_EmitsErrorEnvelope()
    {
        using var writer = new StringWriter();
        var exitCode = await Program.InvokeAsync(["--output", "json", "bogus"], writer);

        Assert.Equal(2, exitCode);
        var line = writer.ToString().Trim();
        // Must be parseable as a single JSON object (the "ConvertFrom-Json
        // succeeds" requirement) and must conform to the canonical error envelope.
        using var doc = JsonDocument.Parse(line);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("UNKNOWN_COMMAND", error.GetProperty("code").GetString());
        Assert.Contains("bogus", error.GetProperty("message").GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Invoke_UnknownCommandWithDefaultMode_EmitsTextError()
    {
        using var writer = new StringWriter();
        var exitCode = await Program.InvokeAsync(["bogus"], writer);

        Assert.Equal(2, exitCode);
        var output = writer.ToString();
        // Text mode never emits raw JSON envelopes.
        Assert.DoesNotContain("\"error\"", output);
        Assert.Contains("error:", output);
    }
}
