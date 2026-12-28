// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Platform;

namespace Foundry.Cli.Commands.Chat.Input;

/// <summary>
/// Tiny abstraction over console input, clipboard access, geometry, and
/// row reservation. Exists so
/// <see cref="SpectreChatInputReader"/> can drive the per-key input loop
/// from unit tests without a TTY — the production driver delegates to
/// the static <see cref="Console"/> APIs, the test driver replays a
/// scripted sequence of <see cref="ConsoleKeyInfo"/> values.
/// </summary>
internal interface IConsoleInputDriver
{
    /// <summary>
    /// <c>true</c> when stdin is piped or redirected (e.g. CI, scripts).
    /// In that mode we cannot draw a ghost placeholder or react per
    /// keystroke — the reader falls back to <see cref="ReadLine"/>.
    /// </summary>
    bool IsInputRedirected { get; }

    /// <summary>Mirrors <see cref="Console.ReadKey(bool)"/> with intercept=true.</summary>
    ConsoleKeyInfo ReadKey();

    ConsoleKeyInfo ReadKey(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ReadKey();
    }

    /// <summary>
    /// Mirrors <see cref="TextReader.ReadLine()"/> for line-mode fallbacks.
    /// Attached terminals echo the line themselves; redirected input does not.
    /// </summary>
    string? ReadLine();

    /// <summary>Returns Unicode clipboard text when the platform supports it.</summary>
    string? ReadClipboardText();

    /// <summary>Returns a validated snapshot of the current console geometry.</summary>
    ConsoleInputGeometry? GetConsoleGeometry();

    /// <summary>
    /// Moves the cursor to an absolute console-buffer position and returns the
    /// resulting geometry after any viewport movement.
    /// </summary>
    ConsoleInputGeometry? SetCursorPosition(int left, int top);

    /// <summary>
    /// Scrolls the console buffer upward by <paramref name="rows"/> blank rows,
    /// preserves the cursor column, and returns the resulting geometry.
    /// </summary>
    ConsoleInputGeometry? ReserveRows(int rows);
}

internal readonly record struct ConsoleInputGeometry(
    int CursorLeft,
    int CursorTop,
    int BufferWidth,
    int BufferHeight,
    int WindowLeft,
    int WindowTop,
    int WindowWidth,
    int WindowHeight)
{
    public bool IsValid =>
        BufferWidth > 0 &&
        BufferHeight > 0 &&
        WindowWidth > 0 &&
        WindowHeight > 0 &&
        CursorLeft >= 0 &&
        CursorLeft < BufferWidth &&
        CursorTop >= 0 &&
        CursorTop < BufferHeight &&
        WindowLeft >= 0 &&
        WindowLeft < BufferWidth &&
        WindowTop >= 0 &&
        WindowTop < BufferHeight &&
        WindowWidth <= BufferWidth - WindowLeft &&
        WindowHeight <= BufferHeight - WindowTop &&
        Contains(CursorLeft, CursorTop);

    public bool Contains(int left, int top) =>
        left >= WindowLeft &&
        left < WindowLeft + WindowWidth &&
        top >= WindowTop &&
        top < WindowTop + WindowHeight;

    public bool ContainsBufferPosition(int left, int top) =>
        left >= 0 &&
        left < BufferWidth &&
        top >= 0 &&
        top < BufferHeight;
}

internal sealed class InteractiveConsoleUnavailableException : InvalidOperationException
{
    public InteractiveConsoleUnavailableException(Exception? innerException = null)
        : base(
            "Interactive console input became unavailable after editing began; " +
            "the current input was not submitted.",
            innerException)
    {
    }
}

/// <summary>
/// Production driver. Pulls every value straight from the real
/// <see cref="Console"/> APIs.
/// </summary>
internal sealed class SystemConsoleInputDriver : IConsoleInputDriver
{
    public static readonly SystemConsoleInputDriver Instance = new();

    public bool IsInputRedirected => Console.IsInputRedirected;

    public ConsoleKeyInfo ReadKey() => Console.ReadKey(intercept: true);

    public ConsoleKeyInfo ReadKey(CancellationToken cancellationToken)
    {
        while (!Console.KeyAvailable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            cancellationToken.WaitHandle.WaitOne(25);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return ReadKey();
    }

    public string? ReadLine() => Console.In.ReadLine();

    public string? ReadClipboardText() => PlatformServiceFactory.Create().ReadClipboardText();

    public ConsoleInputGeometry? SetCursorPosition(int left, int top)
    {
        Console.SetCursorPosition(left, top);
        return GetConsoleGeometry();
    }

    public ConsoleInputGeometry? ReserveRows(int rows)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);

        var before = GetConsoleGeometry();
        if (before is not { IsValid: true } ||
            rows > before.Value.CursorTop)
        {
            return null;
        }

        try
        {
            for (var row = 0; row < rows; row++)
            {
                Console.SetCursorPosition(0, before.Value.BufferHeight - 1);
                Console.WriteLine();
            }

            Console.SetCursorPosition(
                before.Value.CursorLeft,
                before.Value.CursorTop - rows);
            return GetConsoleGeometry();
        }
        catch (IOException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }
    }

    public ConsoleInputGeometry? GetConsoleGeometry()
    {
        try
        {
            var bufferWidth = Console.BufferWidth;
            var bufferHeight = Console.BufferHeight;
            var windowLeft = Console.WindowLeft;
            var windowTop = Console.WindowTop;
            var windowWidth = Console.WindowWidth;
            var windowHeight = Console.WindowHeight;
            var cursor = Console.GetCursorPosition();

            if (Console.BufferWidth != bufferWidth ||
                Console.BufferHeight != bufferHeight ||
                Console.WindowLeft != windowLeft ||
                Console.WindowTop != windowTop ||
                Console.WindowWidth != windowWidth ||
                Console.WindowHeight != windowHeight)
            {
                return null;
            }

            var geometry = new ConsoleInputGeometry(
                cursor.Left,
                cursor.Top,
                bufferWidth,
                bufferHeight,
                windowLeft,
                windowTop,
                windowWidth,
                windowHeight);
            return geometry.IsValid
                ? geometry
                : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }
    }
}
