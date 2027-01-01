// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Transcribe.Input;

namespace Foundry.Cli.Tests.Commands.Transcribe.Input;

[Trait("Category", "Unit")]
public class WindowsRawConsoleKeyEventReaderTests
{
    [Fact]
    public void TryParse_ShortBuffer_ReturnsFalse()
    {
        var buf = new byte[5];
        Assert.False(WindowsRawConsoleKeyEventReader.TryParse(buf, out _));
    }

    [Fact]
    public void TryParse_NonKeyEvent_ReturnsFalse()
    {
        var record = MakeRecord(eventType: 0x0002, bKeyDown: true, vk: 0x20, ch: ' ');
        Assert.False(WindowsRawConsoleKeyEventReader.TryParse(record, out _));
    }

    [Fact]
    public void TryParse_SpaceDown_YieldsSpaceDown()
    {
        var record = MakeRecord(eventType: 0x0001, bKeyDown: true, vk: 0x20, ch: ' ');
        Assert.True(WindowsRawConsoleKeyEventReader.TryParse(record, out var key));
        Assert.Equal(TranscribeKeyKind.SpaceDown, key.Kind);
    }

    [Fact]
    public void TryParse_SpaceUp_YieldsSpaceUp()
    {
        var record = MakeRecord(eventType: 0x0001, bKeyDown: false, vk: 0x20, ch: ' ');
        Assert.True(WindowsRawConsoleKeyEventReader.TryParse(record, out var key));
        Assert.Equal(TranscribeKeyKind.SpaceUp, key.Kind);
    }

    [Fact]
    public void TryParse_EnterDown_YieldsEnter()
    {
        var record = MakeRecord(eventType: 0x0001, bKeyDown: true, vk: 0x0D, ch: '\r');
        Assert.True(WindowsRawConsoleKeyEventReader.TryParse(record, out var key));
        Assert.Equal(TranscribeKeyKind.Enter, key.Kind);
    }

    [Fact]
    public void TryParse_EscapeDown_YieldsEscape()
    {
        var record = MakeRecord(eventType: 0x0001, bKeyDown: true, vk: 0x1B, ch: (char)0x1B);
        Assert.True(WindowsRawConsoleKeyEventReader.TryParse(record, out var key));
        Assert.Equal(TranscribeKeyKind.Escape, key.Kind);
    }

    [Fact]
    public void TryParse_BackspaceDown_YieldsBackspace()
    {
        var record = MakeRecord(eventType: 0x0001, bKeyDown: true, vk: 0x08, ch: '\b');
        Assert.True(WindowsRawConsoleKeyEventReader.TryParse(record, out var key));
        Assert.Equal(TranscribeKeyKind.Backspace, key.Kind);
    }

    [Fact]
    public void TryParse_CtrlC_YieldsCancel()
    {
        // VK_C with LEFT_CTRL set
        var record = MakeRecord(eventType: 0x0001, bKeyDown: true, vk: 0x43, ch: '\x03', controlState: 0x0008);
        Assert.True(WindowsRawConsoleKeyEventReader.TryParse(record, out var key));
        Assert.Equal(TranscribeKeyKind.Cancel, key.Kind);
    }

    [Fact]
    public void TryParse_PrintableChar_YieldsChar()
    {
        var record = MakeRecord(eventType: 0x0001, bKeyDown: true, vk: 0x2F /* slash */, ch: '/');
        Assert.True(WindowsRawConsoleKeyEventReader.TryParse(record, out var key));
        Assert.Equal(TranscribeKeyKind.Char, key.Kind);
        Assert.Equal('/', key.KeyChar);
    }

    [Fact]
    public void TryParse_NonSpaceKeyUp_ReturnsFalse()
    {
        // Enter key-up — we deliberately suppress every non-Space key-up.
        var record = MakeRecord(eventType: 0x0001, bKeyDown: false, vk: 0x0D, ch: '\r');
        Assert.False(WindowsRawConsoleKeyEventReader.TryParse(record, out _));
    }

    /// <summary>
    /// Builds a 20-byte INPUT_RECORD with a KEY_EVENT_RECORD payload. Layout:
    /// EventType(2) + align(2) + bKeyDown(4) + wRepeatCount(2) +
    /// wVirtualKeyCode(2) + wVirtualScanCode(2) + uChar(2) + dwControlKeyState(4).
    /// </summary>
    private static byte[] MakeRecord(
        ushort eventType, bool bKeyDown, ushort vk, char ch,
        uint controlState = 0)
    {
        var buf = new byte[WindowsRawConsoleKeyEventReader.InputRecordSize];
        buf[0] = (byte)(eventType & 0xFF);
        buf[1] = (byte)(eventType >> 8);
        // alignment padding bytes 2-3 stay zero
        buf[4] = (byte)(bKeyDown ? 1 : 0);
        // bKeyDown is 4 bytes; rest stay zero
        // wRepeatCount at offset 8 stays zero
        buf[10] = (byte)(vk & 0xFF);
        buf[11] = (byte)(vk >> 8);
        // wVirtualScanCode at offset 12 stays zero
        buf[14] = (byte)(ch & 0xFF);
        buf[15] = (byte)((ch >> 8) & 0xFF);
        buf[16] = (byte)(controlState & 0xFF);
        buf[17] = (byte)((controlState >> 8) & 0xFF);
        buf[18] = (byte)((controlState >> 16) & 0xFF);
        buf[19] = (byte)((controlState >> 24) & 0xFF);
        return buf;
    }
}
