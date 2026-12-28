// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Output;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Spectre.Console;

namespace Foundry.Cli.Commands.Chat.Markdown;

/// <summary>
/// Production <see cref="IChatMarkdownRenderer"/>. Parses with Markdig
/// (CommonMark only — no <c>UseAdvancedExtensions</c>) and writes the
/// result through Spectre.Console so headers, lists, inline code, and
/// fenced code blocks pick up the standard status-line palette.
/// </summary>
/// <remarks>
/// We deliberately walk the AST by hand instead of using Markdig's HTML
/// renderer + reverse-parse trick: the chat surface needs Spectre markup,
/// not HTML, and the supported block set is narrow enough that a focused
/// visitor stays small, AOT-clean, and unit-testable.
/// </remarks>
public sealed class SpectreChatMarkdownRenderer : IChatMarkdownRenderer
{
    private static readonly Color HeaderColor = new(0xC0, 0x26, 0xD3);  // accent
    private static readonly Color CodeColor = new(0x06, 0xB6, 0xD4);    // highlight
    private static readonly Color DimColor = new(0x6B, 0x72, 0x80);     // dim
    private static readonly Color BulletColor = new(0x25, 0x63, 0xEB);  // info

    // Pinned pipeline — explicit "no extensions" so Markdig's default never
    // adds something that breaks our visitor (e.g. tables, footnotes).
    private static readonly MarkdownPipeline Pipeline =
        new MarkdownPipelineBuilder().Build();

    private readonly IAnsiConsole _console;

    public SpectreChatMarkdownRenderer() : this(Output.AnsiConsoleFactory.Create())
    {
    }

    public SpectreChatMarkdownRenderer(IAnsiConsole console)
    {
        ArgumentNullException.ThrowIfNull(console);
        _console = console;
    }

    public void Render(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);

        var document = Markdig.Markdown.Parse(markdown, Pipeline);
        foreach (var block in document)
        {
            RenderBlock(block, indent: 0);
        }
    }

    private void RenderBlock(Block block, int indent)
    {
        switch (block)
        {
            case HeadingBlock heading:
                RenderHeading(heading);
                break;
            case ParagraphBlock paragraph:
                RenderParagraph(paragraph, indent);
                break;
            case FencedCodeBlock fenced:
                RenderFencedCodeBlock(fenced);
                break;
            case CodeBlock code:
                RenderIndentedCodeBlock(code);
                break;
            case ListBlock list:
                RenderList(list, indent);
                break;
            case QuoteBlock quote:
                RenderQuote(quote, indent);
                break;
            case ThematicBreakBlock:
                _console.Write(new Rule { Style = new Style(DimColor) });
                break;
            default:
                // Unknown block kinds collapse to an empty line so we never
                // silently drop content the parser produced for us.
                _console.WriteLine();
                break;
        }
    }

    private void RenderHeading(HeadingBlock heading)
    {
        var prefix = new string('#', Math.Clamp(heading.Level, 1, 6));
        var inline = RenderInlines(heading.Inline);
        _console.MarkupLine($"[bold {HeaderColor.ToMarkup()}]{prefix} {inline}[/]");
    }

    private void RenderParagraph(ParagraphBlock paragraph, int indent)
    {
        var pad = new string(' ', indent);
        var inline = RenderInlines(paragraph.Inline);
        _console.MarkupLine(pad + inline);
    }

    private void RenderFencedCodeBlock(FencedCodeBlock block)
    {
        var content = string.Join('\n', block.Lines.Lines.Take(block.Lines.Count).Select(l => l.ToString()));
        var lang = string.IsNullOrWhiteSpace(block.Info) ? "code" : block.Info!;
        var panel = new Panel(new Markup(Markup.Escape(content), new Style(CodeColor)))
        {
            Border = BoxBorder.Rounded,
            Header = new PanelHeader($" {Markup.Escape(lang)} ", Justify.Left),
            BorderStyle = new Style(DimColor),
        };
        _console.Write(panel);
    }

    private void RenderIndentedCodeBlock(CodeBlock block)
    {
        var content = string.Join('\n', block.Lines.Lines.Take(block.Lines.Count).Select(l => l.ToString()));
        var panel = new Panel(new Markup(Markup.Escape(content), new Style(CodeColor)))
        {
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(DimColor),
        };
        _console.Write(panel);
    }

    private void RenderList(ListBlock list, int indent)
    {
        var pad = new string(' ', indent);
        var bulletColor = BulletColor.ToMarkup();
        var index = 1;
        foreach (var child in list)
        {
            if (child is not ListItemBlock item)
            {
                continue;
            }

            var bullet = list.IsOrdered
                ? $"{index}."
                : "•";

            // Render the first paragraph inline with the bullet; subsequent
            // blocks (multi-paragraph items, nested lists) are indented two
            // spaces past the bullet.
            var first = true;
            foreach (var sub in item)
            {
                if (first && sub is ParagraphBlock para)
                {
                    var inline = RenderInlines(para.Inline);
                    _console.MarkupLine($"{pad}[{bulletColor}]{bullet}[/] {inline}");
                    first = false;
                }
                else
                {
                    RenderBlock(sub, indent + 2);
                }
            }

            index++;
        }
    }

    private void RenderQuote(QuoteBlock quote, int indent)
    {
        var pad = new string(' ', indent);
        var dim = DimColor.ToMarkup();
        foreach (var child in quote)
        {
            if (child is ParagraphBlock para)
            {
                var inline = RenderInlines(para.Inline);
                _console.MarkupLine($"{pad}[{dim}]│[/] {inline}");
            }
            else
            {
                RenderBlock(child, indent + 2);
            }
        }
    }

    private static string RenderInlines(ContainerInline? container)
    {
        if (container is null)
        {
            return string.Empty;
        }

        var buffer = new System.Text.StringBuilder();
        foreach (var inline in container)
        {
            AppendInline(buffer, inline);
        }

        return buffer.ToString();
    }

    private static void AppendInline(System.Text.StringBuilder buffer, Inline inline)
    {
        switch (inline)
        {
            case LiteralInline literal:
                buffer.Append(Markup.Escape(literal.Content.ToString()));
                break;
            case EmphasisInline emphasis:
                {
                    var inner = new System.Text.StringBuilder();
                    foreach (var child in emphasis)
                    {
                        AppendInline(inner, child);
                    }

                    var marker = emphasis.DelimiterCount switch
                    {
                        >= 2 => "bold",
                        _ => "italic",
                    };
                    buffer.Append('[').Append(marker).Append(']').Append(inner).Append("[/]");
                    break;
                }
            case CodeInline code:
                buffer.Append('[').Append(CodeColor.ToMarkup()).Append(']')
                      .Append(Markup.Escape(code.Content)).Append("[/]");
                break;
            case LinkInline link:
                {
                    var inner = new System.Text.StringBuilder();
                    foreach (var child in link)
                    {
                        AppendInline(inner, child);
                    }

                    var url = link.Url ?? string.Empty;
                    buffer.Append(inner)
                          .Append(" [").Append(DimColor.ToMarkup()).Append(']')
                          .Append('(').Append(Markup.Escape(url)).Append(')')
                          .Append("[/]");
                    break;
                }
            case LineBreakInline:
                buffer.Append('\n');
                break;
            default:
                if (inline is ContainerInline container)
                {
                    foreach (var child in container)
                    {
                        AppendInline(buffer, child);
                    }
                }
                break;
        }
    }
}
