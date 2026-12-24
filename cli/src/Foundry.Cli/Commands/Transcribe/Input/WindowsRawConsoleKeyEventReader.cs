// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Foundry.Cli.Commands.Transcribe.Input;

/// <summary>
/// Windows-only <see cref="IKeyEventReader"/> that reads raw
/// <c>INPUT_RECORD</c>s from the console input handle and translates
/// <c>KEY_EVENT_RECORD</c> entries into <see cref="TranscribeKey"/>s. The
/// raw input path is the only way to surface key-up events on Windows;
/// <see cref="System.Console.ReadKey(bool)"/> swallows them, so
/// press-and-hold cannot be implemented on top of it.
/// </summary>
/// <remarks>
/// <para>
/// Layout matches DESIGN constraints in the existing winmm path: every
/// P/Invoke uses <see cref="LibraryImportAttribute"/> for AOT cleanliness,
/// no callbacks are used, and the reader is constructed lazily — DI
/// resolution does not touch native interop.
/// </para>
/// <para>
/// Tests do NOT call into the real console. The pure <see cref="TryParse"/>
/// helper takes a 20-byte <c>INPUT_RECORD</c> buffer and returns the
/// translated key (if any) so platform-agnostic unit tests can exercise the
/// parser directly.
/// </para>
/// </remarks>
internal sealed partial class WindowsRawConsoleKeyEventReader : IKeyEventReader
{
    // INPUT_RECORD is 20 bytes on every Windows ABI: 2-byte EventType +
    // 2-byte alignment + a fixed-layout union whose KEY_EVENT_RECORD arm is
    // 16 bytes (bKeyDown:4 + wRepeatCount:2 + wVirtualKeyCode:2 +
    // wVirtualScanCode:2 + uChar:2 + dwControlKeyState:4).
    internal const int InputRecordSize = 20;
    private const ushort KEY_EVENT = 0x0001;

    private const int STD_INPUT_HANDLE = -10;
    private const uint ENABLE_PROCESSED_INPUT = 0x0001;
    private const uint ENABLE_LINE_INPUT = 0x0002;
    private const uint ENABLE_ECHO_INPUT = 0x0004;
    private const uint ENABLE_WINDOW_INPUT = 0x0008;

    // VK_SPACE — used for the GetAsyncKeyState auto-repeat filter below.
    private const int VK_SPACE = 0x20;

    private readonly nint _stdin;
    private readonly uint _originalMode;
    private int _disposed;

    private WindowsRawConsoleKeyEventReader(nint stdin, uint originalMode)
    {
        _stdin = stdin;
        _originalMode = originalMode;
    }

    public bool SupportsKeyUp => true;

    /// <summary>
    /// Tries to enable raw console input. Returns <see langword="null"/>
    /// when stdin is redirected, the host isn't a real Win32 console, or
    /// the mode change fails — the caller must then fall back to
    /// <see cref="ConsoleReadKeyEventReader"/>.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static WindowsRawConsoleKeyEventReader? TryCreate()
    {
        if (Console.IsInputRedirected)
        {
            return null;
        }

        var stdin = GetStdHandle(STD_INPUT_HANDLE);
        if (stdin == nint.Zero || stdin == new nint(-1))
        {
            return null;
        }

        if (!GetConsoleMode(stdin, out var original))
        {
            return null;
        }

        // Disable line/echo so we get one INPUT_RECORD per key event; keep
        // ENABLE_PROCESSED_INPUT so Ctrl+C still raises the cancel handler
        // (the recording controller treats it as a global cancel).
        var raw = (original & ~(ENABLE_LINE_INPUT | ENABLE_ECHO_INPUT))
                  | ENABLE_PROCESSED_INPUT
                  | ENABLE_WINDOW_INPUT;
        if (!SetConsoleMode(stdin, raw))
        {
            return null;
        }

        return new WindowsRawConsoleKeyEventReader(stdin, original);
    }

    /// <summary>
    /// Restore the original console mode. Idempotent — safe to call from a
    /// finally block even when <see cref="ReadAsync"/> never ran.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public void Restore()
    {
        SetConsoleMode(_stdin, _originalMode);
    }

    [SupportedOSPlatform("windows")]
    public async Task<TranscribeKey> ReadAsync(CancellationToken cancellationToken)
    {
        // ReadConsoleInput is not interruptible. Cancel the wait so Ctrl+C
        // can end the session even when no input record wakes the worker.
        cancellationToken.ThrowIfCancellationRequested();
        return await Task.Run(() =>
        {
            var buffer = new byte[InputRecordSize];
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!ReadOneRecord(buffer))
                {
                    return TranscribeKey.Eof;
                }

                if (TryParse(buffer, out var key))
                {
                    // Filter keyboard auto-repeat "ghost" Space events. Modern
                    // Windows terminals (Windows Terminal in particular) deliver
                    // auto-repeat as alternating Space-down / Space-up events at
                    // ~30 Hz while the key is held — the parser surfaces every
                    // one, which would make the controller flap between Idle and
                    // Recording many times per second. Cross-check the OS's
                    // current physical key state via GetAsyncKeyState: only honour
                    // a Space-up when the key really is released, and only honour
                    // a Space-down when the key really is pressed. Non-Space
                    // events bypass the check.
                    if (key.Kind == TranscribeKeyKind.SpaceUp && IsSpacePhysicallyDown())
                    {
                        continue;
                    }
                    if (key.Kind == TranscribeKeyKind.SpaceDown && !IsSpacePhysicallyDown())
                    {
                        continue;
                    }
                    return key;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return TranscribeKey.Eof;
        }, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool ReadOneRecord(byte[] buffer)
    {
        unsafe
        {
            fixed (byte* p = buffer)
            {
                if (!ReadConsoleInputW(_stdin, (nint)p, 1, out var read))
                {
                    return false;
                }
                return read == 1;
            }
        }
    }

    /// <summary>
    /// Pure parser exposed for unit tests. Decodes one 20-byte
    /// <c>INPUT_RECORD</c> into a <see cref="TranscribeKey"/>. Returns
    /// <see langword="false"/> for non-key events (mouse / window / focus)
    /// so the reader loop transparently keeps polling.
    /// </summary>
    internal static bool TryParse(ReadOnlySpan<byte> record, out TranscribeKey key)
    {
        key = default;
        if (record.Length < InputRecordSize)
        {
            return false;
        }

        var eventType = (ushort)(record[0] | (record[1] << 8));
        if (eventType != KEY_EVENT)
        {
            return false;
        }

        // KEY_EVENT_RECORD starts at offset 4 (2-byte EventType + 2 alignment).
        // bKeyDown is a 4-byte BOOL — non-zero means down.
        var bKeyDown = record[4] != 0 || record[5] != 0 || record[6] != 0 || record[7] != 0;
        // wVirtualKeyCode at offset 10.
        var vk = (ushort)(record[10] | (record[11] << 8));
        // uChar (UNICODE_CHAR) at offset 14.
        var ch = (char)(record[14] | (record[15] << 8));

        // Space (VK_SPACE = 0x20). We surface BOTH down and up so the
        // controller can implement true press-and-hold.
        if (vk == 0x20)
        {
            key = bKeyDown ? TranscribeKey.SpaceDown : TranscribeKey.SpaceUp;
            return true;
        }

        // Every other event we care about is a key-down; suppress key-up
        // for non-Space keys to keep the controller simple.
        if (!bKeyDown)
        {
            return false;
        }

        switch (vk)
        {
            case 0x0D: // VK_RETURN
                key = TranscribeKey.Enter;
                return true;
            case 0x08: // VK_BACK
                key = TranscribeKey.Backspace;
                return true;
            case 0x1B: // VK_ESCAPE
                key = TranscribeKey.Escape;
                return true;
        }

        // Ctrl+C — VK 0x43 with Ctrl down. dwControlKeyState at offset 16.
        var ctrlState = (uint)(record[16] | (record[17] << 8) | (record[18] << 16) | (record[19] << 24));
        const uint LEFT_CTRL = 0x0008;
        const uint RIGHT_CTRL = 0x0004;
        var ctrlHeld = (ctrlState & (LEFT_CTRL | RIGHT_CTRL)) != 0;
        if (ctrlHeld && (vk == 0x43 || vk == 0x44))
        {
            key = TranscribeKey.Cancel;
            return true;
        }

        if (ch != '\0' && !char.IsControl(ch))
        {
            key = TranscribeKey.Char(ch);
            return true;
        }

        return false;
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return ValueTask.CompletedTask;
        }
        if (OperatingSystem.IsWindows())
        {
            Restore();
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Returns true when VK_SPACE is currently in the physically-pressed state
    /// according to the OS, regardless of what's queued in the console input
    /// stream. Used to suppress keyboard auto-repeat ghost events delivered by
    /// modern Windows terminals (Windows Terminal alternates Space-down/up at
    /// the auto-repeat rate while the key is held).
    /// </summary>
    private static bool IsSpacePhysicallyDown()
    {
        // GetAsyncKeyState's high bit is set when the key is currently down.
        var state = GetAsyncKeyState(VK_SPACE);
        return (state & 0x8000) != 0;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GetStdHandle(int nStdHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(nint hConsoleHandle, out uint lpMode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleMode(nint hConsoleHandle, uint dwMode);

    [LibraryImport("kernel32.dll", EntryPoint = "ReadConsoleInputW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadConsoleInputW(
        nint hConsoleInput,
        nint lpBuffer,
        uint nLength,
        out uint lpNumberOfEventsRead);

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int vKey);
}
