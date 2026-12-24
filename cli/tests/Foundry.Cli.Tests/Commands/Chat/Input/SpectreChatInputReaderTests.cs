// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Foundry.Cli.Commands.Chat.Input;
using Spectre.Console;
using Spectre.Console.Rendering;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Chat.Input;

[Trait("Category", "Unit")]
public class SpectreChatInputReaderTests
{
    [Fact]
    public async Task ReadAsync_RedirectedStdin_FallsBackToReadLine()
    {
        var console = NewConsole();
        var driver = new ScriptedDriver(isRedirected: true, line: "hello world");
        var sut = new SpectreChatInputReader(console, driver);

        var line = await sut.ReadAsync();

        Assert.Equal("hello world", line);
        // Pipe mode skips the placeholder and just shows the chevron.
        Assert.Contains("❯", console.Output);
        Assert.Equal(1, CountOccurrences(console.Output, "❯"));
        Assert.DoesNotContain("Type a message", console.Output);
        Assert.Contains("hello world", console.Output);
        Assert.Equal(1, CountOccurrences(console.Output, "hello world"));
        Assert.DoesNotContain("\u001b[1A", console.Output);
    }

    [Fact]
    public async Task ReadAsync_RedirectedStdin_ReturnsNullOnEof()
    {
        var console = NewConsole();
        var driver = new ScriptedDriver(isRedirected: true);
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Null(await sut.ReadAsync());
        Assert.EndsWith("\n", console.Output);
    }

    [Theory]
    [InlineData("redirected")]
    [InlineData("non-ansi")]
    [InlineData("missing-geometry")]
    [InlineData("read-key-failure")]
    public async Task ReadAsync_LineFallback_CancelsWithoutWaitingForNewline(string mode)
    {
        var console = NewConsole();
        console.Profile.Capabilities.Ansi = mode != "non-ansi";
        using var cancellation = new CancellationTokenSource();
        using var releaseRead = new ManualResetEventSlim();
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = new ScriptedDriver(
            isRedirected: mode == "redirected",
            line: "must not submit",
            cursorPositionAvailable: mode != "missing-geometry")
        {
            BeforeReadLine = () =>
            {
                readStarted.SetResult();
                releaseRead.Wait();
            },
        };
        var sut = new SpectreChatInputReader(console, driver);
        var read = Task.Run(() => sut.ReadAsync(cancellation.Token));

        try
        {
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => read.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.DoesNotContain("must not submit", console.Output);
        }
        finally
        {
            releaseRead.Set();
            try
            {
                await read.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_Interactive_CancellationFinishesPromptLine(bool typedInput)
    {
        var console = new VirtualTerminalConsole(width: 80);
        using var cts = new CancellationTokenSource();
        var driver = new ScriptedDriver(
            isRedirected: false,
            geometryProvider: () => console.Terminal.Geometry)
        {
            BeforeReadKey = () =>
            {
                cts.Cancel();
                if (!typedInput)
                {
                    cts.Token.ThrowIfCancellationRequested();
                }
            },
        };
        if (typedInput)
        {
            driver.Type("x");
        }
        var sut = new SpectreChatInputReader(console, driver);

        await Assert.ThrowsAsync<OperationCanceledException>(() => sut.ReadAsync(cts.Token));

        Assert.EndsWith("\n", console.Output);
        Assert.Equal(
            typedInput ? (3, 1) : (2, 1),
            console.Terminal.PositionBeforeFinalNewLine);
        Assert.DoesNotContain("Type a message...", console.Terminal.VisibleText);
    }

    [Fact]
    public async Task ReadAsync_HonoursPreCancelledToken()
    {
        var console = NewConsole();
        var driver = new ScriptedDriver(isRedirected: false);
        var sut = new SpectreChatInputReader(console, driver);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await sut.ReadAsync(cts.Token));
    }

    [Fact]
    public async Task ReadAsync_Interactive_MissingCursorOriginFallsBackToReadLine()
    {
        var console = NewConsole();
        var driver = new ScriptedDriver(
            isRedirected: false,
            line: "fallback",
            lineEcho: line => console.WriteLine(line),
            cursorPositionAvailable: false);
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("fallback", await sut.ReadAsync());
        Assert.Equal(1, driver.CursorPositionReads);
        Assert.Contains("❯ fallback", console.Output);
        Assert.Equal(1, CountOccurrences(console.Output, "❯"));
        Assert.Equal(1, CountOccurrences(console.Output, "fallback"));
        Assert.EndsWith("\n", console.Output);
    }

    [Fact]
    public async Task ReadAsync_AttachedNonAnsiTerminal_DoesNotEchoReadLineTwice()
    {
        var console = NewConsole();
        console.Profile.Capabilities.Ansi = false;
        var driver = new ScriptedDriver(
            isRedirected: false,
            line: "fallback",
            lineEcho: line => console.WriteLine(line));
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("fallback", await sut.ReadAsync());
        Assert.Equal(1, driver.ReadLineCalls);
        Assert.Equal(1, CountOccurrences(console.Output, "❯"));
        Assert.Equal(1, CountOccurrences(console.Output, "fallback"));
    }

    [Fact]
    public async Task ReadAsync_Interactive_ErasesPlaceholderAndAcceptsTypedInput()
    {
        var console = new VirtualTerminalConsole(width: 80);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("hi")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        var line = await sut.ReadAsync();

        Assert.Equal("hi", line);
        // Placeholder appears in the rendered output before being wiped...
        Assert.Contains("Type a message", console.Output);
        // ...and the typed text shows up too.
        Assert.Contains("hi", console.Output);
    }

    [Fact]
    public async Task ReadAsync_Interactive_BackspaceDeletesLastCharacter()
    {
        var console = new VirtualTerminalConsole(width: 80);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("hello")
            .Backspace()
            .Backspace()
            .Type("p")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        var line = await sut.ReadAsync();

        Assert.Equal("help", line);
    }

    [Fact]
    public async Task ReadAsync_Interactive_BackspaceOnEmptyBufferIsNoop()
    {
        var console = new VirtualTerminalConsole(width: 80);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Backspace()
            .Backspace()
            .Type("ok")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        var line = await sut.ReadAsync();

        Assert.Equal("ok", line);
    }

    [Theory]
    [InlineData(ConsoleKey.C)]
    [InlineData(ConsoleKey.D)]
    [InlineData(ConsoleKey.Z)]
    public async Task ReadAsync_Interactive_ExitControlKeyFinishesPromptLine(ConsoleKey key)
    {
        var console = new VirtualTerminalConsole(width: 80);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("ignored")
            .CtrlPlus(key);
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Null(await sut.ReadAsync());
        Assert.EndsWith("\n", console.Output);
    }

    [Fact]
    public async Task ReadAsync_Interactive_LeftRightInsertAndBackspaceUseCaret()
    {
        var console = new VirtualTerminalConsole(width: 80);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("heloXpost")
            .Left(6)
            .Type("l")
            .Right(2)
            .Backspace()
            .Type(" ")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("hello post", await sut.ReadAsync());
    }

    [Fact]
    public async Task ReadAsync_Interactive_LeftAndRightAtBoundariesAreNoops()
    {
        var console = new VirtualTerminalConsole(width: 80);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Left()
            .Backspace()
            .Type("ok")
            .Left(2)
            .Backspace()
            .Right(2)
            .Right()
            .Type("!")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("ok!", await sut.ReadAsync());
    }

    [Fact]
    public async Task ReadAsync_Interactive_CtrlVInsertsClipboardAtCaretWithoutSubmitting()
    {
        var console = new VirtualTerminalConsole(width: 80);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: "-PASTED-",
                geometryProvider: () => console.Terminal.Geometry)
            .Type("prepost")
            .Left(4)
            .CtrlPlus(ConsoleKey.V)
            .Right(4)
            .Type("!")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("pre-PASTED-post!", await sut.ReadAsync());
        Assert.Equal(1, driver.ClipboardReads);
    }

    [Fact]
    public async Task ReadAsync_Interactive_LongPastePreservesGraphemeCaretNavigation()
    {
        var console = new VirtualTerminalConsole(width: 120);
        var pasted = string.Concat(Enumerable.Repeat("a\u0301", 500));
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: pasted,
                geometryProvider: () => console.Terminal.Geometry)
            .CtrlPlus(ConsoleKey.V)
            .Left()
            .Backspace()
            .Right()
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(string.Concat(Enumerable.Repeat("a\u0301", 499)), await sut.ReadAsync());
    }

    [Theory]
    [InlineData(400, true, 200, 1, 0)]
    [InlineData(2_000, false, 25, 24, 24)]
    [InlineData(2_000, true, 25, 24, 24)]
    public async Task ReadAsync_Interactive_LongInputSubmitsExactText(
        int length,
        bool paste,
        int height,
        int initialTop,
        int expectedReservedRows)
    {
        var text = new string('x', length);
        var console = new VirtualTerminalConsole(
            width: 80,
            height: height,
            initialPosition: (0, initialTop));
        var driver = new ScriptedDriver(
            isRedirected: false,
            clipboardText: text,
            geometryProvider: () => console.Terminal.Geometry,
            rowReserver: console.Terminal.ReserveRows);
        if (paste)
        {
            driver.CtrlPlus(ConsoleKey.V);
        }
        else
        {
            driver.Type(text);
        }

        driver.Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(text, await sut.ReadAsync());
        Assert.Equal(paste ? 1 : 0, driver.ClipboardReads);
        Assert.Equal(expectedReservedRows, driver.RowsReserved);
        Assert.All(
            console.Terminal.CursorPositionsSet,
            position =>
            {
                Assert.InRange(position.Left, 0, 79);
                Assert.InRange(position.Top, 0, height - 1);
            });
    }

    [Fact]
    public async Task ReadAsync_Interactive_VirtualizedCaretEditsBeginningMiddleAndEnd()
    {
        var text = string.Concat(
            Enumerable.Range(0, 2_000)
                .Select(index => (char)('a' + (index % 26))));
        var expected = text
            .Insert(1, "A")
            .Insert(1_001, "B")
            .Insert(2_001, "C");
        var console = new VirtualTerminalConsole(
            width: 80,
            height: 25,
            initialPosition: (0, 24));
        var caretRows = new List<int>();
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: text,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Left(1_999)
            .Action(() => caretRows.Add(console.Terminal.CursorPosition.Top))
            .Type("A")
            .Right(999)
            .Action(() => caretRows.Add(console.Terminal.CursorPosition.Top))
            .Type("B")
            .Right(999)
            .Action(() => caretRows.Add(console.Terminal.CursorPosition.Top))
            .Type("C")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(expected, await sut.ReadAsync());
        Assert.Equal(3, caretRows.Distinct().Count());
        Assert.All(caretRows, row => Assert.InRange(row, 0, 24));
    }

    [Fact]
    public async Task ReadAsync_Interactive_VirtualizedCaretReturningToBeginningRestoresPrompt()
    {
        var text = new string('x', 2_000);
        var console = new VirtualTerminalConsole(
            width: 80,
            height: 25,
            initialPosition: (0, 24));
        string? virtualizedPromptCell = null;
        string? promptCell = null;
        string? promptSpacingCell = null;
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: text,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Action(() => virtualizedPromptCell = console.Terminal.Cell(0, 0))
            .Left(text.Length)
            .Action(() =>
            {
                promptCell = console.Terminal.Cell(0, 0);
                promptSpacingCell = console.Terminal.Cell(1, 0);
            })
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(text, await sut.ReadAsync());
        Assert.Equal("x", virtualizedPromptCell);
        Assert.Equal(ChatInputUx.PromptGlyph, promptCell);
        Assert.Equal(" ", promptSpacingCell);
        Assert.Equal(24, driver.RowsReserved);
    }

    [Fact]
    public async Task ReadAsync_Interactive_HomeEndNavigateWholeGraphemes()
    {
        var console = new VirtualTerminalConsole(width: 80);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Key(ConsoleKey.Home, '\0')
            .Key(ConsoleKey.End, '\0')
            .Type("e\u0301界😀")
            .Key(ConsoleKey.Home, '\0')
            .Action(() => Assert.Equal((2, 1), console.Terminal.CursorPosition))
            .Type("A")
            .Key(ConsoleKey.End, '\0')
            .Action(() => Assert.Equal((8, 1), console.Terminal.CursorPosition))
            .Backspace()
            .Type("Z")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("Ae\u0301界Z", await sut.ReadAsync());
    }

    [Theory]
    [InlineData(12)]
    [InlineData(40)]
    [InlineData(80)]
    public async Task ReadAsync_Interactive_VirtualizedHintTracksHomeEndAndClearsOnSubmit(int width)
    {
        var text = new string('x', 2_000);
        var console = new VirtualTerminalConsole(
            width: width,
            height: 8,
            initialPosition: (0, 7));
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: text,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Action(() =>
            {
                Assert.StartsWith("^ more", console.Terminal.ReadCells((0, 7), width));
                Assert.True(console.Terminal.Cell(width - 1, 7) is null or " ");
            })
            .Key(ConsoleKey.Home, '\0')
            .Action(() =>
            {
                Assert.Equal((2, 0), console.Terminal.CursorPosition);
                Assert.StartsWith("v more", console.Terminal.ReadCells((0, 7), width));
                Assert.Equal(ChatInputUx.PromptGlyph, console.Terminal.Cell(0, 0));
            })
            .Right(1_000)
            .Action(() => Assert.StartsWith("^v more", console.Terminal.ReadCells((0, 7), width)))
            .Key(ConsoleKey.Home, '\0')
            .Type("A")
            .Key(ConsoleKey.End, '\0')
            .Action(() => Assert.StartsWith("^ more", console.Terminal.ReadCells((0, 7), width)))
            .Type("Z")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal($"A{text}Z", await sut.ReadAsync());
        Assert.DoesNotContain("more", console.Terminal.ReadCells((0, 7), width));
        Assert.Equal(7, driver.RowsReserved);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    public async Task ReadAsync_Interactive_NarrowViewportHintNeverWritesBottomRight(int width)
    {
        var text = new string('x', 100);
        var console = new VirtualTerminalConsole(
            width: width,
            height: 8,
            initialPosition: (0, 7));
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: text,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .Action(console.Terminal.ResetOperations)
            .CtrlPlus(ConsoleKey.V)
            .Action(() => Assert.Equal("^", console.Terminal.Cell(0, 7)))
            .Key(ConsoleKey.Home, '\0')
            .Action(() => Assert.Equal("v", console.Terminal.Cell(0, 7)))
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(text, await sut.ReadAsync());
        Assert.DoesNotContain(
            console.Terminal.WriteOperations,
            operation => operation.Position == (width - 1, 7));
    }

    [Fact]
    public async Task ReadAsync_Interactive_VirtualizedHintClearsWhenInputFitsAgain()
    {
        var console = new VirtualTerminalConsole(
            width: 30,
            height: 4,
            initialPosition: (0, 3));
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: new string('x', 150),
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Action(() => Assert.Contains("more", console.Terminal.VisibleText));
        for (var index = 0; index < 145; index++)
        {
            driver.Backspace();
        }

        driver.Action(() =>
        {
            Assert.DoesNotContain("more", console.Terminal.VisibleText);
            Assert.Equal((7, 0), console.Terminal.CursorPosition);
            Assert.Equal("xxxxx", console.Terminal.ReadCells((2, 0), 5));
            Assert.All(console.Terminal.CellsAfter((0, 3), 30), cell => Assert.True(cell is null or " "));
        }).Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("xxxxx", await sut.ReadAsync());
    }

    [Theory]
    [InlineData(17)]
    [InlineData(54)]
    [InlineData(2026)]
    public async Task ReadAsync_Interactive_RandomizedEditsMatchIndependentScreenModel(int seed)
    {
        const int height = 8;
        var width = 17;
        var console = new VirtualTerminalConsole(
            width: width,
            height: height,
            initialPosition: (0, height - 1));
        var elements = Enumerable.Range(0, 300)
            .Select(index => ((char)('a' + index % 26)).ToString())
            .ToList();
        var caret = elements.Count;
        var clipboard = string.Concat(elements);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardReader: () => clipboard,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Action(() => AssertScreen(-1));
        var random = new Random(seed);
        string[] insertions = ["a", "Z", " ", "[", "]", "界", "😀", "e\u0301"];
        int[] widths = [12, 17, 25, 40];
        for (var step = 0; step < 600; step++)
        {
            var currentStep = step;
            switch (random.Next(8))
            {
                case 0:
                case 1:
                    var inserted = insertions[random.Next(insertions.Length)];
                    driver.Action(() => clipboard = inserted)
                        .CtrlPlus(ConsoleKey.V)
                        .Action(() => elements.Insert(caret++, inserted));
                    break;
                case 2:
                    driver.Backspace().Action(() =>
                    {
                        if (caret > 0)
                        {
                            elements.RemoveAt(--caret);
                        }
                    });
                    break;
                case 3:
                    driver.Left().Action(() => caret = Math.Max(0, caret - 1));
                    break;
                case 4:
                    driver.Right().Action(() => caret = Math.Min(elements.Count, caret + 1));
                    break;
                case 5:
                    driver.Key(ConsoleKey.Home, '\0').Action(() => caret = 0);
                    break;
                case 6:
                    driver.Key(ConsoleKey.End, '\0').Action(() => caret = elements.Count);
                    break;
                default:
                    var nextWidth = widths[random.Next(widths.Length)];
                    driver.Action(() => console.Resize(width = nextWidth))
                        .Right()
                        .Action(() => caret = Math.Min(elements.Count, caret + 1));
                    break;
            }

            driver.Action(() => AssertScreen(currentStep));
        }

        driver.Enter();
        var sut = new SpectreChatInputReader(console, driver);
        var result = await sut.ReadAsync();

        Assert.Equal(string.Concat(elements), result);

        void AssertScreen(int step)
        {
            // Rebuild every logical cell from the document, without using the
            // editor's incremental layout or viewport-selection algorithm.
            var cells = new Dictionary<(int Left, int Top), string>();
            var positions = new List<(int Left, int Top)> { (2, 0) };
            var left = 2;
            var top = 0;
            foreach (var element in elements)
            {
                var cellWidth = element is "界" or "😀" ? 2 : 1;
                if (left + cellWidth > width)
                {
                    cells[(left, top)] = " ";
                    left = 0;
                    top++;
                }

                cells[(left, top)] = element;
                if (cellWidth == 2)
                {
                    cells[(left + 1, top)] = VirtualTerminal.WideContinuation;
                }

                left += cellWidth;
                if (left == width)
                {
                    left = 0;
                    top++;
                }

                positions.Add((left, top));
            }

            var actual = console.Terminal.CursorPosition;
            var expected = positions[caret];
            var viewportTop = expected.Top - actual.Top;
            var virtualized = top >= height;
            var visibleRows = virtualized ? height - 1 : height;
            Assert.Equal(expected.Left, actual.Left);
            Assert.InRange(viewportTop, 0, Math.Max(0, top - visibleRows + 1));
            Assert.InRange(actual.Top, 0, visibleRows - 1);
            for (var row = 0; row < visibleRows; row++)
            {
                for (var column = 0; column < width; column++)
                {
                    var logicalRow = viewportTop + row;
                    var expectedCell = cells.GetValueOrDefault((column, logicalRow), " ");
                    if (logicalRow == 0 && column < 2)
                    {
                        expectedCell = column == 0 ? ChatInputUx.PromptGlyph : " ";
                    }

                    var actualCell = console.Terminal.Cell(column, row) ?? " ";
                    Assert.True(
                        expectedCell == actualCell,
                        $"Seed {seed}, step {step}, cell ({column},{row}), viewport {viewportTop}: expected '{expectedCell}', actual '{actualCell}'.");
                }
            }
        }
    }

    [Fact]
    public async Task ReadAsync_Interactive_VirtualizedResizePreservesCaretAndText()
    {
        var text = new string('x', 2_000);
        var expected = text
            .Insert(1_000, "X")
            .Insert(1, "Y");
        var console = new VirtualTerminalConsole(
            width: 80,
            height: 25,
            initialPosition: (0, 24));
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: text,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Left(1_000)
            .Action(() => console.Resize(40))
            .Type("X")
            .Action(() => console.Resize(100))
            .Left(1_000)
            .Type("Y")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(expected, await sut.ReadAsync());
        Assert.InRange(console.Terminal.CursorPosition.Left, 0, 99);
        Assert.InRange(console.Terminal.CursorPosition.Top, 0, 24);
    }

    [Fact]
    public async Task ReadAsync_Interactive_LineAnchoredResizeBeforePastePreservesMixedWidthInput()
    {
        var chunk = "a界😀e\u0301b";
        var text = string.Concat(Enumerable.Repeat(chunk, 1_000));
        var console = new VirtualTerminalConsole(
            width: 120,
            height: 30,
            initialPosition: (0, 12),
            windowHeight: 30);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: text,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .Action(() => console.Terminal.ResizeAnchored(
                width: 70,
                height: 23,
                cursorPosition: (2, 13)))
            .CtrlPlus(ConsoleKey.V)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(text, await sut.ReadAsync());
        Assert.DoesNotContain("Type a message...", console.Terminal.VisibleText);
        Assert.All(
            console.Terminal.CursorPositionsSet,
            position =>
            {
                Assert.InRange(position.Left, 0, 69);
                Assert.InRange(position.Top, 0, 22);
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_Interactive_VirtualizedResizeAtBeginningCleansAndSubmits(
        bool editAfterResize)
    {
        var text = new string('x', 2_000);
        var console = new VirtualTerminalConsole(
            width: 80,
            height: 25,
            initialPosition: (0, 24));
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: text,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Left(text.Length)
            .Action(console.Terminal.ResetOperations)
            .Action(() => console.Resize(40));
        if (editAfterResize)
        {
            driver.Type("X")
                .Action(() =>
                {
                    Assert.True(
                        console.Terminal.Geometry.Contains(
                            console.Terminal.CursorPosition.Left,
                            console.Terminal.CursorPosition.Top));
                    Assert.True(console.Terminal.Cell(39, 24) is null or " ");
                });
        }

        driver.Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(editAfterResize ? $"X{text}" : text, await sut.ReadAsync());
        Assert.InRange(console.Terminal.PositionBeforeFinalNewLine.Left, 0, 39);
        Assert.InRange(console.Terminal.PositionBeforeFinalNewLine.Top, 0, 24);
        Assert.True(console.Terminal.Cell(39, 24) is null or " ");
        Assert.All(
            console.Terminal.CursorPositionsSet,
            position =>
            {
                Assert.InRange(position.Left, 0, 39);
                Assert.InRange(position.Top, 0, 24);
            });
    }

    [Fact]
    public async Task ReadAsync_Interactive_OneRowResizeRequiringCleanupFailsWithoutSubmitting()
    {
        var console = new VirtualTerminalConsole(
            width: 80,
            height: 1,
            initialPosition: (0, 0),
            windowHeight: 1);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .Action(() => console.Resize(19))
            .Type("x")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        await Assert.ThrowsAsync<InteractiveConsoleUnavailableException>(
            async () => await sut.ReadAsync());
        Assert.Equal(0, driver.ReadLineCalls);
    }

    [Fact]
    public async Task ReadAsync_Interactive_VirtualizedDeletionClearsStaleTail()
    {
        var text = $"{new string('x', 1_996)}TAIL";
        var expected = new string('x', 1_996);
        var console = new VirtualTerminalConsole(
            width: 80,
            height: 25,
            initialPosition: (0, 24));
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: text,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Backspace()
            .Backspace()
            .Backspace()
            .Backspace()
            .Action(() => Assert.DoesNotContain("TAIL", console.Terminal.VisibleText))
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(expected, await sut.ReadAsync());
    }

    [Fact]
    public async Task ReadAsync_Interactive_VirtualizedAppendRepaintsOnlyNewSuffix()
    {
        var text = new string('x', 2_000);
        var console = new VirtualTerminalConsole(
            width: 80,
            height: 25,
            initialPosition: (0, 24));
        var operations = default(TerminalOperationCounts);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: text,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Action(console.Terminal.ResetOperations)
            .Type("Y")
            .Action(() => operations = console.Terminal.Operations)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal($"{text}Y", await sut.ReadAsync());
        Assert.Equal(new TerminalOperationCounts(2, 1, 1), operations);
    }

    [Fact]
    public async Task ReadAsync_Interactive_VirtualizedUnicodeRetainsGraphemeBoundaries()
    {
        var text = string.Concat(Enumerable.Repeat("a界😀e\u0301", 400));
        var emojiIndex = text.LastIndexOf("😀", StringComparison.Ordinal);
        var expected = text.Remove(emojiIndex, "😀".Length).Insert(emojiIndex, "Z");
        var console = new VirtualTerminalConsole(
            width: 80,
            height: 25,
            initialPosition: (0, 24));
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: text,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Left()
            .Backspace()
            .Type("Z")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(expected, await sut.ReadAsync());
    }

    [Theory]
    [InlineData("x", 1, 1)]
    [InlineData("界", 2, 1)]
    [InlineData("😀", 2, 1)]
    [InlineData("e\u0301", 1, 2)]
    public async Task ReadAsync_Interactive_AppendingTypedGraphemesUsesLinearTerminalOperations(
        string grapheme,
        int cellWidth,
        int writesPerGrapheme)
    {
        const int count = 64;

        var operations = await MeasureAppendedGraphemeOperationsAsync(grapheme, count);
        var doubled = await MeasureAppendedGraphemeOperationsAsync(grapheme, count * 2);
        var expectedWrites = count * writesPerGrapheme;

        Assert.Equal(expectedWrites, operations.WriteCalls);
        Assert.Equal(expectedWrites * cellWidth, operations.CellWrites);
        Assert.Equal(expectedWrites * 2, operations.CursorSets);
        Assert.Equal(operations.Total * 2, doubled.Total);
        Assert.Equal(operations.WriteCalls * 2, doubled.WriteCalls);
        Assert.Equal(operations.CellWrites * 2, doubled.CellWrites);
        Assert.Equal(operations.CursorSets * 2, doubled.CursorSets);
    }

    [Fact]
    public async Task ReadAsync_Interactive_LeftRightMoveCursorWithoutWritingContent()
    {
        var console = new VirtualTerminalConsole(width: 80);
        var operations = default(TerminalOperationCounts);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("abcdef")
            .Action(console.Terminal.ResetOperations)
            .Left(3)
            .Right(2)
            .Action(() => operations = console.Terminal.Operations)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("abcdef", await sut.ReadAsync());
        Assert.Equal(0, operations.WriteCalls);
        Assert.Equal(0, operations.CellWrites);
        Assert.Equal(5, operations.CursorSets);
    }

    [Fact]
    public async Task ReadAsync_Interactive_MidBufferInsertionRepaintsOnlyChangedSuffix()
    {
        var console = new VirtualTerminalConsole(width: 80);
        var operations = default(TerminalOperationCounts);
        TerminalWriteOperation[] writes = [];
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("abcdef")
            .Left(3)
            .Action(console.Terminal.ResetOperations)
            .Type("X")
            .Action(() =>
            {
                operations = console.Terminal.Operations;
                writes = console.Terminal.WriteOperations.ToArray();
            })
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("abcXdef", await sut.ReadAsync());
        Assert.Equal(new TerminalOperationCounts(5, 4, 4), operations);
        Assert.Equal(
            [
                new TerminalWriteOperation((5, 1), "X", 1),
                new TerminalWriteOperation((6, 1), "d", 1),
                new TerminalWriteOperation((7, 1), "e", 1),
                new TerminalWriteOperation((8, 1), "f", 1),
            ],
            writes);
    }

    [Fact]
    public async Task ReadAsync_Interactive_MidBufferBackspaceClearsAndRepaintsOnlyChangedSuffix()
    {
        var console = new VirtualTerminalConsole(width: 80);
        var operations = default(TerminalOperationCounts);
        TerminalWriteOperation[] writes = [];
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("abcdef")
            .Left(2)
            .Action(console.Terminal.ResetOperations)
            .Backspace()
            .Action(() =>
            {
                operations = console.Terminal.Operations;
                writes = console.Terminal.WriteOperations.ToArray();
            })
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("abcef", await sut.ReadAsync());
        Assert.Equal(new TerminalOperationCounts(4, 3, 3), operations);
        Assert.Equal(
            [
                new TerminalWriteOperation((7, 1), " ", 1),
                new TerminalWriteOperation((5, 1), "e", 1),
                new TerminalWriteOperation((6, 1), "f", 1),
            ],
            writes);
    }

    [Fact]
    public async Task ReadAsync_Interactive_IncrementalAppendTracksViewportAcrossWrap()
    {
        var console = new VirtualTerminalConsole(
            width: 20,
            height: 50,
            initialPosition: (0, 14),
            windowTop: 10,
            windowHeight: 5);
        var operations = default(TerminalOperationCounts);
        var windowTop = 0;
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type(new string('s', 17))
            .Action(console.Terminal.ResetOperations)
            .Type("XYZ")
            .Action(() =>
            {
                operations = console.Terminal.Operations;
                windowTop = console.Terminal.WindowTop;
            })
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal($"{new string('s', 17)}XYZ", await sut.ReadAsync());
        Assert.Equal(new TerminalOperationCounts(6, 3, 3), operations);
        Assert.Equal(11, windowTop);
        Assert.Equal(
            $"{new string('s', 17)}XYZ",
            console.Terminal.ReadCells((2, 14), 20));
    }

    [Fact]
    public async Task ReadAsync_Interactive_TallInputNavigatesAcrossViewportAndEditsIncrementally()
    {
        const string text = "abcdefghijklmnopqrstuvwxyz123";
        const int insertionIndex = 7;
        var expected = text.Insert(insertionIndex, "X");
        var console = new VirtualTerminalConsole(
            width: 10,
            height: 50,
            initialPosition: (0, 1),
            windowHeight: 3);
        var operations = default(TerminalOperationCounts);
        var windowTops = new List<int>();
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry,
                bufferPositionSetter: console.Terminal.SetBufferPosition)
            .Type(text)
            .Action(() =>
            {
                windowTops.Add(console.Terminal.WindowTop);
                console.Terminal.ResetOperations();
            })
            .Left(text.Length - insertionIndex)
            .Action(() =>
            {
                windowTops.Add(console.Terminal.WindowTop);
                Assert.Equal((9, 1), console.Terminal.CursorPosition);
                Assert.True(console.Terminal.Geometry.Contains(9, 1));
            })
            .Type("X")
            .Action(() =>
            {
                operations = console.Terminal.Operations;
                windowTops.Add(console.Terminal.WindowTop);
            })
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(expected, await sut.ReadAsync());
        Assert.Equal(new[] { 2, 1, 2 }, windowTops);
        Assert.Equal(new TerminalOperationCounts(46, 23, 23), operations);
        Assert.Equal(1, driver.AbsoluteCursorSets);
        Assert.Equal(new[] { (9, 1) }, driver.AbsoluteCursorPositions);
        Assert.Equal(0, driver.ReadLineCalls);
        Assert.Equal(expected, console.Terminal.ReadCells((2, 1), expected.Length));
        Assert.All(
            console.Terminal.CellsAfter((2, 1), expected.Length + 8).Skip(expected.Length),
            cell => Assert.True(cell is null or " "));
        Assert.All(
            console.Terminal.CursorPositionsSet,
            position =>
            {
                Assert.InRange(position.Left, 0, 9);
                Assert.InRange(position.Top, 0, 49);
            });
    }

    [Fact]
    public async Task ReadAsync_Interactive_AppendAfterResizeWritesOnlyNewSuffix()
    {
        var console = new VirtualTerminalConsole(width: 8);
        var operations = default(TerminalOperationCounts);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("abcd")
            .Action(() => console.Resize(5))
            .Left()
            .Right()
            .Action(console.Terminal.ResetOperations)
            .Type("e")
            .Action(() => operations = console.Terminal.Operations)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("abcde", await sut.ReadAsync());
        Assert.Equal(new TerminalOperationCounts(2, 1, 1), operations);
        Assert.Equal("abcde", console.Terminal.ReadCells((0, 2), 5));
    }

    [Fact]
    public async Task ReadAsync_Interactive_CtrlVNormalizesLineBreaksAndStripsControls()
    {
        var console = new VirtualTerminalConsole(width: 80);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: "one\r\ntwo\tthree\u001bfour",
                geometryProvider: () => console.Terminal.Geometry)
            .CtrlPlus(ConsoleKey.V)
            .Type("!")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("one two threefour!", await sut.ReadAsync());
    }

    [Fact]
    public async Task ReadAsync_Interactive_PastedUnicodeUsesTextElementBoundaries()
    {
        var console = new VirtualTerminalConsole(width: 80);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: "😀e\u0301界",
                geometryProvider: () => console.Terminal.Geometry)
            .CtrlPlus(ConsoleKey.V)
            .Left()
            .Backspace()
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("😀界", await sut.ReadAsync());
    }

    [Fact]
    public async Task ReadAsync_Interactive_BackspaceThatMergesRegionalIndicatorsKeepsRightAffinity()
    {
        var console = new VirtualTerminalConsole(width: 12);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: "🇺x🇸",
                geometryProvider: () => console.Terminal.Geometry)
            .CtrlPlus(ConsoleKey.V)
            .Left()
            .Backspace()
            .Action(() => Assert.Equal((4, 1), console.Terminal.CursorPosition))
            .Type("q")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("🇺🇸q", await sut.ReadAsync());
        Assert.Equal("🇺🇸q", console.Terminal.ReadCells((2, 1), 3));
        Assert.All(
            console.Terminal.CellsAfter((2, 1), 6).Skip(3),
            cell => Assert.True(cell is null or " "));
    }

    [Fact]
    public async Task ReadAsync_Interactive_BackspaceAfterRegionalIndicatorMergeDeletesFlagAtomically()
    {
        var console = new VirtualTerminalConsole(width: 12);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: "🇺x🇸",
                geometryProvider: () => console.Terminal.Geometry)
            .CtrlPlus(ConsoleKey.V)
            .Left()
            .Backspace()
            .Backspace()
            .Action(() =>
            {
                Assert.Equal((2, 1), console.Terminal.CursorPosition);
                Assert.All(
                    console.Terminal.CellsAfter((2, 1), 4),
                    cell => Assert.True(cell is null or " "));
            })
            .Type("q")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("q", await sut.ReadAsync());
        Assert.Equal("q", console.Terminal.Cell(2, 1));
        Assert.All(
            console.Terminal.CellsAfter((2, 1), 4).Skip(1),
            cell => Assert.True(cell is null or " "));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_Interactive_JoinerMergeKeepsRightAffinity(bool pasteJoiner)
    {
        var console = new VirtualTerminalConsole(width: 12);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: "\u200D",
                geometryProvider: () => console.Terminal.Geometry)
            .Type("👩💻")
            .Left();
        if (pasteJoiner)
        {
            driver.CtrlPlus(ConsoleKey.V);
        }
        else
        {
            driver.Type("\u200D");
        }

        driver
            .Action(() => Assert.Equal((4, 1), console.Terminal.CursorPosition))
            .Type("x")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("👩‍💻x", await sut.ReadAsync());
        Assert.Equal("👩‍💻x", console.Terminal.ReadCells((2, 1), 3));
        Assert.All(
            console.Terminal.CellsAfter((2, 1), 6).Skip(3),
            cell => Assert.True(cell is null or " "));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_Interactive_BackspaceAfterJoinerMergeDeletesEmojiAtomically(
        bool pasteJoiner)
    {
        var console = new VirtualTerminalConsole(width: 12);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: "\u200D",
                geometryProvider: () => console.Terminal.Geometry)
            .Type("👩💻")
            .Left();
        if (pasteJoiner)
        {
            driver.CtrlPlus(ConsoleKey.V);
        }
        else
        {
            driver.Type("\u200D");
        }

        driver
            .Backspace()
            .Action(() =>
            {
                Assert.Equal((2, 1), console.Terminal.CursorPosition);
                Assert.All(
                    console.Terminal.CellsAfter((2, 1), 4),
                    cell => Assert.True(cell is null or " "));
            })
            .Type("x")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("x", await sut.ReadAsync());
        Assert.Equal("x", console.Terminal.Cell(2, 1));
        Assert.All(
            console.Terminal.CellsAfter((2, 1), 4).Skip(1),
            cell => Assert.True(cell is null or " "));
    }

    [Fact]
    public async Task ReadAsync_Interactive_SurrogatePairIsEditedAsOneTextElement()
    {
        var console = new VirtualTerminalConsole(width: 80);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("A😀B")
            .Left(2)
            .Type("X")
            .Right()
            .Backspace()
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("AXB", await sut.ReadAsync());
    }

    [Theory]
    [InlineData("e\u0301")]
    [InlineData("界")]
    public async Task ReadAsync_Interactive_GraphemeIsEditedAsOneTextElement(string grapheme)
    {
        var console = new VirtualTerminalConsole(width: 80);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type($"a{grapheme}b")
            .Left()
            .Backspace()
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("ab", await sut.ReadAsync());
    }

    [Fact]
    public async Task ReadAsync_Interactive_WideGraphemeWrapsWithoutSplittingItsCells()
    {
        var console = new VirtualTerminalConsole(width: 4);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("e\u0301界")
            .Left()
            .Right()
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("e\u0301界", await sut.ReadAsync());
        Assert.Equal((2, 1), driver.CursorPositionsRead[0]);
        Assert.Equal("e\u0301", console.Terminal.Cell(2, 1));
        Assert.Equal(" ", console.Terminal.Cell(3, 1));
        Assert.Equal("界", console.Terminal.Cell(0, 2));
        Assert.Equal(VirtualTerminal.WideContinuation, console.Terminal.Cell(1, 2));
        Assert.Equal((2, 2), console.Terminal.PositionBeforeFinalNewLine);
    }

    [Fact]
    public async Task ReadAsync_Interactive_FamilyEmojiUsesSingleTwoCellGrapheme()
    {
        const string familyEmoji = "👨‍👩‍👧‍👦";
        var console = new VirtualTerminalConsole(width: 6);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: familyEmoji,
                geometryProvider: () => console.Terminal.Geometry)
            .CtrlPlus(ConsoleKey.V)
            .Left()
            .Right()
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(familyEmoji, await sut.ReadAsync());
        Assert.Equal((2, 1), driver.CursorPositionsRead[0]);
        Assert.Equal(familyEmoji, console.Terminal.Cell(2, 1));
        Assert.Equal(VirtualTerminal.WideContinuation, console.Terminal.Cell(3, 1));
        Assert.Equal((4, 1), console.Terminal.PositionBeforeFinalNewLine);
    }

    [Theory]
    [InlineData("❤️")]
    [InlineData("🇺🇸")]
    [InlineData("👍🏽")]
    [InlineData("😀")]
    [InlineData("1️⃣")]
    public async Task ReadAsync_Interactive_ExtendedEmojiOccupiesTwoCellsBeforeFollowingText(
        string emoji)
    {
        var console = new VirtualTerminalConsole(width: 8);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: $"{emoji}x",
                geometryProvider: () => console.Terminal.Geometry)
            .CtrlPlus(ConsoleKey.V)
            .Left()
            .Right()
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal($"{emoji}x", await sut.ReadAsync());
        Assert.Equal(emoji, console.Terminal.Cell(2, 1));
        Assert.Equal(VirtualTerminal.WideContinuation, console.Terminal.Cell(3, 1));
        Assert.Equal("x", console.Terminal.Cell(4, 1));
        Assert.Equal((5, 1), console.Terminal.PositionBeforeFinalNewLine);
    }

    [Fact]
    public async Task ReadAsync_Interactive_TextPresentationHeartRemainsOneCell()
    {
        var console = new VirtualTerminalConsole(width: 8);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: "❤x",
                geometryProvider: () => console.Terminal.Geometry)
            .CtrlPlus(ConsoleKey.V)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("❤x", await sut.ReadAsync());
        Assert.Equal("❤", console.Terminal.Cell(2, 1));
        Assert.Equal("x", console.Terminal.Cell(3, 1));
        Assert.Equal((4, 1), console.Terminal.PositionBeforeFinalNewLine);
    }

    [Theory]
    [InlineData("👨‍👩‍👧‍👦")]
    [InlineData("❤️")]
    [InlineData("🇺🇸")]
    [InlineData("👍🏽")]
    [InlineData("😀")]
    [InlineData("1️⃣")]
    public async Task ReadAsync_Interactive_ExtendedEmojiNavigatesAndDeletesAtomically(
        string emoji)
    {
        var console = new VirtualTerminalConsole(width: 16);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: $"a{emoji}b",
                geometryProvider: () => console.Terminal.Geometry)
            .CtrlPlus(ConsoleKey.V)
            .Left()
            .Backspace()
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("ab", await sut.ReadAsync());
        Assert.Equal("ab", console.Terminal.ReadCells((2, 1), 2));
    }

    [Fact]
    public async Task ReadAsync_Interactive_ExtendedEmojiAtWrapBoundaryMovesCaretToNextRow()
    {
        const string familyEmoji = "👨‍👩‍👧‍👦";
        var console = new VirtualTerminalConsole(width: 4);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: familyEmoji,
                geometryProvider: () => console.Terminal.Geometry)
            .CtrlPlus(ConsoleKey.V)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(familyEmoji, await sut.ReadAsync());
        Assert.Equal(familyEmoji, console.Terminal.Cell(2, 1));
        Assert.Equal(VirtualTerminal.WideContinuation, console.Terminal.Cell(3, 1));
        Assert.Equal((0, 2), console.Terminal.PositionBeforeFinalNewLine);
    }

    [Fact]
    public async Task ReadAsync_Interactive_ExtendedEmojiWiderThanBufferFailsWithoutSubmitting()
    {
        var console = new VirtualTerminalConsole(width: 1);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: "👨‍👩‍👧‍👦",
                geometryProvider: () => console.Terminal.Geometry)
            .CtrlPlus(ConsoleKey.V)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        await Assert.ThrowsAsync<InteractiveConsoleUnavailableException>(
            async () => await sut.ReadAsync());
        Assert.Equal(0, driver.ReadLineCalls);
    }

    [Fact]
    public async Task ReadAsync_Interactive_ExactRowEndPlacesCaretAtNextRowStart()
    {
        var console = new VirtualTerminalConsole(width: 4);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("ab")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("ab", await sut.ReadAsync());
        Assert.Equal((0, 2), console.Terminal.PositionBeforeFinalNewLine);
    }

    [Fact]
    public async Task ReadAsync_Interactive_GraphemeWiderThanBufferFailsWithoutSubmitting()
    {
        var console = new VirtualTerminalConsole(width: 1);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("界")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        var exception = await Assert.ThrowsAsync<InteractiveConsoleUnavailableException>(
            async () => await sut.ReadAsync());

        Assert.Contains("was not submitted", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, driver.ReadLineCalls);
    }

    [Fact]
    public async Task ReadAsync_Interactive_LeadingZeroWidthPasteDoesNotStainPrompt()
    {
        var console = new VirtualTerminalConsole(width: 8);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: "\u0301",
                geometryProvider: () => console.Terminal.Geometry)
            .CtrlPlus(ConsoleKey.V)
            .Backspace()
            .Type("x")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("x", await sut.ReadAsync());
        Assert.Equal("❯", console.Terminal.Cell(0, 1));
        Assert.Equal(" ", console.Terminal.Cell(1, 1));
        Assert.Equal("x", console.Terminal.Cell(2, 1));
    }

    [Fact]
    public async Task ReadAsync_Interactive_LeadingZeroWidthTypedAtBufferStartIsIgnored()
    {
        var console = new VirtualTerminalConsole(width: 8);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("ab")
            .Left(2)
            .Type("\u0301")
            .Right()
            .Type("x")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("axb", await sut.ReadAsync());
        Assert.Equal(" ", console.Terminal.Cell(1, 1));
        Assert.Equal("axb", console.Terminal.ReadCells((2, 1), 3));
    }

    [Fact]
    public async Task ReadAsync_Interactive_CombiningPasteInMiddleRemainsAtomic()
    {
        var console = new VirtualTerminalConsole(width: 8);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: "\u0301",
                geometryProvider: () => console.Terminal.Geometry)
            .Type("ab")
            .Left()
            .CtrlPlus(ConsoleKey.V)
            .Left()
            .Right()
            .Backspace()
            .Type("x")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("xb", await sut.ReadAsync());
        Assert.Equal("xb", console.Terminal.ReadCells((2, 1), 2));
    }

    [Fact]
    public async Task ReadAsync_Interactive_CombiningPasteAtEndClearsWithAtomicBackspace()
    {
        var console = new VirtualTerminalConsole(width: 8);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: "\u0301",
                geometryProvider: () => console.Terminal.Geometry)
            .Type("e")
            .CtrlPlus(ConsoleKey.V)
            .Action(() => Assert.Equal("e\u0301", console.Terminal.Cell(2, 1)))
            .Left()
            .Right()
            .Backspace()
            .Action(() =>
            {
                Assert.Equal(" ", console.Terminal.Cell(1, 1));
                Assert.Equal(" ", console.Terminal.Cell(2, 1));
            })
            .Type("x")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("x", await sut.ReadAsync());
        Assert.Equal("x", console.Terminal.Cell(2, 1));
    }

    [Fact]
    public async Task ReadAsync_Interactive_WrappedPlaceholderCapturesOriginBeforeDrawingAndClearsEveryCell()
    {
        var console = new VirtualTerminalConsole(width: 6);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("ok")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("ok", await sut.ReadAsync());
        Assert.Equal((2, 1), driver.CursorPositionsRead[0]);
        Assert.Equal("ok", console.Terminal.ReadCells((2, 1), 2));
        Assert.DoesNotContain("Type a message...", console.Terminal.VisibleText);
        Assert.All(
            console.Terminal.CellsAfter((2, 1), ChatInputUx.PlaceholderText.Length).Skip(2),
            cell => Assert.True(cell is null or " "));
    }

    [Fact]
    public async Task ReadAsync_Interactive_NonzeroWindowLeftUsesViewportRelativeAnsiCoordinates()
    {
        var console = new VirtualTerminalConsole(
            width: 30,
            height: 50,
            initialPosition: (5, 2),
            windowLeft: 5,
            windowWidth: 20,
            windowHeight: 10);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("ok")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("ok", await sut.ReadAsync());
        Assert.Equal("ok", console.Terminal.ReadCells((7, 2), 2));
        Assert.Equal((9, 2), console.Terminal.PositionBeforeFinalNewLine);
    }

    [Fact]
    public async Task ReadAsync_Interactive_BackspaceClearsStaleCellsAfterWrappedTextShrinks()
    {
        var console = new VirtualTerminalConsole(width: 6);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("abcdef")
            .Backspace()
            .Backspace()
            .Backspace()
            .Type("X")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("abcX", await sut.ReadAsync());
        Assert.Equal("abcX", console.Terminal.ReadCells((2, 1), 4));
        Assert.All(
            console.Terminal.CellsAfter((2, 1), 8).Skip(4),
            cell => Assert.True(cell is null or " "));
    }

    [Fact]
    public async Task ReadAsync_Interactive_ResizeThenNavigateAndEditPreservesLogicalAndVisibleText()
    {
        var console = new VirtualTerminalConsole(width: 8);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("abcd")
            .Action(() => console.Resize(5))
            .Left()
            .Type("X")
            .Right()
            .Type("Y")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("abcXdY", await sut.ReadAsync());
        Assert.Equal("abcXdY", console.Terminal.ReadCells((0, 2), 6));
        Assert.Equal((1, 3), console.Terminal.PositionBeforeFinalNewLine);
    }

    [Fact]
    public async Task ReadAsync_Interactive_BufferScrollAdjustsOriginWithoutCorruptingText()
    {
        var console = new VirtualTerminalConsole(width: 8);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("abc")
            .Action(() => console.Terminal.ScrollUp(1))
            .Left()
            .Type("X")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("abXc", await sut.ReadAsync());
        Assert.Equal("abXc", console.Terminal.ReadCells((2, 0), 4));
    }

    [Fact]
    public async Task ReadAsync_Interactive_BottomRowWrapScrollsWithoutLosingInput()
    {
        var text = new string('x', 79);
        var console = new VirtualTerminalConsole(
            width: 80,
            height: 25,
            initialPosition: (0, 24));
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: text,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(text, await sut.ReadAsync());
        Assert.Equal(1, driver.RowsReserved);
        Assert.Equal((1, 24), console.Terminal.PositionBeforeFinalNewLine);
        Assert.Equal(text, console.Terminal.ReadCells((2, 22), text.Length));
    }

    [Fact]
    public async Task ReadAsync_Interactive_LastVisibleRowWrapTracksAdvancedViewportThroughEditing()
    {
        var console = new VirtualTerminalConsole(
            width: 20,
            height: 50,
            initialPosition: (0, 14),
            windowTop: 10,
            windowHeight: 5);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("abcdefghijklmnopqrst")
            .Action(() =>
            {
                Assert.Equal(11, console.Terminal.WindowTop);
                Assert.Equal((2, 15), console.Terminal.CursorPosition);
            })
            .Backspace()
            .Action(() =>
            {
                Assert.Equal(" ", console.Terminal.Cell(1, 15));
                Assert.Equal((1, 15), console.Terminal.CursorPosition);
            })
            .Left()
            .Action(() => Assert.Equal((0, 15), console.Terminal.CursorPosition))
            .Type("X")
            .Action(() => Assert.Equal((1, 15), console.Terminal.CursorPosition))
            .Right()
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("abcdefghijklmnopqrXs", await sut.ReadAsync());
        Assert.Equal(0, driver.RowsReserved);
        Assert.Equal(
            "abcdefghijklmnopqrXs",
            console.Terminal.ReadCells((2, 14), 20));
        Assert.Equal((2, 15), console.Terminal.PositionBeforeFinalNewLine);
    }

    [Fact]
    public async Task ReadAsync_Interactive_WrappedPlaceholderAtBottomReservesAndClearsRows()
    {
        var console = new VirtualTerminalConsole(
            width: 6,
            height: 4,
            initialPosition: (0, 3));
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .Type("ok")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("ok", await sut.ReadAsync());
        Assert.Equal(3, driver.RowsReserved);
        Assert.Equal("ok", console.Terminal.ReadCells((2, 0), 2));
        Assert.DoesNotContain("Type a message...", console.Terminal.VisibleText);
        Assert.All(
            console.Terminal.CellsAfter((2, 0), ChatInputUx.PlaceholderText.Length).Skip(2),
            cell => Assert.True(cell is null or " "));
    }

    [Fact]
    public async Task ReadAsync_Interactive_BottomRowWrapReservesMultipleRows()
    {
        var text = new string('x', 39);
        var console = new VirtualTerminalConsole(
            width: 20,
            height: 5,
            initialPosition: (0, 4));
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: text,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(text, await sut.ReadAsync());
        Assert.Equal(2, driver.RowsReserved);
        Assert.Equal((1, 4), console.Terminal.PositionBeforeFinalNewLine);
        Assert.Equal(text, console.Terminal.ReadCells((2, 1), text.Length));
    }

    [Fact]
    public async Task ReadAsync_Interactive_ExactBottomRowEndReservesCaretRow()
    {
        var text = new string('x', 78);
        var console = new VirtualTerminalConsole(
            width: 80,
            height: 25,
            initialPosition: (0, 24));
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: text,
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(text, await sut.ReadAsync());
        Assert.Equal(1, driver.RowsReserved);
        Assert.Equal((0, 24), console.Terminal.PositionBeforeFinalNewLine);
        Assert.Equal(text, console.Terminal.ReadCells((2, 22), text.Length));
    }

    [Fact]
    public async Task ReadAsync_Interactive_DeletionAfterBottomScrollClearsStaleCells()
    {
        var console = new VirtualTerminalConsole(
            width: 20,
            height: 5,
            initialPosition: (0, 4));
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: "abcdefghijklmnopqrst",
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Backspace()
            .Backspace()
            .Backspace()
            .Backspace()
            .Action(() =>
            {
                Assert.Equal(
                    "abcdefghijklmnop",
                    console.Terminal.ReadCells((2, 3), 16));
                Assert.All(
                    console.Terminal.CellsAfter((0, 4), 2),
                    cell => Assert.True(cell is null or " "));
            })
            .Type("X")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("abcdefghijklmnopX", await sut.ReadAsync());
        Assert.Equal(1, driver.RowsReserved);
        Assert.Equal((19, 3), console.Terminal.PositionBeforeFinalNewLine);
        Assert.Equal(
            "abcdefghijklmnopX",
            console.Terminal.ReadCells((2, 3), 17));
    }

    [Fact]
    public async Task ReadAsync_Interactive_ResizeAfterBottomScrollPreservesEditAndCaret()
    {
        var console = new VirtualTerminalConsole(
            width: 20,
            height: 5,
            initialPosition: (0, 4));
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: "abcdefghijklmnopqrst",
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Action(() => console.Resize(24))
            .Left()
            .Type("X")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("abcdefghijklmnopqrsXt", await sut.ReadAsync());
        Assert.Equal(1, driver.RowsReserved);
        Assert.Equal(
            "abcdefghijklmnopqrsXt",
            console.Terminal.ReadCells((14, 2), 21));
        Assert.Equal((11, 3), console.Terminal.PositionBeforeFinalNewLine);
    }

    [Fact]
    public async Task ReadAsync_Interactive_BottomScrollCursorMismatchFailsWithoutSubmitting()
    {
        var console = new VirtualTerminalConsole(
            width: 20,
            height: 5,
            initialPosition: (0, 4));
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: "abcdefghijklmnopqrst",
                geometryProvider: () => console.Terminal.Geometry,
                rowReserver: rows =>
                {
                    console.Terminal.ScrollUp(rows);
                    var cursor = console.Terminal.CursorPosition;
                    console.Terminal.SetPosition(cursor.Left + 1, cursor.Top);
                    return console.Terminal.Geometry;
                })
            .CtrlPlus(ConsoleKey.V)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        await Assert.ThrowsAsync<InteractiveConsoleUnavailableException>(
            async () => await sut.ReadAsync());
        Assert.Equal(0, driver.ReadLineCalls);
    }

    [Fact]
    public async Task ReadAsync_Interactive_GeometryFailureAfterEditingFailsWithoutCorruptingBuffer()
    {
        var console = new VirtualTerminalConsole(width: 8);
        var cursorPositionAvailable = true;
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => cursorPositionAvailable
                    ? console.Terminal.Geometry
                    : null)
            .Type("abc")
            .Action(() => cursorPositionAvailable = false)
            .Left()
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        var exception = await Assert.ThrowsAsync<InteractiveConsoleUnavailableException>(
            async () => await sut.ReadAsync());

        Assert.Contains("was not submitted", exception.Message, StringComparison.Ordinal);
        Assert.Equal("abc", console.Terminal.ReadCells((2, 1), 3));
        Assert.Equal(0, driver.ReadLineCalls);
    }

    [Fact]
    public async Task ReadAsync_Interactive_ReadKeyFailureAfterEditingNeverReplacesBufferWithReadLine()
    {
        var console = new VirtualTerminalConsole(width: 8);
        var driver = new ScriptedDriver(
                isRedirected: false,
                line: "replacement",
                geometryProvider: () => console.Terminal.Geometry)
            .Type("abc");
        var sut = new SpectreChatInputReader(console, driver);

        var exception = await Assert.ThrowsAsync<InteractiveConsoleUnavailableException>(
            async () => await sut.ReadAsync());

        Assert.Contains("was not submitted", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, driver.ReadLineCalls);
        Assert.Equal("abc", console.Terminal.ReadCells((2, 1), 3));
    }

    [Fact]
    public async Task ReadAsync_Interactive_InitialReadKeyFailureMayFallBackToReadLine()
    {
        var console = new VirtualTerminalConsole(width: 8);
        var driver = new ScriptedDriver(
            isRedirected: false,
            line: "fallback",
            geometryProvider: () => console.Terminal.Geometry,
            redirectOnReadKeyFailure: true);
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("fallback", await sut.ReadAsync());
        Assert.Equal(1, driver.ReadLineCalls);
        Assert.DoesNotContain("Type a message...", console.Terminal.VisibleText);
        Assert.Contains("fallback", console.Output);
        Assert.Equal(1, CountOccurrences(console.Output, "❯"));
        Assert.Equal(1, CountOccurrences(console.Output, "fallback"));
    }

    [Theory]
    [InlineData(ClipboardResult.Null)]
    [InlineData(ClipboardResult.Empty)]
    [InlineData(ClipboardResult.ExternalException)]
    [InlineData(ClipboardResult.IOException)]
    [InlineData(ClipboardResult.UnauthorizedAccessException)]
    [InlineData(ClipboardResult.PlatformNotSupportedException)]
    [InlineData(ClipboardResult.TimeoutException)]
    public async Task ReadAsync_Interactive_ExpectedClipboardFailuresAreNonDestructiveNoops(
        ClipboardResult clipboardResult)
    {
        var console = new VirtualTerminalConsole(width: 12);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardReader: () => ReadClipboard(clipboardResult),
                geometryProvider: () => console.Terminal.Geometry)
            .Type("abcd")
            .Left(2)
            .CtrlPlus(ConsoleKey.V)
            .Type("X")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("abXcd", await sut.ReadAsync());
        Assert.Equal(1, driver.ClipboardReads);
        Assert.Equal("abXcd", console.Terminal.ReadCells((2, 1), 5));
    }

    [Fact]
    public async Task ReadAsync_Interactive_UnexpectedClipboardFailureIsNotHidden()
    {
        var console = new VirtualTerminalConsole(width: 12);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardReader: () => throw new InvalidOperationException("programming failure"),
                geometryProvider: () => console.Terminal.Geometry)
            .Type("abcd")
            .Left(2)
            .CtrlPlus(ConsoleKey.V);
        var sut = new SpectreChatInputReader(console, driver);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await sut.ReadAsync());

        Assert.Equal("programming failure", exception.Message);
    }

    [Theory]
    [InlineData(SurrogateFollower.Enter, "ok")]
    [InlineData(SurrogateFollower.InvalidCharacter, "x")]
    [InlineData(SurrogateFollower.Backspace, "a")]
    [InlineData(SurrogateFollower.Left, "aXb")]
    [InlineData(SurrogateFollower.Right, "abX")]
    [InlineData(SurrogateFollower.Paste, "abPX")]
    public async Task ReadAsync_Interactive_UnmatchedHighSurrogateDoesNotCorruptFollowingEdit(
        SurrogateFollower follower,
        string expected)
    {
        var console = new VirtualTerminalConsole(width: 16);
        var driver = new ScriptedDriver(
            isRedirected: false,
            clipboardText: "P",
            geometryProvider: () => console.Terminal.Geometry);

        if (follower is not SurrogateFollower.Enter and not SurrogateFollower.InvalidCharacter)
        {
            driver.Type("ab");
        }

        driver.HighSurrogate();
        switch (follower)
        {
            case SurrogateFollower.Enter:
                driver.Enter().Type("ok");
                break;
            case SurrogateFollower.InvalidCharacter:
                driver.Type("x");
                break;
            case SurrogateFollower.Backspace:
                driver.Backspace();
                break;
            case SurrogateFollower.Left:
                driver.Left().Type("X");
                break;
            case SurrogateFollower.Right:
                driver.Left().Right().Type("X");
                break;
            case SurrogateFollower.Paste:
                driver.CtrlPlus(ConsoleKey.V).Type("X");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(follower));
        }

        driver.Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(expected, await sut.ReadAsync());
    }

    [Fact]
    public async Task ReadAsync_Interactive_UnmatchedHighSurrogateBeforeEofReturnsNull()
    {
        var console = new VirtualTerminalConsole(width: 16);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .HighSurrogate()
            .CtrlPlus(ConsoleKey.D);
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Null(await sut.ReadAsync());
    }

    [Fact]
    public async Task ReadAsync_Interactive_ControlKeysDoNotLeakIntoSubmission()
    {
        var console = new VirtualTerminalConsole(width: 80);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("ab")
            .Left()
            .Key(ConsoleKey.Escape, '\u001b')
            .Right()
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        var line = await sut.ReadAsync();

        Assert.Equal("ab", line);
        Assert.False(line!.Contains('\u001b'));
    }

    [Fact]
    public async Task ReadAsync_Interactive_LongInputDoesNotTriggerFinalRerender()
    {
        var console = new VirtualTerminalConsole(width: 24);
        var text = new string('x', 96);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type(text)
            .Action(console.Terminal.ResetOperations)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(text, await sut.ReadAsync());
        Assert.Equal(1, console.Terminal.Operations.WriteCalls);
        Assert.Equal(0, console.Terminal.Operations.CellWrites);
        Assert.Empty(console.Terminal.WriteOperations);
        Assert.Equal(text, console.Terminal.ReadCells((2, 1), text.Length));
        Assert.All(
            console.Terminal.CellsAfter((2, 1), text.Length * 2).Skip(text.Length),
            cell => Assert.True(cell is null or " "));
    }

    [Fact]
    public async Task ReadAsync_Interactive_EmptyEnterIsIgnored()
    {
        // Pressing Enter on an empty buffer must not advance the loop or
        // re-render the input area. The reader keeps waiting until the
        // user actually types something.
        var console = new VirtualTerminalConsole(width: 80);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Enter()
            .Enter()
            .Enter()
            .Type("hi")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        var line = await sut.ReadAsync();

        Assert.Equal("hi", line);
        // The placeholder should still be shown only once — no duplicated
        // input frame from the swallowed Enters.
        var placeholderOccurrences = console.Output.Split("Type a message").Length - 1;
        Assert.Equal(1, placeholderOccurrences);
    }

    [Fact]
    public async Task ReadAsync_Interactive_LongInputCaretMovementDoesNotAllocateWholeDocument()
    {
        var console = new VirtualTerminalConsole(width: 80, height: 25);
        var text = new string('a', 100_000);
        var start = 0L;
        var allocated = 0L;
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: text,
                geometryProvider: () => console.Terminal.Geometry,
                bufferPositionSetter: console.Terminal.SetBufferPosition,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Action(() => start = GC.GetAllocatedBytesForCurrentThread())
            .Left()
            .Right()
            .Action(() => allocated = GC.GetAllocatedBytesForCurrentThread() - start)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(text, await sut.ReadAsync());
        Assert.InRange(allocated, 0L, 64 * 1024L);
    }

    [Fact]
    public async Task ReadAsync_Interactive_LongAsciiTailEditsAllocateOnlyVisibleLayout()
    {
        var console = new VirtualTerminalConsole(width: 80, height: 25);
        var text = new string('a', 100_000);
        var start = 0L;
        var allocated = 0L;
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: text,
                geometryProvider: () => console.Terminal.Geometry,
                bufferPositionSetter: console.Terminal.SetBufferPosition,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Action(() => start = GC.GetAllocatedBytesForCurrentThread())
            .Type("b")
            .Backspace()
            .Action(() => allocated = GC.GetAllocatedBytesForCurrentThread() - start)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(text, await sut.ReadAsync());
        Assert.InRange(allocated, 0L, 4 * 1024 * 1024L);
    }

    [Fact]
    public async Task ReadAsync_Interactive_MixedUnicodeAsciiTailAppendsDoNotScaleWithDocumentLength()
    {
        var shortDocumentAllocation =
            await MeasureMixedUnicodeAsciiTailAppendAllocationAsync(10_000);
        var longDocumentAllocation =
            await MeasureMixedUnicodeAsciiTailAppendAllocationAsync(100_000);

        Assert.True(
            longDocumentAllocation <= shortDocumentAllocation * 2,
            $"Expected tail append allocation to remain independent of document length, " +
            $"but 10k allocated {shortDocumentAllocation:N0} bytes and " +
            $"100k allocated {longDocumentAllocation:N0} bytes.");
    }

    [Theory]
    [InlineData("界")]
    [InlineData("e\u0301")]
    public async Task ReadAsync_Interactive_UnicodeTailAppendsDoNotScaleWithDocumentLength(
        string grapheme)
    {
        const int appendCount = 10;
        var shortDocumentAllocation =
            await MeasureUnicodeTailAppendAllocationAsync(
                10_000,
                grapheme,
                appendCount);
        var longDocumentAllocation =
            await MeasureUnicodeTailAppendAllocationAsync(
                100_000,
                grapheme,
                appendCount);

        Assert.True(
            longDocumentAllocation <= shortDocumentAllocation * 2,
            $"Expected {appendCount} Unicode tail appends to remain independent of " +
            $"document length, but 10k allocated {shortDocumentAllocation:N0} bytes " +
            $"and 100k allocated {longDocumentAllocation:N0} bytes.");
    }

    [Fact]
    public async Task ReadAsync_Interactive_LongPrefixTailBackspaceRemovesCombinedGraphemeAtomically()
    {
        var prefix = new string('a', 100_000);
        var console = new VirtualTerminalConsole(width: 80, height: 25);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: prefix,
                geometryProvider: () => console.Terminal.Geometry,
                bufferPositionSetter: console.Terminal.SetBufferPosition,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Type("e\u0301")
            .Action(() =>
            {
                Assert.Equal((3, 23), console.Terminal.CursorPosition);
                Assert.Equal("e\u0301", console.Terminal.Cell(2, 23));
            })
            .Backspace()
            .Action(() =>
            {
                Assert.Equal((2, 23), console.Terminal.CursorPosition);
                Assert.Equal(" ", console.Terminal.Cell(2, 23));
                Assert.Contains("^ more above | Home/End", console.Terminal.VisibleText);
            })
            .Type("x")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(prefix + "x", await sut.ReadAsync());
        Assert.Equal("x", console.Terminal.Cell(2, 23));
    }

    [Theory]
    [InlineData("\u0D4EA", true, 2)]
    [InlineData("👩‍💻", false, 2)]
    [InlineData("👍🏽", false, 2)]
    [InlineData("❤️", false, 2)]
    [InlineData("😀", false, 2)]
    public async Task ReadAsync_Interactive_TailBoundaryGraphemeBackspacesAtomically(
        string grapheme,
        bool paste,
        int cellWidth)
    {
        var console = new VirtualTerminalConsole(width: 16);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: grapheme,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("x");
        if (paste)
        {
            driver.CtrlPlus(ConsoleKey.V);
        }
        else
        {
            driver.Type(grapheme);
        }

        driver
            .Action(() =>
            {
                Assert.Equal((3 + cellWidth, 1), console.Terminal.CursorPosition);
                Assert.Equal(grapheme, console.Terminal.Cell(3, 1));
            })
            .Backspace()
            .Action(() =>
            {
                Assert.Equal((3, 1), console.Terminal.CursorPosition);
                Assert.All(
                    console.Terminal.CellsAfter((3, 1), cellWidth),
                    cell => Assert.True(cell is null or " "));
            })
            .Type("q")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("xq", await sut.ReadAsync());
        Assert.Equal("xq", console.Terminal.ReadCells((2, 1), 2));
    }

    [Fact]
    public async Task ReadAsync_Interactive_TailRegionalIndicatorsKeepPairingAcrossClusters()
    {
        var console = new VirtualTerminalConsole(width: 16);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("x🇺🇸🇨🇦")
            .Action(() => Assert.Equal((7, 1), console.Terminal.CursorPosition))
            .Backspace()
            .Action(() =>
            {
                Assert.Equal((5, 1), console.Terminal.CursorPosition);
                Assert.Equal("🇺🇸", console.Terminal.Cell(3, 1));
                Assert.All(
                    console.Terminal.CellsAfter((5, 1), 2),
                    cell => Assert.True(cell is null or " "));
            })
            .Type("q")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("x🇺🇸q", await sut.ReadAsync());
        Assert.Equal("🇺🇸", console.Terminal.Cell(3, 1));
        Assert.Equal("q", console.Terminal.Cell(5, 1));
    }

    [Fact]
    public async Task ReadAsync_Interactive_AsciiAppendAfterPrependGraphemeBackspacesAtomically()
    {
        const string prependGrapheme = "\u0D4E";
        var console = new VirtualTerminalConsole(width: 80);
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type("x" + prependGrapheme)
            .Type("a")
            .Backspace()
            .Type("ok")
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal("xok", await sut.ReadAsync());
    }

    [Fact]
    public async Task ReadAsync_Interactive_AsciiTailCacheReflowsAfterUnicodeEditAndResize()
    {
        var console = new VirtualTerminalConsole(width: 80, height: 25);
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: new string('a', 2400),
                geometryProvider: () => console.Terminal.Geometry,
                bufferPositionSetter: console.Terminal.SetBufferPosition,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Type("b")
            .Backspace()
            .Type("\u0301")
            .Left()
            .Type("界")
            .Right()
            .Backspace()
            .Action(() => console.Resize(60))
            .Left()
            .Right()
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(new string('a', 2399) + "界", await sut.ReadAsync());
        Assert.Contains("界", console.Terminal.VisibleText);
    }

    private static TestConsole NewConsole(int width = 80)
    {
        var console = new TestConsole();
        // Enable ANSI so the production path that uses cursor manipulation
        // executes — TestConsole's cursor implementation records the ANSI
        // escape sequences so they show up in console.Output.
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Width = width;
        return console;
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var startIndex = 0;
        while ((startIndex = text.IndexOf(value, startIndex, StringComparison.Ordinal)) >= 0)
        {
            count++;
            startIndex += value.Length;
        }

        return count;
    }

    private static async Task<long> MeasureMixedUnicodeAsciiTailAppendAllocationAsync(
        int asciiPrefixLength)
    {
        var console = new VirtualTerminalConsole(width: 80, height: 25);
        var initialText = new string('a', asciiPrefixLength) + "界";
        const string asciiTail = "abcdefghij";
        var start = 0L;
        var allocated = 0L;
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: initialText,
                geometryProvider: () => console.Terminal.Geometry,
                bufferPositionSetter: console.Terminal.SetBufferPosition,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Action(() => start = GC.GetAllocatedBytesForCurrentThread())
            .Type(asciiTail)
            .Action(() => allocated = GC.GetAllocatedBytesForCurrentThread() - start)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(initialText + asciiTail, await sut.ReadAsync());
        return allocated;
    }

    private static async Task<long> MeasureUnicodeTailAppendAllocationAsync(
        int asciiPrefixLength,
        string grapheme,
        int appendCount)
    {
        var console = new VirtualTerminalConsole(width: 80, height: 25);
        var initialText = new string('a', asciiPrefixLength);
        var tail = string.Concat(Enumerable.Repeat(grapheme, appendCount));
        var start = 0L;
        var allocated = 0L;
        var driver = new ScriptedDriver(
                isRedirected: false,
                clipboardText: initialText,
                geometryProvider: () => console.Terminal.Geometry,
                bufferPositionSetter: console.Terminal.SetBufferPosition,
                rowReserver: console.Terminal.ReserveRows)
            .CtrlPlus(ConsoleKey.V)
            .Action(() => start = GC.GetAllocatedBytesForCurrentThread())
            .Type(tail)
            .Action(() => allocated = GC.GetAllocatedBytesForCurrentThread() - start)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal(initialText + tail, await sut.ReadAsync());
        return allocated;
    }

    private static async Task<TerminalOperationCounts> MeasureAppendedGraphemeOperationsAsync(
        string grapheme,
        int count)
    {
        var console = new VirtualTerminalConsole(width: 512);
        var operations = default(TerminalOperationCounts);
        var appended = string.Concat(Enumerable.Repeat(grapheme, count));
        var driver = new ScriptedDriver(
                isRedirected: false,
                geometryProvider: () => console.Terminal.Geometry)
            .Type(grapheme)
            .Action(console.Terminal.ResetOperations)
            .Type(appended)
            .Action(() => operations = console.Terminal.Operations)
            .Enter();
        var sut = new SpectreChatInputReader(console, driver);

        Assert.Equal($"{grapheme}{appended}", await sut.ReadAsync());
        return operations;
    }

    private static string? ReadClipboard(ClipboardResult result) =>
        result switch
        {
            ClipboardResult.Null => null,
            ClipboardResult.Empty => string.Empty,
            ClipboardResult.ExternalException => throw new ExternalException("clipboard unavailable"),
            ClipboardResult.IOException => throw new IOException("clipboard unavailable"),
            ClipboardResult.UnauthorizedAccessException => throw new UnauthorizedAccessException("clipboard unavailable"),
            ClipboardResult.PlatformNotSupportedException => throw new PlatformNotSupportedException("clipboard unavailable"),
            ClipboardResult.TimeoutException => throw new TimeoutException("clipboard reader timed out"),
            _ => throw new ArgumentOutOfRangeException(nameof(result)),
        };

    public enum ClipboardResult
    {
        Null,
        Empty,
        ExternalException,
        IOException,
        UnauthorizedAccessException,
        PlatformNotSupportedException,
        TimeoutException,
    }

    public enum SurrogateFollower
    {
        Enter,
        InvalidCharacter,
        Backspace,
        Left,
        Right,
        Paste,
    }

    /// <summary>
    /// Test driver. Records a script of <see cref="ConsoleKeyInfo"/>
    /// values for the per-key path; throws on under-supply so a missing
    /// key surfaces as a failed test instead of an infinite loop.
    /// </summary>
    private sealed class ScriptedDriver : IConsoleInputDriver
    {
        private static readonly ConsoleKeyInfo WindowsLeftArrow =
            new('\0', ConsoleKey.LeftArrow, shift: false, alt: false, control: false);
        private static readonly ConsoleKeyInfo WindowsRightArrow =
            new('\0', ConsoleKey.RightArrow, shift: false, alt: false, control: false);

        private readonly Queue<Func<ConsoleKeyInfo?>> _steps = new();
        private readonly string? _line;
        private readonly Action<string>? _lineEcho;
        private readonly string? _clipboardText;
        private readonly Func<string?>? _clipboardReader;
        private readonly (int Left, int Top)? _cursorPosition;
        private readonly Func<ConsoleInputGeometry?>? _geometryProvider;
        private readonly Func<int, int, ConsoleInputGeometry?>? _bufferPositionSetter;
        private readonly Func<int, ConsoleInputGeometry?>? _rowReserver;
        private readonly bool _cursorPositionAvailable;
        private readonly bool _redirectOnReadKeyFailure;
        private bool _isInputRedirected;

        public ScriptedDriver(
            bool isRedirected,
            string? line = null,
            Action<string>? lineEcho = null,
            string? clipboardText = null,
            Func<string?>? clipboardReader = null,
            (int Left, int Top)? cursorPosition = null,
            Func<ConsoleInputGeometry?>? geometryProvider = null,
            Func<int, int, ConsoleInputGeometry?>? bufferPositionSetter = null,
            Func<int, ConsoleInputGeometry?>? rowReserver = null,
            bool cursorPositionAvailable = true,
            bool redirectOnReadKeyFailure = false)
        {
            _isInputRedirected = isRedirected;
            _line = line;
            _lineEcho = lineEcho;
            _clipboardText = clipboardText;
            _clipboardReader = clipboardReader;
            _cursorPosition = cursorPosition ?? (2, 1);
            _geometryProvider = geometryProvider;
            _bufferPositionSetter = bufferPositionSetter;
            _rowReserver = rowReserver;
            _cursorPositionAvailable = cursorPositionAvailable;
            _redirectOnReadKeyFailure = redirectOnReadKeyFailure;
        }

        public bool IsInputRedirected => _isInputRedirected;
        public Action? BeforeReadKey { get; init; }
        public Action? BeforeReadLine { get; init; }
        public int AbsoluteCursorSets { get; private set; }
        public List<(int Left, int Top)> AbsoluteCursorPositions { get; } = new();
        public int ClipboardReads { get; private set; }
        public int CursorPositionReads { get; private set; }
        public List<(int Left, int Top)> CursorPositionsRead { get; } = new();
        public int ReadLineCalls { get; private set; }
        public int RowsReserved { get; private set; }

        public ConsoleKeyInfo ReadKey()
        {
            BeforeReadKey?.Invoke();
            while (_steps.TryDequeue(out var step))
            {
                var key = step();
                if (key.HasValue)
                {
                    return key.Value;
                }
            }

            if (_redirectOnReadKeyFailure)
            {
                _isInputRedirected = true;
            }

            throw new InvalidOperationException("ScriptedDriver: no more keys queued.");
        }

        public string? ReadLine()
        {
            ReadLineCalls++;
            BeforeReadLine?.Invoke();
            if (_line is not null)
            {
                _lineEcho?.Invoke(_line);
            }

            return _line;
        }

        public string? ReadClipboardText()
        {
            ClipboardReads++;
            return _clipboardReader?.Invoke() ?? _clipboardText;
        }

        public ConsoleInputGeometry? GetConsoleGeometry()
        {
            CursorPositionReads++;
            var geometry = _geometryProvider is not null
                ? _geometryProvider()
                : _cursorPositionAvailable
                ? new ConsoleInputGeometry(
                    _cursorPosition!.Value.Left,
                    _cursorPosition.Value.Top,
                    BufferWidth: 80,
                    BufferHeight: 200,
                    WindowLeft: 0,
                    WindowTop: 0,
                    WindowWidth: 80,
                    WindowHeight: 25)
                : null;
            if (geometry.HasValue)
            {
                CursorPositionsRead.Add(
                    (geometry.Value.CursorLeft, geometry.Value.CursorTop));
            }

            return geometry;
        }

        public ConsoleInputGeometry? SetCursorPosition(int left, int top)
        {
            AbsoluteCursorSets++;
            AbsoluteCursorPositions.Add((left, top));
            return _bufferPositionSetter?.Invoke(left, top);
        }

        public ConsoleInputGeometry? ReserveRows(int rows)
        {
            RowsReserved += rows;
            return _rowReserver?.Invoke(rows);
        }

        public ScriptedDriver Type(string text)
        {
            foreach (var c in text)
            {
                Enqueue(new ConsoleKeyInfo(c, MapKey(c), shift: false, alt: false, control: false));
            }

            return this;
        }

        public ScriptedDriver Enter()
        {
            Enqueue(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
            return this;
        }

        public ScriptedDriver Backspace()
        {
            Enqueue(new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false));
            return this;
        }

        public ScriptedDriver Left(int count = 1)
        {
            for (var index = 0; index < count; index++)
            {
                Enqueue(WindowsLeftArrow);
            }

            return this;
        }

        public ScriptedDriver Right(int count = 1)
        {
            for (var index = 0; index < count; index++)
            {
                Enqueue(WindowsRightArrow);
            }

            return this;
        }

        public ScriptedDriver Key(ConsoleKey key, char keyChar)
        {
            Enqueue(new ConsoleKeyInfo(keyChar, key, false, false, false));
            return this;
        }

        public ScriptedDriver CtrlPlus(ConsoleKey key)
        {
            Enqueue(new ConsoleKeyInfo('\0', key, false, false, control: true));
            return this;
        }

        public ScriptedDriver HighSurrogate()
        {
            Enqueue(new ConsoleKeyInfo('\ud83d', ConsoleKey.NoName, false, false, false));
            return this;
        }

        public ScriptedDriver Action(Action action)
        {
            _steps.Enqueue(() =>
            {
                action();
                return null;
            });
            return this;
        }

        private void Enqueue(ConsoleKeyInfo key) =>
            _steps.Enqueue(() => key);

        private static ConsoleKey MapKey(char c) =>
            char.IsAsciiLetter(c)
                ? (ConsoleKey)char.ToUpperInvariant(c)
                : ConsoleKey.NoName;
    }

    private sealed class VirtualTerminalConsole : IAnsiConsole
    {
        private readonly TestConsole _inner;

        public VirtualTerminalConsole(
            int width,
            int height = 200,
            (int Left, int Top)? initialPosition = null,
            int windowLeft = 0,
            int? windowWidth = null,
            int windowTop = 0,
            int? windowHeight = null)
        {
            _inner = NewConsole(width);
            Terminal = new VirtualTerminal(
                width,
                height,
                initialPosition ?? (0, 1),
                windowLeft,
                windowWidth,
                windowTop,
                windowHeight);
        }

        public VirtualTerminal Terminal { get; }
        public string Output => _inner.Output;
        public Profile Profile => _inner.Profile;
        public IAnsiConsoleCursor Cursor => Terminal;
        public IAnsiConsoleInput Input => _inner.Input;
        public IExclusivityMode ExclusivityMode => _inner.ExclusivityMode;
        public RenderPipeline Pipeline => _inner.Pipeline;

        public void Clear(bool home)
        {
            _inner.Clear(home);
            Terminal.Clear(home);
        }

        public void Write(IRenderable renderable)
        {
            if (renderable is Rule)
            {
                return;
            }

            var outputLength = _inner.Output.Length;
            _inner.Write(renderable);
            Terminal.Write(_inner.Output[outputLength..]);
        }

        public void Resize(int width)
        {
            _inner.Profile.Width = width;
            Terminal.Resize(width);
        }
    }

    private sealed class VirtualTerminal : IAnsiConsoleCursor
    {
        public const string WideContinuation = "<wide>";

        private static readonly IReadOnlyDictionary<string, int> DeclaredCellWidths =
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["\u0301"] = 0,
                ["界"] = 2,
                ["😀"] = 2,
                ["👩‍💻"] = 2,
                ["👨‍👩‍👧‍👦"] = 2,
                ["❤️"] = 2,
                ["🇺🇸"] = 2,
                ["👍🏽"] = 2,
                ["1️⃣"] = 2,
            };

        private Dictionary<(int Left, int Top), string> _cells = new();
        private readonly List<TerminalWriteOperation> _writeOperations = [];
        private int _height;
        private int _windowHeight;
        private readonly List<(int Left, int Top)> _cursorPositionsSet = [];
        private readonly bool _windowWidthTracksBuffer;
        private int _width;
        private int _windowLeft;
        private int _windowWidth;
        private int _windowTop;
        private int _left;
        private int _top;

        public VirtualTerminal(
            int width,
            int height,
            (int Left, int Top) initialPosition,
            int windowLeft,
            int? windowWidth,
            int windowTop,
            int? windowHeight)
        {
            _width = width;
            _height = height;
            _windowLeft = windowLeft;
            _windowWidth = windowWidth ?? width;
            _windowTop = windowTop;
            _windowHeight = windowHeight ?? Math.Min(25, height);
            _windowWidthTracksBuffer = windowWidth is null;
            _left = initialPosition.Left;
            _top = initialPosition.Top;
        }

        public (int Left, int Top) CursorPosition => (_left, _top);
        public IReadOnlyList<(int Left, int Top)> CursorPositionsSet => _cursorPositionsSet;
        public int WindowTop => _windowTop;
        public TerminalOperationCounts Operations =>
            new(CursorSetCount, WriteCallCount, CellWriteCount);
        public IReadOnlyList<TerminalWriteOperation> WriteOperations => _writeOperations;
        private int CursorSetCount { get; set; }
        private int WriteCallCount { get; set; }
        private int CellWriteCount { get; set; }
        public ConsoleInputGeometry Geometry =>
            new(
                _left,
                _top,
                _width,
                BufferHeight: _height,
                WindowLeft: _windowLeft,
                WindowTop: _windowTop,
                WindowWidth: _windowWidth,
                WindowHeight: _windowHeight);
        public (int Left, int Top) PositionBeforeFinalNewLine { get; private set; }

        public string VisibleText =>
            string.Concat(
                _cells
                    .OrderBy(cell => cell.Key.Top)
                    .ThenBy(cell => cell.Key.Left)
                    .Where(cell => cell.Value != WideContinuation)
                    .Select(cell => cell.Value));

        public string? Cell(int left, int top) =>
            _cells.GetValueOrDefault((left, top));

        public IEnumerable<string?> CellsAfter(
            (int Left, int Top) start,
            int count)
        {
            var offset = (start.Top * _width) + start.Left;
            for (var index = 0; index < count; index++)
            {
                var absolute = offset + index;
                yield return Cell(absolute % _width, absolute / _width);
            }
        }

        public string ReadCells(
            (int Left, int Top) start,
            int count) =>
            string.Concat(
                CellsAfter(start, count)
                    .Where(cell => cell is not null and not WideContinuation));

        public void Write(string text)
        {
            if (text.Length > 0)
            {
                WriteCallCount++;
            }

            for (var index = 0; index < text.Length;)
            {
                if (text[index] == '\r')
                {
                    PositionBeforeFinalNewLine = CursorPosition;
                    _left = 0;
                    index++;
                    if (index < text.Length && text[index] == '\n')
                    {
                        _top++;
                        ReconcileViewport();
                        index++;
                    }

                    continue;
                }

                if (text[index] == '\n')
                {
                    PositionBeforeFinalNewLine = CursorPosition;
                    _left = 0;
                    _top++;
                    ReconcileViewport();
                    index++;
                    continue;
                }

                var element = StringInfo.GetNextTextElement(text, index);
                index += element.Length;
                WriteTextElement(element);
            }
        }

        public void Move(CursorDirection direction, int steps)
        {
            switch (direction)
            {
                case CursorDirection.Left:
                    _left = Math.Max(0, _left - steps);
                    break;
                case CursorDirection.Right:
                    _left = Math.Min(_width - 1, _left + steps);
                    break;
                case CursorDirection.Up:
                    _top = Math.Max(0, _top - steps);
                    break;
                case CursorDirection.Down:
                    _top += steps;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(direction));
            }

            ReconcileViewport();
        }

        public void SetPosition(int column, int line)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(column, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(column, _windowWidth);
            ArgumentOutOfRangeException.ThrowIfLessThan(line, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(line, _windowHeight);

            CursorSetCount++;
            _left = _windowLeft + column - 1;
            _top = _windowTop + line - 1;
            _cursorPositionsSet.Add(CursorPosition);
        }

        public ConsoleInputGeometry? SetBufferPosition(int left, int top)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(left);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(left, _width);
            ArgumentOutOfRangeException.ThrowIfNegative(top);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(top, _height);

            CursorSetCount++;
            _left = left;
            _top = top;
            ReconcileViewport();
            _cursorPositionsSet.Add(CursorPosition);
            return Geometry;
        }

        public void Show(bool show)
        {
        }

        public void Clear(bool home)
        {
            _cells.Clear();
            if (home)
            {
                _left = 0;
                _top = 0;
            }
        }

        public void Resize(int width)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);

            var oldWidth = _width;
            var cursorOffset = (_top * oldWidth) + _left;
            var resized = new Dictionary<(int Left, int Top), string>();
            foreach (var cell in _cells)
            {
                var offset = (cell.Key.Top * oldWidth) + cell.Key.Left;
                var position = (Left: offset % width, Top: offset / width);
                if (position.Top < _height)
                {
                    resized[position] = cell.Value;
                }
            }

            _cells = resized;
            _width = width;
            if (_windowWidthTracksBuffer)
            {
                _windowWidth = width;
            }
            else
            {
                _windowWidth = Math.Min(_windowWidth, width);
            }

            _windowLeft = Math.Min(_windowLeft, width - _windowWidth);
            _left = cursorOffset % width;
            _top = cursorOffset / width;
            ReconcileViewport();
        }

        public void ResizeAnchored(
            int width,
            int height,
            (int Left, int Top) cursorPosition)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            ArgumentOutOfRangeException.ThrowIfNegative(cursorPosition.Left);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(
                cursorPosition.Left,
                width);
            ArgumentOutOfRangeException.ThrowIfNegative(cursorPosition.Top);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(
                cursorPosition.Top,
                height);

            var oldWidth = _width;
            var oldCursorOffset = ((long)_top * oldWidth) + _left;
            var newCursorOffset =
                ((long)cursorPosition.Top * width) + cursorPosition.Left;
            var offsetDelta = newCursorOffset - oldCursorOffset;
            var resized = new Dictionary<(int Left, int Top), string>();
            foreach (var cell in _cells)
            {
                var offset =
                    ((long)cell.Key.Top * oldWidth) +
                    cell.Key.Left +
                    offsetDelta;
                if (offset < 0)
                {
                    continue;
                }

                var position = (
                    Left: (int)(offset % width),
                    Top: (int)(offset / width));
                if (position.Top < height)
                {
                    resized[position] = cell.Value;
                }
            }

            _cells = resized;
            _width = width;
            _height = height;
            _windowLeft = 0;
            _windowWidth = width;
            _windowTop = 0;
            _windowHeight = height;
            _left = cursorPosition.Left;
            _top = cursorPosition.Top;
        }

        public void ScrollUp(int rows)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);

            _cells = _cells
                .Where(cell => cell.Key.Top >= rows)
                .ToDictionary(
                    cell => (cell.Key.Left, cell.Key.Top - rows),
                    cell => cell.Value);
            _top = Math.Max(0, _top - rows);
            _windowTop = Math.Max(0, _windowTop - rows);
        }

        public ConsoleInputGeometry? ReserveRows(int rows)
        {
            ScrollUp(rows);
            return Geometry;
        }

        public void ResetOperations()
        {
            CursorSetCount = 0;
            WriteCallCount = 0;
            CellWriteCount = 0;
            _writeOperations.Clear();
            _cursorPositionsSet.Clear();
        }

        private void WriteTextElement(string element)
        {
            var cellWidth = GetDeclaredCellWidth(element);
            if (cellWidth == 0)
            {
                _writeOperations.Add(
                    new TerminalWriteOperation(CursorPosition, element, cellWidth));
                AppendZeroWidthElement(element);
                return;
            }

            if (_left > 0 && cellWidth > _width - _left)
            {
                _left = 0;
                _top++;
                ReconcileViewport();
            }

            var occupiedWidth = Math.Min(cellWidth, _width);
            _writeOperations.Add(
                new TerminalWriteOperation(CursorPosition, element, occupiedWidth));
            CellWriteCount += occupiedWidth;
            _cells[(_left, _top)] = element;
            for (var cell = 1; cell < occupiedWidth; cell++)
            {
                _cells[(_left + cell, _top)] = WideContinuation;
            }

            _left += occupiedWidth;
            if (_left == _width)
            {
                _left = 0;
                _top++;
                ReconcileViewport();
                return;
            }

            ReconcileViewport();
        }

        private static int GetDeclaredCellWidth(string element)
        {
            if (DeclaredCellWidths.TryGetValue(element, out var width))
            {
                return width;
            }

            foreach (var rune in element.EnumerateRunes())
            {
                if (Rune.GetUnicodeCategory(rune) is not (
                    UnicodeCategory.NonSpacingMark or
                    UnicodeCategory.SpacingCombiningMark or
                    UnicodeCategory.EnclosingMark or
                    UnicodeCategory.Format))
                {
                    return 1;
                }
            }

            return 0;
        }

        private void ReconcileViewport()
        {
            if (_top >= _height)
            {
                ScrollUp(_top - _height + 1);
            }

            if (_left < _windowLeft)
            {
                _windowLeft = _left;
            }
            else if (_left >= _windowLeft + _windowWidth)
            {
                _windowLeft = Math.Min(
                    _left - _windowWidth + 1,
                    _width - _windowWidth);
            }

            if (_top < _windowTop)
            {
                _windowTop = _top;
            }
            else if (_top >= _windowTop + _windowHeight)
            {
                _windowTop = Math.Min(
                    _top - _windowHeight + 1,
                    _height - _windowHeight);
            }
        }

        private void AppendZeroWidthElement(string element)
        {
            var position = _left > 0
                ? (_left - 1, _top)
                : (_width - 1, Math.Max(0, _top - 1));
            while (_cells.GetValueOrDefault(position) == WideContinuation &&
                   position.Item1 > 0)
            {
                position.Item1--;
            }

            if (_cells.TryGetValue(position, out var value))
            {
                _cells[position] = value + element;
            }
        }
    }

    private readonly record struct TerminalOperationCounts(
        int CursorSets,
        int WriteCalls,
        int CellWrites)
    {
        public int Total => CursorSets + WriteCalls + CellWrites;
    }

    private readonly record struct TerminalWriteOperation(
        (int Left, int Top) Position,
        string Text,
        int CellWidth);
}
