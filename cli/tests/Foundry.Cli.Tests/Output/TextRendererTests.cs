// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.RegularExpressions;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Spectre.Console;
using Spectre.Console.Testing;
using AnsiConsoleFactory = Foundry.Cli.Output.AnsiConsoleFactory;
using TextRenderer = Foundry.Cli.Output.TextRenderer;

namespace Foundry.Cli.Tests.Output;

public class TextRendererTests
{
    // Strips Spectre/ANSI escape sequences so snapshot comparisons stay portable
    // across hosts that auto-detect different colour systems.
    private static readonly Regex AnsiRegex = new(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.Compiled);
    private static string StripAnsi(string s) => AnsiRegex.Replace(s, string.Empty);

    private static (TextRenderer Renderer, TestConsole Console, StringWriter JsonWriter) Create()
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Capabilities.ColorSystem = Spectre.Console.ColorSystem.TrueColor;
        var jsonWriter = new StringWriter();
        return (new TextRenderer(console, jsonWriter), console, jsonWriter);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderSuccess_EmitsGlyphLabelAndMessage()
    {
        var (renderer, console, _) = Create();

        renderer.RenderSuccess("Model loaded");

        var plain = StripAnsi(console.Output);
        Assert.Contains("●", plain);
        Assert.Contains("success:", plain);
        Assert.Contains("Model loaded", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderWarning_UsesAmberTriangle()
    {
        var (renderer, console, _) = Create();

        renderer.RenderWarning("Memory tight");

        var plain = StripAnsi(console.Output);
        Assert.Contains("▲", plain);
        Assert.Contains("warning:", plain);
        Assert.Contains("Memory tight", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderInfo_UsesBlueSquareWithNoteLabel()
    {
        var (renderer, console, _) = Create();

        renderer.RenderInfo("Server running on port 5273");

        var plain = StripAnsi(console.Output);
        Assert.Contains("■", plain);
        Assert.Contains("note:", plain);
        Assert.Contains("Server running on port 5273", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderError_EmitsRedDotErrorLabelMessageAndHint()
    {
        var (renderer, console, _) = Create();

        renderer.RenderError(new ModelNotFoundException("phi-5-mini"));

        var plain = StripAnsi(console.Output);
        Assert.Contains("●", plain);
        Assert.Contains("error:", plain);
        Assert.Contains("phi-5-mini", plain);
        Assert.Contains("Hint:", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderError_NoHint_OmitsHintLine()
    {
        var (renderer, console, _) = Create();

        renderer.RenderError(new FoundryException(ErrorCode.InternalError, "boom"));

        var plain = StripAnsi(console.Output);
        Assert.Contains("error:", plain);
        Assert.Contains("boom", plain);
        Assert.DoesNotContain("Hint:", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderError_Cancelled_EmitsNothing()
    {
        var (renderer, console, _) = Create();

        renderer.RenderError(new FoundryException(ErrorCode.Cancelled, "cancelled"));

        Assert.Empty(console.Output);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderError_NeverEmitsStackTrace()
    {
        var (renderer, console, _) = Create();
        FoundryException? caught = null;
        try { throw new ServerException("boom"); }
        catch (FoundryException ex) { caught = ex; }

        renderer.RenderError(caught!);

        var plain = StripAnsi(console.Output);
        Assert.DoesNotContain(" at ", plain);
        Assert.DoesNotContain("Foundry.Cli", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderError_WithMarkupCharsInMessage_DoesNotCrashAndPrintsLiteral()
    {
        // A model name like "[brand]/foo" must not be reinterpreted by Spectre's
        // markup parser — we escape user/SDK strings before rendering.
        var (renderer, console, _) = Create();

        renderer.RenderError(new FoundryException(ErrorCode.InternalError, "weird [name] failed"));

        var plain = StripAnsi(console.Output);
        Assert.Contains("[name]", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderTable_RendersHeadersAndRows()
    {
        var (renderer, console, _) = Create();
        var rows = new[] { ("phi-4-mini", "3.2 GB"), ("qwen-coder", "7.1 GB") };
        var cols = new[]
        {
            new TableColumn<(string Name, string Size)>("Model", r => r.Name),
            new TableColumn<(string Name, string Size)>("Size", r => r.Size),
        };

        renderer.RenderTable(rows, cols);

        var plain = StripAnsi(console.Output);
        Assert.Contains("Model", plain);
        Assert.Contains("Size", plain);
        Assert.Contains("phi-4-mini", plain);
        Assert.Contains("3.2 GB", plain);
        Assert.Contains("qwen-coder", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderTable_DefaultBorder_UsesUnicodeBoxDrawing()
    {
        var (renderer, console, _) = Create();
        var rows = new[] { "x" };
        var cols = new[] { new TableColumn<string>("Col", r => r) };

        renderer.RenderTable(rows, cols);

        var plain = StripAnsi(console.Output);
        // Rounded border uses U+256D / U+2570 corners.
        Assert.Contains("╭", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderTable_AsciiBorder_EmitsOnlyAscii_ForPipedStdout()
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = false;
        var jsonWriter = new StringWriter();
        var renderer = new TextRenderer(console, jsonWriter, useAsciiTable: true);
        var rows = new[] { "x" };
        var cols = new[] { new TableColumn<string>("Col", r => r) };

        renderer.RenderTable(rows, cols);

        var output = console.Output;
        Assert.DoesNotContain("╭", output);
        Assert.DoesNotContain("─", output);
        Assert.Contains("+", output);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderTable_WithMarkupInCell_EscapesIt()
    {
        var (renderer, console, _) = Create();
        var rows = new[] { "[Cached]" };
        var cols = new[] { new TableColumn<string>("Status", r => r) };

        renderer.RenderTable(rows, cols);

        var plain = StripAnsi(console.Output);
        Assert.Contains("[Cached]", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderJson_EvenInTextMode_WritesJsonToFallbackWriter()
    {
        var (renderer, console, jsonWriter) = Create();

        renderer.RenderJson(new SampleRow("alpha", 1), TextRendererSampleJsonContext.Default.SampleRow);

        // RenderJson is the explicit "give me JSON" opt-in — text channel must
        // stay quiet; structured payload goes to the JSON writer.
        Assert.Empty(console.Output);
        Assert.Contains("\"Name\"", jsonWriter.ToString());
        Assert.Contains("alpha", jsonWriter.ToString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RenderProgressAsync_RunsWorkAndCompletesWithoutThrowing()
    {
        // Spectre's Progress renders to a live (interactive) console; on the
        // TestConsole used here it produces no visible output, but the work
        // delegate must still run to completion. That's what we pin: no hang,
        // no exception, reporter callable from inside the work.
        var (renderer, _, _) = Create();
        var sawCallback = false;

        await renderer.RenderProgressAsync("Downloading phi", (reporter, _) =>
        {
            reporter.Report(25, "warming up");
            reporter.Report(75);
            sawCallback = true;
            return Task.CompletedTask;
        });

        Assert.True(sawCallback);
    }
}

public class AnsiConsoleFactoryTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void NoColorEnvVar_ProducesUncoloredOutput()
    {
        var writer = new StringWriter();
        var console = AnsiConsoleFactory.Create(writer, noColor: "1", forceColor: null);

        console.Markup("[red]boom[/]");

        // No ANSI escape bytes should ever appear when no-color is requested.
        Assert.DoesNotContain('\x1b', writer.ToString());
        Assert.Contains("boom", writer.ToString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void NoColorEmptyString_StillDisablesColor()
    {
        // no-color.org: any value (including empty) disables colour.
        var writer = new StringWriter();
        var console = AnsiConsoleFactory.Create(writer, noColor: string.Empty, forceColor: null);

        console.Markup("[red]boom[/]");

        Assert.DoesNotContain('\x1b', writer.ToString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForceColorEnvVar_EmitsAnsiEvenForNonTtyWriter()
    {
        // StringWriter is not a TTY — without forcing, Spectre would suppress
        // ANSI. With FOUNDRYLOCAL_FORCE_COLOR set, ANSI must appear.
        var writer = new StringWriter();
        var console = AnsiConsoleFactory.Create(writer, noColor: null, forceColor: "1");

        console.Markup("[red]boom[/]");

        Assert.Contains('\x1b', writer.ToString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void NoColorWinsOverForceColor()
    {
        var writer = new StringWriter();
        var console = AnsiConsoleFactory.Create(writer, noColor: "1", forceColor: "1");

        console.Markup("[red]boom[/]");

        Assert.DoesNotContain('\x1b', writer.ToString());
    }
}

public sealed class SampleRow
{
    public string Name { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public SampleRow() { }
    public SampleRow(string name, long size) { Name = name; SizeBytes = size; }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(SampleRow))]
internal partial class TextRendererSampleJsonContext : System.Text.Json.Serialization.JsonSerializerContext
{
}
