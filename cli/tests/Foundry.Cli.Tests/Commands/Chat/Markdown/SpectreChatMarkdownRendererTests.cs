// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat.Markdown;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Chat.Markdown;

[Trait("Category", "Unit")]
public class SpectreChatMarkdownRendererTests
{
    [Fact]
    public void Render_HeadingProducesPrefixedOutput()
    {
        var output = Render("# Hello");
        Assert.Contains("# Hello", output);
    }

    [Fact]
    public void Render_BoldAndItalicAreEmitted()
    {
        var output = Render("This is **bold** and *italic*.");
        Assert.Contains("bold", output);
        Assert.Contains("italic", output);
    }

    [Fact]
    public void Render_InlineCodeIsEscaped()
    {
        var output = Render("Use `dotnet build` to compile.");
        Assert.Contains("dotnet build", output);
    }

    [Fact]
    public void Render_FencedCodeBlock_RendersInsidePanel()
    {
        var output = Render("```python\nprint('hello')\n```\n");
        Assert.Contains("python", output);
        Assert.Contains("print", output);
    }

    [Fact]
    public void Render_BulletList_ProducesBulletGlyphs()
    {
        var output = Render("- one\n- two\n- three\n");
        Assert.Contains("one", output);
        Assert.Contains("two", output);
        Assert.Contains("three", output);
        Assert.Contains("•", output);
    }

    [Fact]
    public void Render_OrderedList_ProducesNumbers()
    {
        var output = Render("1. first\n2. second\n");
        Assert.Contains("1.", output);
        Assert.Contains("2.", output);
    }

    [Fact]
    public void Render_LiteralBracketDoesNotCorruptMarkup()
    {
        // A naked '[' would crash Spectre.Markup if not escaped.
        var output = Render("Array[0] is the first element.");
        Assert.Contains("Array[0]", output);
    }

    private static string Render(string markdown)
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = false;
        console.Profile.Width = 200;
        var sut = new SpectreChatMarkdownRenderer(console);
        sut.Render(markdown);
        return console.Output;
    }
}
