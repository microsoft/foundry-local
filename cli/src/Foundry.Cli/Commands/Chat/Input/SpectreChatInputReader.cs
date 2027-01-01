// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Foundry.Cli.Commands.Chat.Input;

/// <summary>
/// Production <see cref="IChatInputReader"/>. Renders the input area as:
/// <list type="number">
///   <item>A cyan horizontal rule that separates this turn from the
///     previous one.</item>
///   <item>An inline cyan <c>❯ </c> prompt followed by a dim-grey
///     <c>Type a message...</c> ghost placeholder. Cursor lives right
///     after the chevron so the user types <em>into</em> the placeholder;
///     the first printable keystroke wipes it.</item>
///   <item>Typed and pasted text is rendered in dim grey as it is edited,
///     so submitting a wrapped prompt never needs a duplicate redraw.</item>
/// </list>
/// </summary>
/// <remarks>
/// Two paths:
/// <list type="bullet">
///   <item><b>Interactive TTY:</b> per-key <see cref="Console.ReadKey(bool)"/>
///     loop. Handles Enter, Backspace, Left/Right and Home/End navigation, Unicode text,
///     and Ctrl+V clipboard insertion without treating pasted line breaks
///     as submission.</item>
///   <item><b>Redirected stdin</b> (tests, piped automation): falls back
///     to a single <see cref="TextReader.ReadLine"/>. No placeholder or
///     dim-grey re-render — both need an interactive cursor.</item>
/// </list>
/// All cursor / line manipulation goes through <see cref="IAnsiConsole.Cursor"/>
/// so the test console (Spectre.Console.Testing) sees the same intent the
/// real terminal does.
/// </remarks>
public sealed class SpectreChatInputReader : IChatInputReader
{
    private static readonly Color FrameColor = new(0x06, 0xB6, 0xD4);

    private readonly IAnsiConsole _console;
    private readonly IConsoleInputDriver _driver;

    public SpectreChatInputReader()
        : this(Output.AnsiConsoleFactory.Create(), SystemConsoleInputDriver.Instance)
    {
    }

    /// <summary>Test-friendly constructor.</summary>
    internal SpectreChatInputReader(
        IAnsiConsole console,
        IConsoleInputDriver driver)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(driver);
        _console = console;
        _driver = driver;
    }

    public async Task<string?> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Cyan rule above the input area — same visual divider that ships
        // in the original UX. Anchors each turn so the eye can scan the
        // transcript top-to-bottom.
        _console.Write(new Rule { Style = new Style(FrameColor) });

        // The ghost-placeholder + cursor-rewind dance only works on ANSI
        // capable consoles. When stdin is piped OR the writer is a plain
        // file (redirected stdout, dumb terminal), fall back to the
        // simple line-reader path.
        if (_driver.IsInputRedirected)
        {
            return await ReadFromLineInputAsync(LineInputMode.Redirected, cancellationToken).ConfigureAwait(false);
        }
        if (!_console.Profile.Capabilities.Ansi)
        {
            return await ReadFromLineInputAsync(LineInputMode.AttachedTerminal, cancellationToken).ConfigureAwait(false);
        }

        return await ReadInteractiveAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Line-mode read. Prints just the chevron prompt (no placeholder —
    /// non-interactive consoles can't support ghost-text overwrite) and
    /// reads one line. Redirected input needs an explicit echo; attached
    /// terminals already echo <see cref="Console.In"/> reads.
    /// </summary>
    private Task<string?> ReadFromLineInputAsync(LineInputMode inputMode, CancellationToken cancellationToken)
    {
        _console.Markup($"[{ChatInputUx.PromptHex}]{ChatInputUx.PromptGlyph}[/] ");
        return ReadLineAsync(inputMode, cancellationToken);
    }

    private async Task<string?> ReadLineAsync(LineInputMode inputMode, CancellationToken cancellationToken)
    {
        // Console.In's synchronized reader blocks even in ReadLineAsync.
        // Cancel the wait instead; the pending background read cannot prevent
        // session/process exit or publish a late line to the cancelled session.
        var line = await Task.Run(_driver.ReadLine, cancellationToken)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (inputMode == LineInputMode.Redirected)
        {
            _console.WriteLine(line ?? string.Empty);
        }

        return line;
    }

    private enum LineInputMode
    {
        AttachedTerminal,
        Redirected,
    }

    /// <summary>
    /// Interactive read. Draws the placeholder, repositions the cursor to
    /// the input column, then consumes keys one at a time. Returns the
    /// finished string on Enter or <c>null</c> on Ctrl+C / Ctrl+D / Ctrl+Z
    /// (treated as EOF).
    /// </summary>
    private async Task<string?> ReadInteractiveAsync(CancellationToken cancellationToken)
    {
        _console.Markup($"[{ChatInputUx.PromptHex}]{ChatInputUx.PromptGlyph}[/] ");

        var initialGeometry = _driver.GetConsoleGeometry();
        if (initialGeometry is not { IsValid: true })
        {
            return await ReadLineAsync(LineInputMode.AttachedTerminal, cancellationToken).ConfigureAwait(false);
        }

        var editor = new InteractiveLineEditor(
            _console,
            _driver,
            initialGeometry.Value);
        editor.ShowPlaceholder();

        var editingStarted = false;
        var pendingHighSurrogate = '\0';
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                ConsoleKeyInfo key;
                try
                {
                    key = _driver.ReadKey(cancellationToken);
                }
                catch (InvalidOperationException exception)
                {
                    if (editingStarted)
                    {
                        throw new InteractiveConsoleUnavailableException(exception);
                    }

                    editor.ClearForFallback();
                    var inputMode = _driver.IsInputRedirected
                        ? LineInputMode.Redirected
                        : LineInputMode.AttachedTerminal;
                    return await ReadLineAsync(inputMode, cancellationToken).ConfigureAwait(false);
                }

                editingStarted = true;

                if (pendingHighSurrogate != '\0')
                {
                    if (char.IsLowSurrogate(key.KeyChar))
                    {
                        editor.Insert(string.Concat(pendingHighSurrogate, key.KeyChar));
                        pendingHighSurrogate = '\0';
                        continue;
                    }

                    pendingHighSurrogate = '\0';
                }

                // Ctrl+C / Ctrl+D / Ctrl+Z — treat as EOF.
                if ((key.Modifiers & ConsoleModifiers.Control) != 0 &&
                    (key.Key == ConsoleKey.C ||
                     key.Key == ConsoleKey.D ||
                     key.Key == ConsoleKey.Z))
                {
                    editor.EndLine();
                    return null;
                }

                if ((key.Modifiers & ConsoleModifiers.Control) != 0 &&
                    key.Key == ConsoleKey.V)
                {
                    string? clipboardText;
                    try
                    {
                        clipboardText = _driver.ReadClipboardText();
                    }
                    catch (ExternalException)
                    {
                        continue;
                    }
                    catch (IOException)
                    {
                        continue;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        continue;
                    }
                    catch (PlatformNotSupportedException)
                    {
                        continue;
                    }
                    catch (TimeoutException)
                    {
                        continue;
                    }

                    var pasted = NormalizePastedText(clipboardText);
                    if (pasted.Length > 0)
                    {
                        editor.Insert(pasted);
                    }

                    continue;
                }

                switch (key.Key)
                {
                    case ConsoleKey.Enter:
                        if (editor.IsEmpty)
                        {
                            // Empty Enter: stay put. Don't return, don't move
                            // the cursor down, don't trigger a fresh rule +
                            // chevron + placeholder on the next loop iteration.
                            // The ghost placeholder is still visible and the
                            // cursor is still at the input column, so the user
                            // simply keeps typing.
                            continue;
                        }

                        editor.EndLine();
                        return editor.Text;

                    case ConsoleKey.Backspace:
                        editor.Backspace();
                        continue;

                    case ConsoleKey.LeftArrow:
                        editor.MoveLeft();
                        continue;

                    case ConsoleKey.RightArrow:
                        editor.MoveRight();
                        continue;

                    case ConsoleKey.Home:
                        editor.MoveHome();
                        continue;

                    case ConsoleKey.End:
                        editor.MoveEnd();
                        continue;

                    default:
                        if (char.IsHighSurrogate(key.KeyChar))
                        {
                            pendingHighSurrogate = key.KeyChar;
                            continue;
                        }

                        if (char.IsLowSurrogate(key.KeyChar) ||
                            char.IsControl(key.KeyChar))
                        {
                            // Ignore incomplete Unicode and non-editing control keys.
                            continue;
                        }

                        editor.Insert(key.KeyChar.ToString());
                        continue;
                }
            }
        }
        catch
        {
            editor.TryEndLine();
            throw;
        }
    }

    private static string NormalizePastedText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var normalized = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '\r')
            {
                normalized.Append(' ');
                if (index + 1 < text.Length && text[index + 1] == '\n')
                {
                    index++;
                }

                continue;
            }

            if (character is '\n' or '\t')
            {
                normalized.Append(' ');
                continue;
            }

            if (char.IsHighSurrogate(character))
            {
                if (index + 1 < text.Length &&
                    char.IsLowSurrogate(text[index + 1]))
                {
                    normalized.Append(character);
                    normalized.Append(text[++index]);
                }

                continue;
            }

            if (char.IsLowSurrogate(character))
            {
                continue;
            }

            if (!char.IsControl(character))
            {
                normalized.Append(character);
            }
        }

        return normalized.ToString();
    }

    private sealed class InteractiveLineEditor
    {
        private readonly IAnsiConsole _console;
        private readonly IConsoleInputDriver _driver;
        private readonly StringBuilder _buffer = new();
        private List<int> _textElementStarts = [];
        private HashSet<ScreenPosition> _renderedCells = [];
        private TextLayout? _renderedLayout;
        private LogicalTextLayout? _logicalLayout;
        private LogicalTextLayout? _mappedLogicalLayout;
        private TextLayout? _mappedLayout;
        private (int Top, int Count, int Origin) _mappedRows;
        private ConsoleInputGeometry _geometry;
        private ScreenPosition _origin;
        private ScreenPosition _expectedCursor;
        private bool _placeholderVisible;
        private bool _lineEnded;
        private bool _endingLine;
        private int _caret;
        private int _viewportTopRow;
        private bool _viewportNeedsRecentering;
        private int _nonAsciiCharacterCount;

        public InteractiveLineEditor(
            IAnsiConsole console,
            IConsoleInputDriver driver,
            ConsoleInputGeometry geometry)
        {
            _console = console;
            _driver = driver;
            _geometry = geometry;
            _origin = new ScreenPosition(
                geometry.CursorLeft,
                geometry.CursorTop);
            _expectedCursor = _origin;
            _console.Profile.Width = geometry.BufferWidth;
        }

        public bool IsEmpty => _buffer.Length == 0;
        public string Text => _buffer.ToString();

        public void ShowPlaceholder()
        {
            _placeholderVisible = true;
            Redraw(
                CreateCurrentLayout(),
                caretIndex: 0);
        }

        public void Insert(string text)
        {
            if (text.Length == 0)
            {
                return;
            }

            SynchronizeGeometry(redrawAfterResize: true);
            if (_caret == _buffer.Length)
            {
                var suffixStart = _textElementStarts.Count == 0
                    ? 0
                    : _textElementStarts[^1];
                var previousSuffix = _buffer.ToString(
                    suffixStart,
                    _buffer.Length - suffixStart);
                var candidateSuffix = string.Concat(previousSuffix, text);
                var sanitizedSuffix = RemoveStandaloneZeroWidthElements(
                    candidateSuffix,
                    previousSuffix.Length + text.Length);
                if (sanitizedSuffix.Text.Equals(
                        previousSuffix,
                        StringComparison.Ordinal))
                {
                    return;
                }

                var previousNonAsciiCount = CountNonAsciiCharacters(
                    _buffer,
                    suffixStart,
                    _buffer.Length - suffixStart);
                var replacementNonAsciiCount =
                    CountNonAsciiCharacters(sanitizedSuffix.Text);
                CreateBufferLayout().ReplaceTail(
                    suffixStart,
                    sanitizedSuffix.Text);
                _nonAsciiCharacterCount +=
                    replacementNonAsciiCount - previousNonAsciiCount;
                _caret = RemapEditEndpoint(
                    _textElementStarts,
                    suffixStart + sanitizedSuffix.Endpoint,
                    _buffer.Length);
                _mappedLayout = null;
                _placeholderVisible = false;
                RedrawBuffer();
                return;
            }

            var previousText = _buffer.ToString();
            var insertionEnd = _caret + text.Length;
            var candidate = previousText.Insert(_caret, text);
            var sanitized = RemoveStandaloneZeroWidthElements(
                candidate,
                insertionEnd);
            if (sanitized.Text == previousText)
            {
                return;
            }

            _logicalLayout = null;
            _buffer.Clear();
            _buffer.Append(sanitized.Text);
            _textElementStarts = StringInfo.ParseCombiningCharacters(sanitized.Text).ToList();
            _nonAsciiCharacterCount = CountNonAsciiCharacters(sanitized.Text);
            _caret = RemapEditEndpoint(
                _textElementStarts,
                sanitized.Endpoint,
                sanitized.Text.Length);
            _placeholderVisible = false;
            RedrawBuffer();
        }

        public void Backspace()
        {
            SynchronizeGeometry(redrawAfterResize: true);
            if (_caret == 0)
            {
                return;
            }

            if (_caret == _buffer.Length)
            {
                var tailStart = _textElementStarts[^1];
                var removedNonAsciiCount = CountNonAsciiCharacters(
                    _buffer,
                    tailStart,
                    _buffer.Length - tailStart);
                CreateBufferLayout().ReplaceTail(tailStart, string.Empty);
                _nonAsciiCharacterCount -= removedNonAsciiCount;
                _caret = tailStart;
                _mappedLayout = null;
                RedrawBuffer();
                return;
            }

            var removeAt = PreviousTextElementIndex(_textElementStarts, _caret);
            _logicalLayout = null;
            _buffer.Remove(removeAt, _caret - removeAt);
            var remainingText = _buffer.ToString();
            _textElementStarts = StringInfo.ParseCombiningCharacters(remainingText).ToList();
            _nonAsciiCharacterCount = CountNonAsciiCharacters(remainingText);
            _caret = RemapEditEndpoint(
                _textElementStarts,
                removeAt,
                _buffer.Length);
            RedrawBuffer();
        }

        public void MoveLeft()
        {
            SynchronizeGeometry(redrawAfterResize: true);
            if (_caret == 0)
            {
                return;
            }

            _caret = _nonAsciiCharacterCount == 0
                ? _caret - 1
                : PreviousTextElementIndex(_textElementStarts, _caret);
            MoveCaret(_caret);
        }

        public void MoveRight()
        {
            SynchronizeGeometry(redrawAfterResize: true);
            if (_caret == _buffer.Length)
            {
                return;
            }

            _caret = _nonAsciiCharacterCount == 0
                ? _caret + 1
                : NextTextElementIndex(_textElementStarts, _caret, _buffer.Length);
            MoveCaret(_caret);
        }

        public void MoveHome()
        {
            SynchronizeGeometry(redrawAfterResize: true);
            _caret = 0;
            MoveCaret(_caret);
        }

        public void MoveEnd()
        {
            SynchronizeGeometry(redrawAfterResize: true);
            _caret = _buffer.Length;
            MoveCaret(_caret);
        }

        public void EndLine()
        {
            if (_lineEnded)
            {
                return;
            }

            SynchronizeGeometry(redrawAfterResize: true);
            if (_placeholderVisible)
            {
                ClearRenderedCells();
                _renderedCells.Clear();
                _renderedLayout = null;
                _placeholderVisible = false;
            }

            _endingLine = true;
            _mappedLayout = null;
            if (_renderedLayout is { HasViewportHint: true })
            {
                _renderedLayout = null;
            }

            MoveCaret(_buffer.Length);

            try
            {
                _console.WriteLine();
                _lineEnded = true;
            }
            catch (IOException exception)
            {
                throw new InteractiveConsoleUnavailableException(exception);
            }
        }

        public void TryEndLine()
        {
            try
            {
                EndLine();
            }
            catch (Exception)
            {
                // Preserve the original exception; terminal cleanup is best effort.
            }
        }

        public void ClearForFallback()
        {
            SynchronizeGeometry(redrawAfterResize: false);
            EnsureRenderedCellsCanBeCleared();
            ClearRenderedCells();
            _renderedCells.Clear();
            _renderedLayout = null;
            _placeholderVisible = false;
            SetCursor(_origin);
        }

        private void SynchronizeGeometry(bool redrawAfterResize)
        {
            var current = _driver.GetConsoleGeometry();
            if (current is not { IsValid: true })
            {
                throw new InteractiveConsoleUnavailableException();
            }

            var nextGeometry = current.Value;
            var actualCursor = new ScreenPosition(
                nextGeometry.CursorLeft,
                nextGeometry.CursorTop);
            if (nextGeometry.BufferWidth == _geometry.BufferWidth)
            {
                ReconcileVerticalMovement(actualCursor);
                var displayNeedsRedraw =
                    _renderedLayout is null;
                var bufferHeightChanged =
                    nextGeometry.BufferHeight != _geometry.BufferHeight;
                _geometry = nextGeometry;
                if (bufferHeightChanged)
                {
                    _origin = _origin with
                    {
                        Top = Math.Min(
                            _origin.Top,
                            nextGeometry.BufferHeight - 1),
                    };
                    _renderedCells = _renderedCells
                        .Where(position =>
                            nextGeometry.ContainsBufferPosition(
                                position.Left,
                                position.Top))
                        .ToHashSet();
                    _renderedLayout = null;
                    _viewportNeedsRecentering = true;
                    displayNeedsRedraw = true;
                }

                ValidateOrigin();
                if (displayNeedsRedraw &&
                    redrawAfterResize)
                {
                    EnsureRenderedCellsCanBeCleared();
                    RedrawCurrentDisplay();
                }

                return;
            }

            ReconcileResize(nextGeometry, actualCursor);
            _geometry = nextGeometry;
            _console.Profile.Width = nextGeometry.BufferWidth;
            ValidateOrigin();
            if (redrawAfterResize)
            {
                EnsureRenderedCellsCanBeCleared();
                RedrawCurrentDisplay();
            }
        }

        private void ReconcileVerticalMovement(ScreenPosition actualCursor)
        {
            if (actualCursor.Left != _expectedCursor.Left)
            {
                throw new InteractiveConsoleUnavailableException();
            }

            var topDelta = actualCursor.Top - _expectedCursor.Top;
            if (topDelta == 0)
            {
                return;
            }

            _origin = _origin with { Top = _origin.Top + topDelta };
            _expectedCursor = actualCursor;
            ShiftRenderedRows(topDelta);
            if (_origin.Top < 0)
            {
                _viewportTopRow += -_origin.Top;
                _origin = _origin with { Top = 0 };
                _renderedLayout = null;
                _viewportNeedsRecentering = true;
            }
        }

        private void ReconcileResize(
            ConsoleInputGeometry nextGeometry,
            ScreenPosition actualCursor)
        {
            var oldWidth = _geometry.BufferWidth;
            var newWidth = nextGeometry.BufferWidth;
            var transformedCursor = ReflowPosition(
                _expectedCursor,
                oldWidth,
                newWidth);
            var cursorOffsetDelta =
                GetOffset(actualCursor, newWidth) -
                GetOffset(_expectedCursor, oldWidth);
            var transformedOrigin = ReflowPosition(
                _origin,
                oldWidth,
                newWidth,
                cursorOffsetDelta);
            var originLeft =
                transformedCursor.Left == actualCursor.Left
                    ? transformedOrigin.Left
                    : _origin.Left;
            if (originLeft >= newWidth)
            {
                throw new InteractiveConsoleUnavailableException();
            }

            _origin = new ScreenPosition(
                originLeft,
                Math.Clamp(
                    transformedOrigin.Top,
                    0,
                    nextGeometry.BufferHeight - 1));
            _renderedCells = _renderedCells
                .Select(position => ReflowPosition(
                    position,
                    oldWidth,
                    newWidth,
                    cursorOffsetDelta))
                .Where(position =>
                    nextGeometry.ContainsBufferPosition(
                        position.Left,
                        position.Top))
                .ToHashSet();
            _renderedLayout = null;
            _expectedCursor = actualCursor;
            _viewportNeedsRecentering = true;
        }

        private static long GetOffset(
            ScreenPosition position,
            int width) =>
            ((long)position.Top * width) + position.Left;

        private static ScreenPosition ReflowPosition(
            ScreenPosition position,
            int oldWidth,
            int newWidth,
            long offsetDelta = 0)
        {
            var offset =
                GetOffset(position, oldWidth) +
                offsetDelta;
            var top = Math.DivRem(
                offset,
                (long)newWidth,
                out var left);
            if (left < 0)
            {
                left += newWidth;
                top--;
            }

            if (top is < int.MinValue or > int.MaxValue)
            {
                throw new InteractiveConsoleUnavailableException();
            }

            return new ScreenPosition((int)left, (int)top);
        }

        private void EnsureRenderedCellsCanBeCleared()
        {
            var bottomRight = new ScreenPosition(
                _geometry.BufferWidth - 1,
                _geometry.BufferHeight - 1);
            if (!_renderedCells.Contains(bottomRight))
            {
                return;
            }

            if (_expectedCursor.Top == 0)
            {
                if (_geometry.BufferHeight < 2)
                {
                    throw new InteractiveConsoleUnavailableException();
                }

                // ReserveRows preserves the cursor by moving it upward.
                // Temporarily move a row-zero caret down so cleanup can scroll.
                SetCursor(_expectedCursor with { Top = 1 });
            }

            ReserveRows(1);

            if (_origin.Top == 0)
            {
                _viewportTopRow++;
                _viewportNeedsRecentering = true;
            }
            else
            {
                _origin = _origin with { Top = _origin.Top - 1 };
            }

            _renderedLayout = null;
        }

        private void RedrawCurrentDisplay()
        {
            var caretIndex = _placeholderVisible
                ? 0
                : _caret;
            Redraw(CreateCurrentLayout(), caretIndex);
        }

        private void RedrawBuffer() =>
            RedrawChangedSuffix(CreateBufferLayout(), _caret);

        private LogicalTextLayout CreateBufferLayout()
        {
            if (_logicalLayout is not null &&
                _logicalLayout.Width == _geometry.BufferWidth &&
                _logicalLayout.OriginLeft == _origin.Left)
            {
                return _logicalLayout;
            }

            _logicalLayout = CreateLayout(
                _buffer,
                new ScreenPosition(_origin.Left, 0),
                _geometry.BufferWidth,
                _textElementStarts);
            return _logicalLayout;
        }

        private LogicalTextLayout CreateCurrentLayout() =>
            _placeholderVisible
                ? CreateLayout(
                    new StringBuilder(ChatInputUx.PlaceholderText),
                    new ScreenPosition(_origin.Left, 0),
                    _geometry.BufferWidth)
                : CreateBufferLayout();

        private void Redraw(LogicalTextLayout layout, int caretIndex)
        {
            var prepared = PrepareLayout(layout, caretIndex);
            EnsureLayoutFits(prepared.Layout);
            RenderLayout(
                prepared.Layout,
                caretIndex,
                firstTokenIndex: 0,
                cellsToClear: _renderedCells.ToArray());
        }

        private void RedrawChangedSuffix(LogicalTextLayout layout, int caretIndex)
        {
            var prepared = PrepareLayout(layout, caretIndex);
            EnsureLayoutFits(prepared.Layout);

            var firstChangedToken =
                prepared.ViewportChanged ||
                _renderedLayout is null
                ? 0
                : CountUnchangedPrefix(
                    _renderedLayout,
                    prepared.Layout);
            var staleCells = _renderedCells
                .Except(prepared.Layout.Cells)
                .ToArray();
            RenderLayout(
                prepared.Layout,
                caretIndex,
                firstChangedToken,
                staleCells);
        }

        private void MoveCaret(int caretIndex)
        {
            var prepared = PrepareLayout(
                CreateBufferLayout(),
                caretIndex);
            if (prepared.ViewportChanged ||
                _renderedLayout is null)
            {
                RenderLayout(
                    prepared.Layout,
                    caretIndex,
                    firstTokenIndex: 0,
                    cellsToClear: _renderedCells.ToArray());
                return;
            }

            SetCursor(prepared.Layout.GetCursor(caretIndex));
        }

        private void RenderLayout(
            TextLayout layout,
            int caretIndex,
            int firstTokenIndex,
            IReadOnlyCollection<ScreenPosition> cellsToClear)
        {
            var restorePrompt = ShouldRestorePrompt(cellsToClear);
            ClearCells(cellsToClear);

            for (var index = firstTokenIndex; index < layout.Tokens.Count; index++)
            {
                var token = layout.Tokens[index];
                SetCursor(token.Position);
                WriteDim(token.Text, token.CellWidth);
            }

            if (restorePrompt)
            {
                RenderPrompt();
            }

            _renderedCells = layout.Cells.ToHashSet();
            _renderedLayout = layout;
            SetCursor(layout.GetCursor(caretIndex));
        }

        private bool ShouldRestorePrompt(
            IReadOnlyCollection<ScreenPosition> cellsToClear)
        {
            if (_viewportTopRow != 0)
            {
                return false;
            }

            var promptCells = GetPromptCells();
            return promptCells.Count > 0 &&
                   promptCells.Any(cellsToClear.Contains);
        }

        private IReadOnlyList<ScreenPosition> GetPromptCells()
        {
            var cellCount =
                GetTextElementCellWidth(ChatInputUx.PromptGlyph) + 1;
            var cells = new List<ScreenPosition>(cellCount);
            for (var index = 0; index < cellCount; index++)
            {
                var position = ReflowPosition(
                    _origin,
                    _geometry.BufferWidth,
                    _geometry.BufferWidth,
                    index - cellCount);
                if (!_geometry.ContainsBufferPosition(
                        position.Left,
                        position.Top))
                {
                    return [];
                }

                cells.Add(position);
            }

            return cells;
        }

        private void RenderPrompt()
        {
            var promptCells = GetPromptCells();
            if (promptCells.Count == 0)
            {
                return;
            }

            SetCursor(promptCells[0]);
            try
            {
                _console.Markup(
                    $"[{ChatInputUx.PromptHex}]{ChatInputUx.PromptGlyph}[/]");
                ReconcileGeometryAfterWrite(
                    GetTextElementCellWidth(ChatInputUx.PromptGlyph));
                WritePlain(" ");
            }
            catch (IOException exception)
            {
                throw new InteractiveConsoleUnavailableException(exception);
            }
        }

        private PreparedLayout PrepareLayout(
            LogicalTextLayout logicalLayout,
            int caretIndex)
        {
            ReserveRowsForLayout(logicalLayout);

            var availableRows =
                _geometry.BufferHeight - _origin.Top;
            if (availableRows <= 0)
            {
                throw new InteractiveConsoleUnavailableException();
            }

            var nextViewportTop = 0;
            var renderedRowCount = availableRows;
            if (logicalLayout.Bottom >= availableRows)
            {
                if (availableRows < 2)
                {
                    throw new InteractiveConsoleUnavailableException();
                }

                // Leave the final physical row unused while virtualized.
                // A write that fills the preceding row can then wrap safely
                // without scrolling the console buffer underneath the editor.
                renderedRowCount = availableRows - 1;
                var caret = logicalLayout.GetCursor(caretIndex);
                var maximumViewportTop = Math.Max(
                    0,
                    logicalLayout.Bottom - renderedRowCount + 1);
                nextViewportTop = Math.Min(
                    _viewportTopRow,
                    maximumViewportTop);
                var viewportBottom =
                    nextViewportTop + renderedRowCount - 1;
                if (_viewportNeedsRecentering ||
                    caret.Top < nextViewportTop ||
                    caret.Top > viewportBottom)
                {
                    nextViewportTop = Math.Clamp(
                        caret.Top - (renderedRowCount / 2),
                        0,
                        maximumViewportTop);
                }
            }

            var viewportChanged =
                nextViewportTop != _viewportTopRow;
            _viewportTopRow = nextViewportTop;
            _viewportNeedsRecentering = false;

            var rows = (_viewportTopRow, renderedRowCount, _origin.Top);
            if (!ReferenceEquals(_mappedLogicalLayout, logicalLayout) ||
                _mappedLayout is null ||
                _mappedRows != rows)
            {
                _mappedLogicalLayout = logicalLayout;
                _mappedRows = rows;
                _mappedLayout = logicalLayout.MapRows(
                    _viewportTopRow,
                    renderedRowCount,
                    _origin.Top,
                    showViewportHint: !_placeholderVisible && !_endingLine);
            }

            var renderedLayout = _mappedLayout;
            _ = renderedLayout.GetCursor(caretIndex);
            return new PreparedLayout(
                renderedLayout,
                viewportChanged);
        }

        private void ReserveRowsForLayout(LogicalTextLayout layout)
        {
            var rowsPastBottom = Math.Max(
                0,
                _origin.Top + layout.Bottom -
                _geometry.BufferHeight + 1);
            var rows = Math.Min(
                rowsPastBottom,
                Math.Min(_origin.Top, _expectedCursor.Top));
            if (rows <= 0)
            {
                return;
            }

            ReserveRows(rows);
            _origin = _origin with { Top = _origin.Top - rows };
            ValidateOrigin();
        }

        private void ReserveRows(int rows)
        {
            var reserved = _driver.ReserveRows(rows);
            if (reserved is not { IsValid: true })
            {
                throw new InteractiveConsoleUnavailableException();
            }

            var nextGeometry = reserved.Value;
            var expectedCursor = _expectedCursor with
            {
                Top = _expectedCursor.Top - rows,
            };
            if (nextGeometry.BufferWidth != _geometry.BufferWidth ||
                nextGeometry.BufferHeight != _geometry.BufferHeight ||
                nextGeometry.CursorLeft != expectedCursor.Left ||
                nextGeometry.CursorTop != expectedCursor.Top)
            {
                throw new InteractiveConsoleUnavailableException();
            }

            ShiftRenderedRows(-rows);
            _expectedCursor = expectedCursor;
            _geometry = nextGeometry;
        }

        private void ClearRenderedCells() =>
            ClearCells(_renderedCells);

        private void ClearCells(IEnumerable<ScreenPosition> cells)
        {
            foreach (var row in cells
                         .Where(position =>
                             position.Top >= 0 &&
                             position.Top < _geometry.BufferHeight &&
                             position.Left >= 0 &&
                             position.Left < _geometry.BufferWidth)
                         .GroupBy(position => position.Top)
                         .OrderBy(group => group.Key))
            {
                var columns = row
                    .Select(position => position.Left)
                    .Distinct()
                    .Order()
                    .ToArray();
                for (var index = 0; index < columns.Length;)
                {
                    var start = columns[index];
                    var end = start;
                    while (++index < columns.Length &&
                           columns[index] == end + 1)
                    {
                        end = columns[index];
                    }

                    SetCursor(new ScreenPosition(start, row.Key));
                    WritePlain(new string(' ', end - start + 1));
                }
            }
        }

        private void ShiftRenderedRows(int delta)
        {
            _renderedCells = ShiftRows(_renderedCells, delta);
            if (_renderedLayout is not null)
            {
                _renderedLayout = _renderedLayout.ShiftRows(delta);
            }
        }

        private void EnsureLayoutFits(TextLayout layout)
        {
            if (layout.Top < 0 ||
                layout.Bottom >= _geometry.BufferHeight)
            {
                throw new InteractiveConsoleUnavailableException();
            }
        }

        private void ValidateOrigin()
        {
            if (_origin.Left < 0 ||
                _origin.Left >= _geometry.BufferWidth ||
                _origin.Top < 0 ||
                _origin.Top >= _geometry.BufferHeight)
            {
                throw new InteractiveConsoleUnavailableException();
            }
        }

        private void SetCursor(ScreenPosition position)
        {
            if (!_geometry.ContainsBufferPosition(position.Left, position.Top))
            {
                throw new InteractiveConsoleUnavailableException();
            }

            if (!_geometry.Contains(position.Left, position.Top))
            {
                SetAbsoluteCursor(position);
                return;
            }

            var viewportPosition = new ScreenPosition(
                position.Left - _geometry.WindowLeft,
                position.Top - _geometry.WindowTop);
            try
            {
                _console.Cursor.SetPosition(
                    viewportPosition.Left + 1,
                    viewportPosition.Top + 1);
                _expectedCursor = position;
            }
            catch (IOException exception)
            {
                throw new InteractiveConsoleUnavailableException(exception);
            }
            catch (InvalidOperationException exception)
            {
                throw new InteractiveConsoleUnavailableException(exception);
            }
            catch (ArgumentOutOfRangeException exception)
            {
                throw new InteractiveConsoleUnavailableException(exception);
            }
            catch (PlatformNotSupportedException exception)
            {
                throw new InteractiveConsoleUnavailableException(exception);
            }
        }

        private void SetAbsoluteCursor(ScreenPosition position)
        {
            ConsoleInputGeometry? current;
            try
            {
                current = _driver.SetCursorPosition(position.Left, position.Top);
            }
            catch (IOException exception)
            {
                throw new InteractiveConsoleUnavailableException(exception);
            }
            catch (InvalidOperationException exception)
            {
                throw new InteractiveConsoleUnavailableException(exception);
            }
            catch (ArgumentOutOfRangeException exception)
            {
                throw new InteractiveConsoleUnavailableException(exception);
            }
            catch (PlatformNotSupportedException exception)
            {
                throw new InteractiveConsoleUnavailableException(exception);
            }

            if (current is not { IsValid: true })
            {
                throw new InteractiveConsoleUnavailableException();
            }

            var nextGeometry = current.Value;
            if (nextGeometry.BufferWidth != _geometry.BufferWidth ||
                nextGeometry.BufferHeight != _geometry.BufferHeight ||
                nextGeometry.CursorLeft != position.Left ||
                nextGeometry.CursorTop != position.Top ||
                !nextGeometry.Contains(position.Left, position.Top))
            {
                throw new InteractiveConsoleUnavailableException();
            }

            _geometry = nextGeometry;
            _expectedCursor = position;
        }

        private void WriteDim(string text, int cellWidth)
        {
            var profileWidth = _console.Profile.Width;
            try
            {
                // Spectre measures emoji sequences by component and can crop
                // a grapheme that the terminal renders in two cells.
                var renderWidth = text.Length <= int.MaxValue / 2
                    ? text.Length * 2
                    : int.MaxValue;
                _console.Profile.Width = Math.Max(profileWidth, renderWidth);
                _console.Markup(
                    $"[{ChatInputUx.DimHex}]{Markup.Escape(text)}[/]");
                ReconcileGeometryAfterWrite(cellWidth);
            }
            catch (IOException exception)
            {
                throw new InteractiveConsoleUnavailableException(exception);
            }
            finally
            {
                _console.Profile.Width = profileWidth;
            }
        }

        private void WritePlain(string text)
        {
            try
            {
                _console.Write(text);
                ReconcileGeometryAfterWrite(text.Length);
            }
            catch (IOException exception)
            {
                throw new InteractiveConsoleUnavailableException(exception);
            }
        }

        private void ReconcileGeometryAfterWrite(int cellWidth)
        {
            _expectedCursor = Advance(
                _expectedCursor,
                cellWidth,
                _geometry.BufferWidth);
            if (_geometry.Contains(
                    _expectedCursor.Left,
                    _expectedCursor.Top))
            {
                return;
            }

            var current = _driver.GetConsoleGeometry();
            if (current is not { IsValid: true })
            {
                throw new InteractiveConsoleUnavailableException();
            }

            var nextGeometry = current.Value;
            if (nextGeometry.BufferWidth != _geometry.BufferWidth ||
                nextGeometry.BufferHeight != _geometry.BufferHeight ||
                nextGeometry.CursorLeft != _expectedCursor.Left ||
                nextGeometry.CursorTop != _expectedCursor.Top ||
                !nextGeometry.Contains(
                    _expectedCursor.Left,
                    _expectedCursor.Top))
            {
                throw new InteractiveConsoleUnavailableException();
            }

            _geometry = nextGeometry;
        }

        private static HashSet<ScreenPosition> ShiftRows(
            IEnumerable<ScreenPosition> positions,
            int delta) =>
            positions
                .Select(position => position with { Top = position.Top + delta })
                .Where(position => position.Top >= 0)
                .ToHashSet();

        private static int CountUnchangedPrefix(
            TextLayout previous,
            TextLayout current)
        {
            var count = Math.Min(
                previous.Tokens.Count,
                current.Tokens.Count);
            var index = 0;
            while (index < count &&
                   previous.Tokens[index] == current.Tokens[index])
            {
                index++;
            }

            return index;
        }

        private static LogicalTextLayout CreateLayout(
            StringBuilder text,
            ScreenPosition origin,
            int width,
            List<int>? starts = null) =>
            new(
                text,
                origin.Left,
                width,
                starts ?? StringInfo.ParseCombiningCharacters(text.ToString()).ToList());

        private static SanitizedInsertion RemoveStandaloneZeroWidthElements(
            string text,
            int insertionEnd)
        {
            var sanitized = new StringBuilder(text.Length);
            var endpoint = 0;
            var starts = StringInfo.ParseCombiningCharacters(text);
            for (var index = 0; index < starts.Length; index++)
            {
                var elementStart = starts[index];
                var elementEnd = index + 1 < starts.Length ? starts[index + 1] : text.Length;
                var element = text[elementStart..elementEnd];
                if (GetTextElementCellWidth(element) == 0)
                {
                    continue;
                }

                var sanitizedElementStart = sanitized.Length;
                sanitized.Append(element);
                if (insertionEnd >= elementEnd)
                {
                    endpoint = sanitized.Length;
                }
                else if (insertionEnd > elementStart)
                {
                    endpoint = sanitizedElementStart + insertionEnd - elementStart;
                }
            }

            return new SanitizedInsertion(sanitized.ToString(), endpoint);
        }

        private static int GetTextElementCellWidth(string element) =>
            IsEmojiTextElement(element)
                ? 2
                : new Segment(element).CellCount();

        private static bool IsEmojiTextElement(string element)
        {
            var runeCount = 0;
            var regionalIndicatorCount = 0;
            var hasEmojiBase = false;
            var hasJoiner = false;
            var hasVariationSelector16 = false;
            var hasEmojiModifier = false;
            var hasKeycap = false;
            Rune firstRune = default;

            foreach (var rune in element.EnumerateRunes())
            {
                if (runeCount++ == 0)
                {
                    firstRune = rune;
                }

                if (IsRegionalIndicator(rune))
                {
                    regionalIndicatorCount++;
                    continue;
                }

                if (IsEmojiModifier(rune))
                {
                    hasEmojiModifier = true;
                    continue;
                }

                hasJoiner |= rune.Value == 0x200D;
                hasVariationSelector16 |= rune.Value == 0xFE0F;
                hasKeycap |= rune.Value == 0x20E3;
                hasEmojiBase |= IsEmojiBase(rune);
            }

            if (regionalIndicatorCount >= 2 ||
                (hasKeycap && IsKeycapBase(firstRune)))
            {
                return true;
            }

            if (hasEmojiBase &&
                (hasJoiner ||
                 hasVariationSelector16 ||
                 hasEmojiModifier))
            {
                return true;
            }

            return false;
        }

        private static bool IsEmojiBase(Rune rune) =>
            IsSupplementaryEmoji(rune) ||
            rune.Value is 0x00A9 or 0x00AE ||
            rune.Value is >= 0x203C and <= 0x3299;

        private static bool IsSupplementaryEmoji(Rune rune) =>
            rune.Value is >= 0x1F000 and <= 0x1FAFF;

        private static bool IsRegionalIndicator(Rune rune) =>
            rune.Value is >= 0x1F1E6 and <= 0x1F1FF;

        private static bool IsEmojiModifier(Rune rune) =>
            rune.Value is >= 0x1F3FB and <= 0x1F3FF;

        private static bool IsKeycapBase(Rune rune) =>
            rune.Value is (>= '0' and <= '9') or '#' or '*';

        private static void AddCells(
            ISet<ScreenPosition> cells,
            ScreenPosition start,
            int count)
        {
            for (var cell = 0; cell < count; cell++)
            {
                cells.Add(start with { Left = start.Left + cell });
            }
        }

        private static ScreenPosition Advance(
            ScreenPosition position,
            int cellWidth,
            int width)
        {
            if (cellWidth == 0)
            {
                return position;
            }

            var nextLeft = position.Left + cellWidth;
            return nextLeft == width
                ? new ScreenPosition(0, position.Top + 1)
                : position with { Left = nextLeft };
        }

        private static int PreviousTextElementIndex(List<int> starts, int index)
        {
            var found = starts.BinarySearch(index);
            var previous = found >= 0 ? found - 1 : ~found - 1;
            return previous >= 0 ? starts[previous] : 0;
        }

        private static int NextTextElementIndex(List<int> starts, int index, int length)
        {
            var found = starts.BinarySearch(index);
            var next = found >= 0 ? found + 1 : ~found;
            return next < starts.Count ? starts[next] : length;
        }

        private static int RemapEditEndpoint(
            List<int> starts,
            int endpoint,
            int length)
        {
            var found = starts.BinarySearch(endpoint);
            if (found >= 0)
            {
                return starts[found];
            }

            // Editing can merge neighboring elements across the endpoint.
            // Preserve right affinity by moving after the merged element.
            var next = ~found;
            return next < starts.Count ? starts[next] : length;
        }

        private static int CountNonAsciiCharacters(string text)
        {
            var count = 0;
            foreach (var character in text)
            {
                if (character is < ' ' or > '~')
                {
                    count++;
                }
            }

            return count;
        }

        private static int CountNonAsciiCharacters(
            StringBuilder text,
            int start,
            int length)
        {
            var count = 0;
            var end = start + length;
            for (var index = start; index < end; index++)
            {
                if (text[index] is < ' ' or > '~')
                {
                    count++;
                }
            }

            return count;
        }

        private readonly record struct ScreenPosition(int Left, int Top);

        private readonly record struct LayoutToken(
            string Text,
            ScreenPosition Position,
            int CellWidth);

        private readonly record struct SanitizedInsertion(
            string Text,
            int Endpoint);

        private readonly record struct PreparedLayout(
            TextLayout Layout,
            bool ViewportChanged);

        private sealed class LogicalTextLayout
        {
            private readonly StringBuilder _text;
            private readonly List<int> _starts;
            private readonly List<int> _widths;
            private readonly List<LogicalRow> _rows;

            public LogicalTextLayout(
                StringBuilder text,
                int originLeft,
                int width,
                List<int> starts)
            {
                _text = text;
                _starts = starts;
                _widths = new List<int>(starts.Count);
                _rows = [new LogicalRow(0, 0, originLeft)];
                Width = width;
                OriginLeft = originLeft;
                var position = new ScreenPosition(originLeft, 0);
                for (var index = 0; index < starts.Count; index++)
                {
                    var start = starts[index];
                    var end = index + 1 < starts.Count ? starts[index + 1] : text.Length;
                    var cellWidth = end - start == 1 && text[start] is >= ' ' and <= '~'
                        ? 1
                        : GetTextElementCellWidth(text.ToString(start, end - start));
                    _widths.Add(cellWidth);
                    position = AppendRows(position, index, cellWidth);
                }
            }

            public int Width { get; }
            public int OriginLeft { get; }
            public int Bottom => _rows.Count - 1;

            public ScreenPosition GetCursor(int textIndex)
            {
                var boundary = textIndex == _text.Length
                    ? _starts.Count
                    : _starts.BinarySearch(textIndex);
                if (boundary < 0)
                {
                    throw new InvalidOperationException(
                        "The caret is not on a text-element boundary.");
                }

                var lower = 0;
                var upper = _rows.Count;
                while (lower < upper)
                {
                    var middle = lower + ((upper - lower) / 2);
                    if (_rows[middle].FirstCursor <= boundary)
                    {
                        lower = middle + 1;
                    }
                    else
                    {
                        upper = middle;
                    }
                }

                var rowIndex = lower - 1;
                var row = _rows[rowIndex];
                var left = row.CursorLeft;
                for (var index = row.FirstCursor; index < boundary; index++)
                {
                    left += _widths[index];
                }

                return new ScreenPosition(left, rowIndex);
            }

            public TextLayout MapRows(
                int logicalTop,
                int rowCount,
                int physicalTop,
                bool showViewportHint)
            {
                var bottom = (int)Math.Min(_rows.Count, (long)logicalTop + rowCount);
                var firstElement = _rows[logicalTop].FirstElement;
                // A wide element on the next row can leave padding on the last
                // visible row, so include one lookahead element.
                var lastElement = bottom < _rows.Count
                    ? Math.Min(_starts.Count, _rows[bottom].FirstElement + 1)
                    : _starts.Count;
                var tokens = new List<LayoutToken>();
                var cells = new HashSet<ScreenPosition>();
                var cursors = new Dictionary<int, ScreenPosition>();
                var firstTextIndex = firstElement < _starts.Count
                    ? _starts[firstElement]
                    : _text.Length;
                var position = GetCursor(firstTextIndex);
                AddCursor(firstTextIndex, position);
                for (var index = firstElement; index < lastElement; index++)
                {
                    var cellWidth = _widths[index];
                    if (cellWidth > 0 &&
                        position.Left > 0 &&
                        cellWidth > Width - position.Left)
                    {
                        var paddingWidth = Width - position.Left;
                        AddToken(new string(' ', paddingWidth), position, paddingWidth);
                        position = new ScreenPosition(0, position.Top + 1);
                    }

                    var start = _starts[index];
                    var end = index + 1 < _starts.Count ? _starts[index + 1] : _text.Length;
                    if (position.Top >= logicalTop && position.Top < bottom)
                    {
                        AddToken(_text.ToString(start, end - start), position, cellWidth);
                    }

                    position = Advance(position, cellWidth, Width);
                    AddCursor(end, position);
                }

                var hasViewportHint = showViewportHint && rowCount < _rows.Count && Width > 1;
                if (hasViewportHint)
                {
                    var hint = logicalTop == 0
                        ? "v more below | Home/End"
                        : bottom < _rows.Count
                            ? "^v more above/below | Home/End"
                            : "^ more above | Home/End";
                    // The wrap-guard row can hold a hint, but its final cell
                    // must stay unused to avoid scrolling the input buffer.
                    hint = hint[..Math.Min(hint.Length, Width - 1)];
                    var hintPosition = new ScreenPosition(0, physicalTop + rowCount);
                    // Keep unchanged hints in the differential prefix during tail edits.
                    tokens.Insert(0, new LayoutToken(hint, hintPosition, hint.Length));
                    AddCells(cells, hintPosition, hint.Length);
                }

                return new TextLayout(tokens, cells, cursors, hasViewportHint);

                void AddToken(string text, ScreenPosition logicalPosition, int cellWidth)
                {
                    if (logicalPosition.Top < logicalTop || logicalPosition.Top >= bottom)
                    {
                        return;
                    }

                    var mapped = logicalPosition with
                    {
                        Top = logicalPosition.Top - logicalTop + physicalTop,
                    };
                    tokens.Add(new LayoutToken(text, mapped, cellWidth));
                    AddCells(cells, mapped, cellWidth);
                }

                void AddCursor(int textIndex, ScreenPosition logicalPosition)
                {
                    if (logicalPosition.Top >= logicalTop && logicalPosition.Top < bottom)
                    {
                        cursors[textIndex] = logicalPosition with
                        {
                            Top = logicalPosition.Top - logicalTop + physicalTop,
                        };
                    }
                }
            }

            public void ReplaceTail(int textStart, string replacement)
            {
                var firstElement = textStart == _text.Length
                    ? _starts.Count
                    : _starts.BinarySearch(textStart);
                if (firstElement < 0)
                {
                    throw new InvalidOperationException(
                        "The replacement does not start on a text-element boundary.");
                }

                var position = GetCursor(textStart);
                var replacementStarts =
                    StringInfo.ParseCombiningCharacters(replacement);
                var replacementWidths = new int[replacementStarts.Length];
                for (var index = 0; index < replacementStarts.Length; index++)
                {
                    var start = replacementStarts[index];
                    var end = index + 1 < replacementStarts.Length
                        ? replacementStarts[index + 1]
                        : replacement.Length;
                    var cellWidth =
                        end - start == 1 &&
                        replacement[start] is >= ' ' and <= '~'
                            ? 1
                            : GetTextElementCellWidth(
                                replacement[start..end]);
                    if (cellWidth > Width)
                    {
                        throw new InteractiveConsoleUnavailableException();
                    }

                    replacementWidths[index] = cellWidth;
                }

                _text.Length = textStart;
                if (firstElement < _starts.Count)
                {
                    _starts.RemoveRange(
                        firstElement,
                        _starts.Count - firstElement);
                    _widths.RemoveRange(
                        firstElement,
                        _widths.Count - firstElement);
                }

                while (_rows.Count > 1 &&
                       _rows[^1].FirstCursor > firstElement)
                {
                    _rows.RemoveAt(_rows.Count - 1);
                }

                _text.Append(replacement);
                for (var index = 0; index < replacementStarts.Length; index++)
                {
                    var elementIndex = _starts.Count;
                    _starts.Add(textStart + replacementStarts[index]);
                    _widths.Add(replacementWidths[index]);
                    position = AppendRows(
                        position,
                        elementIndex,
                        replacementWidths[index]);
                }
            }

            private ScreenPosition AppendRows(ScreenPosition position, int index, int cellWidth)
            {
                if (cellWidth > Width)
                {
                    throw new InteractiveConsoleUnavailableException();
                }

                if (cellWidth > 0 &&
                    position.Left > 0 &&
                    cellWidth > Width - position.Left)
                {
                    position = new ScreenPosition(0, position.Top + 1);
                    // The cursor before a padded wide glyph stays on the prior row.
                    _rows.Add(new LogicalRow(index, index + 1, cellWidth % Width));
                }

                var next = Advance(position, cellWidth, Width);
                if (next.Top > position.Top)
                {
                    _rows.Add(new LogicalRow(index + 1, index + 1, 0));
                }

                return next;
            }

            private readonly record struct LogicalRow(
                int FirstElement,
                int FirstCursor,
                int CursorLeft);
        }

        private sealed class TextLayout(
            IReadOnlyList<LayoutToken> tokens,
            IReadOnlySet<ScreenPosition> cells,
            IReadOnlyDictionary<int, ScreenPosition> cursors,
            bool hasViewportHint = false)
        {
            public IReadOnlyList<LayoutToken> Tokens { get; } = tokens;
            public IReadOnlySet<ScreenPosition> Cells { get; } = cells;
            public bool HasViewportHint { get; } = hasViewportHint;
            public int Top { get; } = cursors.Values
                .Concat(tokens.Select(token => token.Position))
                .Concat(cells)
                .Min(position => position.Top);
            public int Bottom { get; } = cursors.Values
                .Concat(tokens.Select(token => token.Position))
                .Concat(cells)
                .Max(position => position.Top);

            public TextLayout ShiftRows(int delta) =>
                new(
                    Tokens
                        .Select(token => token with
                        {
                            Position = token.Position with
                            {
                                Top = token.Position.Top + delta,
                            },
                        })
                        .ToArray(),
                    Cells
                        .Select(position => position with
                        {
                            Top = position.Top + delta,
                        })
                        .ToHashSet(),
                    cursors.ToDictionary(
                        cursor => cursor.Key,
                        cursor => cursor.Value with
                        {
                            Top = cursor.Value.Top + delta,
                        }),
                    HasViewportHint);

            public ScreenPosition GetCursor(int textIndex) =>
                cursors.TryGetValue(textIndex, out var cursor)
                    ? cursor
                    : throw new InvalidOperationException(
                        "The caret is not on a text-element boundary.");
        }
    }
}
