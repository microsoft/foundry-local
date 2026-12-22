// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Transcribe.Input;

namespace Foundry.Cli.Tests.Commands.Transcribe.Input;

/// <summary>
/// Unit tests for the macOS press-and-hold reader. The state machine is
/// fully deterministic given an injected clock and an injected key
/// source, so these tests never touch a real terminal.
/// </summary>
[Trait("Category", "Unit")]
public class AutorepeatKeyEventReaderTests
{
    [Fact]
    public async Task SupportsKeyUp_IsTrue()
    {
        await using var reader = NewReader(new TestClock(), new TestKeyboardSource());
        Assert.True(reader.SupportsKeyUp);
    }

    [Fact]
    public async Task FirstSpace_EmitsSpaceDownImmediately()
    {
        var clock = new TestClock();
        var src = new TestKeyboardSource();
        await using var reader = NewReader(clock, src);
        src.Enqueue(Key(' ', ConsoleKey.Spacebar));

        var key = await reader.ReadAsync(default);

        Assert.Equal(TranscribeKeyKind.SpaceDown, key.Kind);
    }

    [Fact]
    public async Task SpaceThenSilence_EmitsSpaceUpAfterUnconfirmedThreshold()
    {
        var clock = new TestClock();
        var src = new TestKeyboardSource();
        // Use tight thresholds so the test runs without burning iterations.
        await using var reader = NewReader(
            clock, src,
            silenceWithoutConfirmedMs: 100,
            silenceWithConfirmedMs: 50);
        src.Enqueue(Key(' ', ConsoleKey.Spacebar));

        var down = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.SpaceDown, down.Kind);

        // Advance the clock 20 ms per empty-poll until the silence
        // threshold (100 ms) is exceeded.
        src.OnPollEmpty = () => clock.Advance(TimeSpan.FromMilliseconds(20));
        var up = await reader.ReadAsync(default);

        Assert.Equal(TranscribeKeyKind.SpaceUp, up.Kind);
    }

    [Fact]
    public async Task AutorepeatedSpaces_StillEmitSpaceDownButDoNotPreventSpaceUp()
    {
        var clock = new TestClock();
        var src = new TestKeyboardSource();
        await using var reader = NewReader(
            clock, src,
            silenceWithoutConfirmedMs: 100,
            silenceWithConfirmedMs: 50);

        // The first Space and one autorepeat Space — both should surface
        // as SpaceDown events (the controller is idempotent, and we must
        // not suppress them or typed double-spaces inside slash commands
        // would silently drop characters).
        src.Enqueue(Key(' ', ConsoleKey.Spacebar));
        src.Enqueue(Key(' ', ConsoleKey.Spacebar));

        var first = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.SpaceDown, first.Kind);

        // The second Space arrives within the autorepeat-interval window
        // (clock not advanced), so the reader confirms autorepeat AND
        // emits another SpaceDown.
        var second = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.SpaceDown, second.Kind);

        // Silence after autorepeat is observed should trip the snappy
        // (confirmed) threshold of 50 ms.
        src.OnPollEmpty = () => clock.Advance(TimeSpan.FromMilliseconds(10));
        var up = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.SpaceUp, up.Kind);
    }

    [Fact]
    public async Task NonSpaceDuringHold_EmitsSpaceUpThenBuffersKey()
    {
        var clock = new TestClock();
        var src = new TestKeyboardSource();
        await using var reader = NewReader(clock, src);
        src.Enqueue(Key(' ', ConsoleKey.Spacebar));
        src.Enqueue(Key('a', ConsoleKey.A));

        var down = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.SpaceDown, down.Kind);

        // The 'a' arrives while we believe Space is still held. The
        // reader emits SpaceUp first so the controller cleanly stops
        // any in-flight recording, then surfaces the typed key on the
        // next call.
        var up = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.SpaceUp, up.Kind);

        var ch = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.Char, ch.Kind);
        Assert.Equal('a', ch.KeyChar);
    }

    [Fact]
    public async Task EscapeDuringHold_BypassesSpaceUpAndCancels()
    {
        var clock = new TestClock();
        var src = new TestKeyboardSource();
        await using var reader = NewReader(clock, src);
        src.Enqueue(Key(' ', ConsoleKey.Spacebar));
        src.Enqueue(Key((char)0x1B, ConsoleKey.Escape));

        var down = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.SpaceDown, down.Kind);

        // Escape during a hold must be delivered directly — emitting
        // SpaceUp first would let the controller commit (StopRecording)
        // before the OnEscape cancel runs, losing the user's intent.
        var esc = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.Escape, esc.Kind);
    }

    [Fact]
    public async Task CtrlCDuringHold_BypassesSpaceUpAndCancels()
    {
        var clock = new TestClock();
        var src = new TestKeyboardSource();
        await using var reader = NewReader(clock, src);
        src.Enqueue(Key(' ', ConsoleKey.Spacebar));
        src.Enqueue(new ConsoleKeyInfo(
            keyChar: (char)0x03,
            key: ConsoleKey.C,
            shift: false, alt: false, control: true));

        var down = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.SpaceDown, down.Kind);

        var cancel = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.Cancel, cancel.Kind);
    }

    [Fact]
    public async Task NonSpaceWhileIdle_ReturnsKeyDirectly()
    {
        var clock = new TestClock();
        var src = new TestKeyboardSource();
        await using var reader = NewReader(clock, src);
        src.Enqueue(Key('\r', ConsoleKey.Enter));

        var key = await reader.ReadAsync(default);

        Assert.Equal(TranscribeKeyKind.Enter, key.Kind);
    }

    [Fact]
    public async Task BackspaceWhileIdle_ReturnsBackspace()
    {
        var clock = new TestClock();
        var src = new TestKeyboardSource();
        await using var reader = NewReader(clock, src);
        src.Enqueue(Key('\b', ConsoleKey.Backspace));

        var key = await reader.ReadAsync(default);

        Assert.Equal(TranscribeKeyKind.Backspace, key.Kind);
    }

    [Fact]
    public async Task PrintableChar_ReturnsChar()
    {
        var clock = new TestClock();
        var src = new TestKeyboardSource();
        await using var reader = NewReader(clock, src);
        src.Enqueue(Key('/', ConsoleKey.Oem2));

        var key = await reader.ReadAsync(default);

        Assert.Equal(TranscribeKeyKind.Char, key.Kind);
        Assert.Equal('/', key.KeyChar);
    }

    [Fact]
    public async Task SourceThrowsInvalidOperation_ReturnsEof()
    {
        var clock = new TestClock();
        var src = new TestKeyboardSource { ThrowOnRead = true };
        await using var reader = NewReader(clock, src);
        src.Enqueue(Key(' ', ConsoleKey.Spacebar));

        var key = await reader.ReadAsync(default);

        Assert.Equal(TranscribeKeyKind.Eof, key.Kind);
    }

    [Fact]
    public async Task Cancellation_PropagatesOperationCanceled()
    {
        var clock = new TestClock();
        var src = new TestKeyboardSource();
        await using var reader = NewReader(clock, src);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => reader.ReadAsync(cts.Token));
    }

    [Fact]
    public async Task TwoSpacesAboveAutorepeatThreshold_DoNotConfirmAutorepeat()
    {
        var clock = new TestClock();
        var src = new TestKeyboardSource();
        // Tight silence-without-confirmed so we can prove the long
        // window is still in force after the (non-autorepeat) second
        // Space: if autorepeat were incorrectly confirmed, the snappy
        // 50 ms window would fire and the test would observe SpaceUp
        // before advancing past 400 ms.
        await using var reader = NewReader(
            clock, src,
            silenceWithoutConfirmedMs: 400,
            silenceWithConfirmedMs: 50,
            autorepeatIntervalThresholdMs: 100);
        src.Enqueue(Key(' ', ConsoleKey.Spacebar));
        src.Enqueue(Key(' ', ConsoleKey.Spacebar));

        var first = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.SpaceDown, first.Kind);

        // Advance past the autorepeat-interval threshold so the second
        // Space looks like a manual re-tap, not autorepeat.
        clock.Advance(TimeSpan.FromMilliseconds(150));
        var second = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.SpaceDown, second.Kind);

        // The unconfirmed (long) window is in force. Advancing only
        // 200 ms must NOT trip SpaceUp; advancing the rest to 400+ ms
        // does.
        src.OnPollEmpty = () => clock.Advance(TimeSpan.FromMilliseconds(50));
        var up = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.SpaceUp, up.Kind);
    }

    [Fact]
    public async Task CancelWhileIdle_ReturnsCancelDirectly()
    {
        var clock = new TestClock();
        var src = new TestKeyboardSource();
        await using var reader = NewReader(clock, src);
        src.Enqueue(new ConsoleKeyInfo(
            keyChar: (char)0x03,
            key: ConsoleKey.C,
            shift: false, alt: false, control: true));

        var key = await reader.ReadAsync(default);

        Assert.Equal(TranscribeKeyKind.Cancel, key.Kind);
    }

    [Fact]
    public async Task KeyAvailableThrowsInvalidOperation_ReturnsEof()
    {
        var clock = new TestClock();
        var src = new TestKeyboardSource { ThrowOnKeyAvailable = true };
        await using var reader = NewReader(clock, src);

        var key = await reader.ReadAsync(default);

        Assert.Equal(TranscribeKeyKind.Eof, key.Kind);
    }

    [Fact]
    public async Task SilenceExactlyAtThreshold_EmitsSpaceUp()
    {
        var clock = new TestClock();
        var src = new TestKeyboardSource();
        await using var reader = NewReader(
            clock, src,
            silenceWithoutConfirmedMs: 100,
            silenceWithConfirmedMs: 50);
        src.Enqueue(Key(' ', ConsoleKey.Spacebar));

        var down = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.SpaceDown, down.Kind);

        // Advance exactly to the threshold — the implementation uses
        // `silenceMs >= threshold`, so this must trip SpaceUp on the
        // first poll iteration.
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var up = await reader.ReadAsync(default);
        Assert.Equal(TranscribeKeyKind.SpaceUp, up.Kind);
    }

    private static AutorepeatKeyEventReader NewReader(
        TestClock clock,
        TestKeyboardSource src,
        int silenceWithoutConfirmedMs = 1200,
        int silenceWithConfirmedMs = 250,
        int autorepeatIntervalThresholdMs = 400)
    {
        return new AutorepeatKeyEventReader(
            src,
            () => clock.UtcNow,
            pollIntervalMs: 0,
            silenceWithoutConfirmedMs: silenceWithoutConfirmedMs,
            silenceWithConfirmedMs: silenceWithConfirmedMs,
            autorepeatIntervalThresholdMs: autorepeatIntervalThresholdMs);
    }

    private static ConsoleKeyInfo Key(char ch, ConsoleKey key) =>
        new(ch, key, shift: false, alt: false, control: false);

    private sealed class TestClock
    {
        public DateTime UtcNow { get; private set; } =
            new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public void Advance(TimeSpan amount) => UtcNow = UtcNow.Add(amount);
    }

    private sealed class TestKeyboardSource : IRawConsoleKeySource
    {
        private readonly Queue<ConsoleKeyInfo> _queue = new();
        public Action? OnPollEmpty { get; set; }
        public bool ThrowOnRead { get; set; }
        public bool ThrowOnKeyAvailable { get; set; }

        public bool KeyAvailable
        {
            get
            {
                if (ThrowOnKeyAvailable)
                {
                    throw new InvalidOperationException("stdin redirected");
                }
                if (_queue.Count > 0)
                {
                    return true;
                }
                OnPollEmpty?.Invoke();
                return false;
            }
        }

        public ConsoleKeyInfo Read()
        {
            if (ThrowOnRead)
            {
                throw new InvalidOperationException("stdin closed");
            }
            return _queue.Dequeue();
        }

        public void Enqueue(ConsoleKeyInfo info) => _queue.Enqueue(info);
    }
}
