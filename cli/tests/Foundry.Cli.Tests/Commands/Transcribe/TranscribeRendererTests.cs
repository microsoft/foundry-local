// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat.Input;
using Foundry.Cli.Commands.Transcribe;
using Foundry.Core.Sdk.Dtos;
using Spectre.Console;
using Spectre.Console.Rendering;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Transcribe;

[Trait("Category", "Unit")]
public class TranscribeRendererTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void EndInput_FinishesPromptOrRecordingOnce(bool stayOnLine, bool recording)
    {
        var console = new TestConsole();
        var renderer = new SpectreTranscribeRenderer(console, debounceMs: 0, stayOnLineAfterStop: stayOnLine);
        renderer.RenderPromptBar(spaceHoldSupported: true);
        if (recording)
        {
            renderer.OnRecordingStarted();
            renderer.RenderTranscriptEvent("partial transcript", isFinal: false);
        }

        renderer.EndInput();
        var output = console.Output;
        renderer.EndInput();

        Assert.EndsWith("\n", output);
        Assert.Equal(output, console.Output);
    }

    [Fact]
    public void EndInput_SubmittedPrompt_DoesNotAddBlankLine()
    {
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.RenderTypedChar('x');
        renderer.OnInputSubmitted();
        var output = console.Output;

        renderer.EndInput();

        Assert.Equal(output, console.Output);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t")]
    public void LegacyEvents_BlankAggregate_PreservesFinalizedText(string aggregateText)
    {
        AssertRenderedEvents(
            (new() { Text = "spoken words", IsFinal = true }, "spoken words"),
            (new() { Text = aggregateText, IsFinal = true, IsAggregate = true }, "spoken words"));
    }

    [Fact]
    public void LegacyEvents_IdenticalSpeechAtDifferentOffsets_PreservesBothSegments()
    {
        AssertRenderedEvents(
            (new() { Text = "yes ", IsFinal = true, OffsetSeconds = 0 }, "yes "),
            (new() { Text = "yes ", IsFinal = true, OffsetSeconds = 0.5 }, "yes yes "));
    }

    [Fact]
    public void LegacyEvents_NonconsecutiveTimedDuplicate_DoesNotRepeatText()
    {
        AssertRenderedEvents(
            (new() { Text = "hello ", IsFinal = true, OffsetSeconds = 0 }, "hello "),
            (new() { Text = "world", IsFinal = true, OffsetSeconds = 0.5 }, "hello world"),
            (new() { Text = "hello ", IsFinal = true, OffsetSeconds = 0 }, "hello world"));
    }

    [Fact]
    public void LegacyEvents_DurationOnlyFinals_PreserveRepeatedSpeech()
    {
        AssertRenderedEvents(
            (new() { Text = "yes ", IsFinal = true, DurationSeconds = 0.5 }, "yes "),
            (new() { Text = "ye", IsFinal = false }, "yes ye"),
            (new() { Text = "yes ", IsFinal = true, DurationSeconds = 0.5 }, "yes yes "));
    }

    [Fact]
    public void LegacyEvents_RevisedPartialAndAggregate_ReplaceHypotheses()
    {
        AssertRenderedEvents(
            (new() { Text = "Hi", IsFinal = false }, "Hi"),
            (new() { Text = "Hello", IsFinal = false }, "Hello"),
            (new() { Text = "Hello ", IsFinal = true, OffsetSeconds = 0 }, "Hello "),
            (new() { Text = "world", IsFinal = true, OffsetSeconds = 0.5 }, "Hello world"),
            (new() { Text = "corrected transcript", IsFinal = true, IsAggregate = true }, "corrected transcript"));
    }

    [Fact]
    public void CollectingRenderer_StringEvents_PreserveDeltaAndCumulativeCompatibility()
    {
        var (inner, _) = NewRenderer();
        var renderer = new CollectingTranscribeRenderer(inner);
        renderer.OnRecordingStarted();
        renderer.RenderTranscriptEvent("hello", isFinal: false);
        renderer.RenderTranscriptEvent(" world", isFinal: false);
        Assert.Equal("hello world", renderer.Transcript);
        renderer.RenderTranscriptEvent("hello world", isFinal: true);
        renderer.RenderTranscriptEvent("hello world again", isFinal: true);
        renderer.OnRecordingStopped();
        Assert.Equal("hello world again", renderer.Transcript);
        Assert.Equal("hello world again", inner.LastFinalTranscript);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RenderTranscriptEvent_UnchangedFinals_DoNotAllocateOrRepaint(bool initialIsFinal)
    {
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();
        renderer.RenderTranscriptEvent(new TranscriptionEvent
        {
            Text = "hello world",
            SegmentId = "segment:1",
            Sequence = 1,
            IsFinal = initialIsFinal,
        });
        var output = console.Output;
        var duplicate = new TranscriptionEvent
        {
            Text = "hello world",
            SegmentId = "segment:1",
            Sequence = 1,
            IsFinal = true,
        };

        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var repeat = 0; repeat < 64; repeat++)
        {
            renderer.RenderTranscriptEvent(duplicate);
        }
        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        Assert.Equal(0L, allocatedBytes);
        Assert.Equal(output, console.Output);
        renderer.OnRecordingStopped();
        Assert.Equal("hello world", renderer.LastFinalTranscript);
    }

    [Fact]
    public void RenderTranscriptEvent_UnchangedTextAfterIndicator_RestoresTranscript()
    {
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();
        var transcript = new TranscriptionEvent { Text = "hello world", SegmentId = "segment:1", Sequence = 1 };
        renderer.RenderTranscriptEvent(transcript);
        renderer.StartIndicator(TranscribeIndicator.Transcribing);
        var beforeRestore = console.Output.Length;

        renderer.RenderTranscriptEvent(transcript);

        Assert.Contains("hello world", console.Output[beforeRestore..]);
        renderer.OnRecordingStopped();
        Assert.Equal("hello world", renderer.LastFinalTranscript);
    }

    private static void AssertRenderedEvents(params (TranscriptionEvent Event, string Expected)[] updates)
    {
        var (inner, console) = NewRenderer();
        var renderer = new CollectingTranscribeRenderer(inner);
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();
        foreach (var (transcriptionEvent, expected) in updates)
        {
            var previousOutputLength = console.Output.Length;
            var previousTranscript = renderer.Transcript;
            renderer.RenderTranscriptEvent(transcriptionEvent);
            Assert.Equal(expected, renderer.Transcript);
            if (expected != previousTranscript)
            {
                Assert.Contains(expected, console.Output[previousOutputLength..]);
            }
            else
            {
                Assert.Equal(previousOutputLength, console.Output.Length);
            }
        }
        renderer.OnRecordingStopped();
        Assert.Equal(updates[^1].Expected.Trim(), inner.LastFinalTranscript);
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();
        Assert.Equal(string.Empty, renderer.Transcript);
        renderer.RenderTranscriptEvent(new TranscriptionEvent { Text = "new recording", IsFinal = true });
        renderer.OnRecordingStopped();
        Assert.Equal("new recording", renderer.Transcript);
        Assert.Equal("new recording", inner.LastFinalTranscript);
        renderer.Clear();
        Assert.Equal(string.Empty, renderer.Transcript);
        Assert.Null(inner.LastFinalTranscript);
    }

    [Fact]
    public void PlaceholderFor_PicksSpaceHoldOrFallback()
    {
        Assert.Equal(TranscribeInputUx.SpaceHoldPlaceholder,
            TranscribeInputUx.PlaceholderFor(true));
        Assert.Equal(TranscribeInputUx.SlashFallbackPlaceholder,
            TranscribeInputUx.PlaceholderFor(false));
    }

    [Fact]
    public void RenderPromptBar_PaintsRuleChevronAndSpaceHoldPlaceholder()
    {
        var (renderer, console) = NewRenderer();

        renderer.RenderPromptBar(spaceHoldSupported: true);

        var output = console.Output;
        Assert.Contains(ChatInputUx.PromptGlyph, output);
        Assert.Contains(TranscribeInputUx.SpaceHoldPlaceholder, output);
        // No "Recording..." line should be emitted by the prompt bar.
        Assert.DoesNotContain("Recording", output);
    }

    [Fact]
    public void RenderPromptBar_FallbackPath_ShowsSlashPlaceholder()
    {
        var (renderer, console) = NewRenderer();

        renderer.RenderPromptBar(spaceHoldSupported: false);

        Assert.Contains(TranscribeInputUx.SlashFallbackPlaceholder, console.Output);
        Assert.DoesNotContain(TranscribeInputUx.SpaceHoldPlaceholder, console.Output);
    }

    [Fact]
    public void OnRecordingStarted_ErasesPlaceholderBeforeDeltas()
    {
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        var beforeStart = console.Output.Length;

        renderer.OnRecordingStarted();
        renderer.RenderTranscriptEvent("hello", isFinal: false);

        // The placeholder bytes were emitted into the buffer first; once
        // recording starts, the renderer overwrites them with spaces and
        // walks the cursor back. The TestConsole faithfully captures the
        // overwrite (a run of spaces equal to the placeholder length).
        var newBytes = console.Output[beforeStart..];
        Assert.Contains(new string(' ', TranscribeInputUx.SpaceHoldPlaceholder.Length), newBytes);
        Assert.Contains("hello", console.Output);
    }

    [Fact]
    public void RenderTranscriptEvent_ReplacesPreviousText_NotConcatenates()
    {
        // Cumulative-final streaming models (nemotron) emit the entire
        // transcript so far on every event. The renderer must REPLACE
        // the visible text, not append — appending would produce
        // "hellohello worldhello world this is great".
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.RenderTranscriptEvent("hello", isFinal: false);
        renderer.RenderTranscriptEvent("hello world", isFinal: false);
        renderer.RenderTranscriptEvent("hello world this is great", isFinal: false);

        var output = console.Output;
        Assert.Contains("hello world this is great", output);
        Assert.DoesNotContain("hellohello", output);
        Assert.DoesNotContain("worldhello", output);
    }

    [Fact]
    public void RenderTranscriptEvent_AppendsIncrementalInterimDeltas()
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Width = 120;
        var renderer = new SpectreTranscribeRenderer(
            console,
            debounceMs: 0,
            promoteTranscriptOnStop: true,
            appendInterimDeltas: true);
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.RenderTranscriptEvent("hello", isFinal: false);
        renderer.RenderTranscriptEvent(" world", isFinal: false);
        renderer.RenderTranscriptEvent(" again", isFinal: false);

        var output = console.Output;
        Assert.Contains("hello world again", output);
        Assert.DoesNotContain(" world againhello", output);
    }

    [Fact]
    public void OnRecordingStopped_AdvancesToNewLine()
    {
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();
        renderer.RenderTranscriptEvent("hello", isFinal: false);
        var beforeStop = console.Output;

        renderer.OnRecordingStopped();

        // After stop, output grew by at least one newline so the next
        // prompt bar lands on a fresh line.
        Assert.True(console.Output.Length > beforeStop.Length);
        Assert.Contains("\n", console.Output);
    }

    /// <summary>
    /// Regression: long utterances that exceed the terminal width must
    /// not duplicate transcript text. The previous implementation tried
    /// to erase-in-place across wrapped rows, which left the wrapped
    /// tail behind and printed the next cumulative snapshot from
    /// scratch, producing duplication on screen.
    /// </summary>
    [Fact]
    public void RenderTranscriptEvent_LongUtterance_DoesNotDuplicateTextWhenItWraps()
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = true;
        // Narrow row so a modest sentence wraps within a few updates.
        console.Profile.Width = 40;
        var renderer = new SpectreTranscribeRenderer(
            console,
            debounceMs: 0,
            promoteTranscriptOnStop: true,
            appendInterimDeltas: true);
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        // Cumulative snapshots — each event extends the previous one,
        // mirroring how live-ASR sessions stream text.
        var phrases = new[]
        {
            "the quick brown fox",
            "the quick brown fox jumps over",
            "the quick brown fox jumps over the lazy dog while",
            "the quick brown fox jumps over the lazy dog while it sleeps soundly",
        };
        foreach (var p in phrases)
        {
            renderer.RenderTranscriptEvent(p, isFinal: false);
        }

        renderer.OnRecordingStopped();

        var output = console.Output;
        // The full final phrase appears verbatim.
        Assert.Contains(phrases[^1], output);
        // No duplicated phrase fragment — the bug manifested as the
        // final text being written twice (once on the wrapped tail,
        // once on the fresh repaint).
        var firstFour = "the quick brown fox jumps over the lazy dog";
        var occurrences = CountOccurrencesOf(output, firstFour);
        // The dim-grey paint plus the default-colour promotion on stop
        // legitimately produce up to two occurrences. More than that
        // means we're seeing duplication from the wrap bug.
        Assert.InRange(occurrences, 1, 2);
        // Wrap-aware promotion should overlay the existing dim streaming
        // layout rather than clearing and reflowing the whole paragraph.
        // The last word appears once during streaming and once during
        // default-colour promotion.
        Assert.DoesNotContain("\x1b[J", output);
        Assert.Equal(2, CountOccurrencesOf(output, "soundly"));
    }

    private static int CountOccurrencesOf(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle)) return 0;
        var count = 0;
        var i = 0;
        while ((i = haystack.IndexOf(needle, i, StringComparison.Ordinal)) >= 0)
        {
            count++;
            i += needle.Length;
        }
        return count;
    }

    [Fact]
    public void OnRecordingStopped_PreservesChevron_AndPromotesTranscriptToDefaultColor()
    {
        // Regression: a previous implementation overwrote the entire row
        // with spaces on stop, wiping BOTH the cyan chevron and the
        // dim-grey transcript text the user just dictated. The promote
        // path must overwrite ONLY the delta span (so the chevron lives)
        // and reprint the accumulated transcript with no markup colour
        // (so the terminal renders it in the default foreground).
        var (renderer, console) = NewRenderer();

        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();
        renderer.RenderTranscriptEvent("hello", isFinal: false);
        renderer.RenderTranscriptEvent("hello world", isFinal: false);
        renderer.OnRecordingStopped();

        var output = console.Output;

        // Chevron is still visible somewhere in the captured output — the
        // stop path must NOT have overwritten the column it occupies.
        Assert.Contains(ChatInputUx.PromptGlyph, output);

        // The accumulated transcript is reprinted on the recording line.
        // After the dim writes there will be: spaces (overwrite) + the
        // text in default colour. The substring "hello world" must appear
        // (the reprint), not just the dim-coloured pieces.
        Assert.Contains("hello world", output);

        // After the reprint we drop down to a fresh line so the next
        // prompt bar is visually separated.
        Assert.EndsWith("\n", output.Replace("\r", ""));
    }

    [Fact]
    public void OnRecordingStopped_WhenPromotionDisabled_KeepsTranscriptDim()
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Width = 120;
        var renderer = new SpectreTranscribeRenderer(console, debounceMs: 0, promoteTranscriptOnStop: false);

        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();
        renderer.RenderTranscriptEvent("hello world", isFinal: false);
        renderer.OnRecordingStopped();

        var output = console.Output;
        Assert.Contains(ChatInputUx.PromptGlyph, output);
        Assert.Equal(1, CountOccurrences(output, "hello world"));
        Assert.EndsWith("\n", output.Replace("\r", ""));
    }

    [Fact]
    public void VoiceMode_FinalizesDefaultThenDimsWholePromptOnEnter()
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Width = 120;
        var renderer = new SpectreTranscribeRenderer(
            console,
            debounceMs: 0,
            promoteTranscriptOnStop: true,
            appendInterimDeltas: true,
            stayOnLineAfterStop: true);

        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();
        renderer.RenderTranscriptEvent("hello", isFinal: false);
        renderer.OnRecordingStopped();
        renderer.RenderTypedChar('!');
        renderer.OnInputSubmitted();

        var output = console.Output;
        Assert.Contains(ChatInputUx.PromptGlyph, output);
        Assert.Contains("hello!", output);
        // The final submitted prompt includes both the dictated transcript and the edit.
        Assert.Contains("hello!", output);
        Assert.True(CountOccurrences(output, "hello") >= 2);
        Assert.EndsWith("\n", output.Replace("\r", ""));
    }

    [Fact]
    public void OnRecordingStopped_EmptyTurn_DoesNotWipeChevron()
    {
        // Space pressed and released without any events arriving: the
        // renderer must not pad the row with spaces (that would erase
        // the chevron); just drop down to a fresh line.
        var (renderer, console) = NewRenderer();

        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();
        renderer.OnRecordingStopped();

        Assert.Contains(ChatInputUx.PromptGlyph, console.Output);
    }

    [Fact]
    public void RenderTypedChar_ErasesPlaceholderOnFirstChar()
    {
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: false);
        var beforeType = console.Output.Length;

        renderer.RenderTypedChar('/');
        renderer.RenderTypedChar('r');

        var newBytes = console.Output[beforeType..];
        // Placeholder cleared via a space-pad of the right length.
        Assert.Contains(new string(' ', TranscribeInputUx.SlashFallbackPlaceholder.Length), newBytes);
        Assert.Contains("/", newBytes);
        Assert.Contains("r", newBytes);
    }

    [Fact]
    public void RenderBackspace_OnlyAffectsCharsThatWereTyped()
    {
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);

        // No typed chars yet — backspace is a no-op (no exception, no
        // cursor underflow).
        renderer.RenderBackspace();

        // After typing one char, backspace is allowed.
        renderer.RenderTypedChar('x');
        renderer.RenderBackspace();
        // A second backspace is also allowed (we typed one, deleted one,
        // so internal counter is zero again — must not move cursor).
        renderer.RenderBackspace();

        // Smoke test: console didn't throw and we have output.
        Assert.NotEmpty(console.Output);
    }

    [Fact]
    public void RenderTranscribedLine_PrintsExactText()
    {
        var (renderer, console) = NewRenderer();
        renderer.RenderTranscribedLine("file transcript");
        Assert.Contains("file transcript", console.Output);
    }

    [Fact]
    public void Clear_ResetsConsoleAndState()
    {
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.Clear();

        // Subsequent prompt bar must work cleanly after Clear.
        renderer.RenderPromptBar(spaceHoldSupported: true);
        Assert.Contains(TranscribeInputUx.SpaceHoldPlaceholder, console.Output);
    }

    [Fact]
    public void OnRecordingStopped_AfterCumulativeUpdates_RendersFinalTextOnce()
    {
        // Cumulative finals: each update includes everything before it.
        // After Stop, the visible buffer should contain "hello world"
        // exactly once (not concatenated across updates).
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.RenderTranscriptEvent("hello", isFinal: false);
        renderer.RenderTranscriptEvent("hello world", isFinal: false);
        renderer.OnRecordingStopped();

        var output = console.Output;
        // The dim render of "hello world" lives in the buffer once, plus a
        // final reprint in default colour after the in-place erase. So at
        // most two occurrences — never three (which would imply append).
        var occurrences = CountOccurrences(output, "hello world");
        Assert.True(occurrences >= 1 && occurrences <= 2,
            $"Expected 1 or 2 occurrences of 'hello world', got {occurrences}: <<<{output}>>>");
        Assert.DoesNotContain("hellohello", output);
    }

    [Fact]
    public async Task Renderer_IsThreadSafe_ConcurrentUpdatesAndPromptBars_DoNotThrow()
    {
        var (renderer, _) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var pump = Task.Run(() =>
        {
            var i = 0;
            while (!cts.IsCancellationRequested)
            {
                renderer.RenderTranscriptEvent("abc " + i++, isFinal: false);
            }
        });
        var loop = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                renderer.RenderTypedChar('x');
                renderer.RenderBackspace();
            }
        });

        await Task.WhenAll(pump, loop);
        // Smoke: reaching here without an exception means the lock
        // serialized the concurrent cursor manipulation safely.
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var i = 0;
        while ((i = haystack.IndexOf(needle, i, StringComparison.Ordinal)) >= 0)
        {
            count++;
            i += needle.Length;
        }
        return count;
    }

    [Fact]
    public async Task RenderTranscriptEvent_DebouncesBurstsToOnePaintPerWindow()
    {
        // With an 80 ms window and a tight burst of three updates, only
        // the FIRST update paints (renderedChars was 0 so the gate
        // doesn't block) and the next two are coalesced. After the
        // window elapses, a fourth update paints again.
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Width = 100;
        var renderer = new SpectreTranscribeRenderer(console, debounceMs: 80);

        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.RenderTranscriptEvent("a", isFinal: false);                     // paints: _renderedChars was 0
        renderer.RenderTranscriptEvent("ab", isFinal: false);                    // coalesced
        renderer.RenderTranscriptEvent("abc", isFinal: false);                   // coalesced
        var midBurst = console.Output;

        // Burst window: only "a" should be visible — "ab"/"abc" never
        // reached the console yet.
        Assert.Contains("a", midBurst);
        Assert.DoesNotContain("ab", midBurst);
        Assert.DoesNotContain("abc", midBurst);

        await Task.Delay(120); // walk past the debounce window
        renderer.RenderTranscriptEvent("abcd", isFinal: false);                  // paints
        Assert.Contains("abcd", console.Output);
    }

    [Fact]
    public void OnRecordingStopped_FlushesPendingDebouncedText()
    {
        // A debounced update arriving inside the window must still
        // appear when the user releases space — losing the final frame
        // would be a UX bug.
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Width = 100;
        var renderer = new SpectreTranscribeRenderer(console, debounceMs: 10_000);

        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.RenderTranscriptEvent("first", isFinal: false);
        renderer.RenderTranscriptEvent("first then second", isFinal: false);
        Assert.DoesNotContain("first then second", console.Output);

        renderer.OnRecordingStopped();
        Assert.Contains("first then second", console.Output);
    }

    [Fact]
    public void RenderTranscriptEvent_DebouncedNormalizedBurst_DoesNotMaterializeEverySnapshot()
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Width = 100;
        var renderer = new SpectreTranscribeRenderer(console, debounceMs: 10_000);
        var prefix = new string('x', 8192);
        var updates = Enumerable.Range(0, 64).Select(index => new TranscriptionEvent
        {
            Text = prefix + index,
            SegmentId = "segment:1",
            Sequence = 1,
            IsFinal = index == 63,
        }).ToArray();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();
        renderer.RenderTranscriptEvent(new TranscriptionEvent
        {
            Text = prefix,
            SegmentId = "segment:1",
            Sequence = 1,
        });

        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        foreach (var update in updates)
        {
            renderer.RenderTranscriptEvent(update);
        }
        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        Assert.True(allocatedBytes < 64_000, $"Debounced updates allocated {allocatedBytes} bytes.");
        renderer.OnRecordingStopped();
        Assert.Equal(updates[^1].Text, renderer.LastFinalTranscript);
        Assert.Contains("63", console.Output);
    }

    [Fact]
    public void OnRecordingStarted_HidesCursor_OnRecordingStopped_RestoresIt()
    {
        var calls = new List<bool>();
        var console = new RecordingCursorTestConsole(calls);
        var renderer = new SpectreTranscribeRenderer(console, debounceMs: 0);

        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();
        renderer.RenderTranscriptEvent("hi", isFinal: false);
        renderer.OnRecordingStopped();

        // First Show(false) on start, then Show(true) on stop. Multiple
        // OnRecordingStarted calls in a row would still only hide once
        // (idempotent) — so we look for the first false then a true.
        Assert.Contains(false, calls);
        Assert.Contains(true, calls);
        Assert.False(calls.First());
        Assert.True(calls.Last());
    }

    [Fact]
    public void StartIndicator_PaintsRecordingFrameSynchronously_InCoralPeach()
    {
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.StartIndicator(TranscribeIndicator.Recording);
        renderer.StopIndicator();

        // The first frame "{pulse[0]} Recording" must be visible
        // immediately — we rely on the sync paint inside StartIndicator
        // so callers never see a "blank slot" gap. Frame 0 is the
        // smallest pulse glyph (U+00B7 middle dot).
        Assert.Contains($"{SpectreTranscribeRenderer.PulseFrames[0]} Recording", console.Output);
        // Recording's coral-peach colour constant.
        Assert.Equal("#FFA480", SpectreTranscribeRenderer.RecordingColorHex);
    }

    [Fact]
    public void StartIndicator_TranscribingFrame_UsesPulseAndSageGreen()
    {
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.StartIndicator(TranscribeIndicator.Transcribing);
        renderer.StopIndicator();

        // Same pulsing-dot animation, different colour. No spinner.
        Assert.Contains($"{SpectreTranscribeRenderer.PulseFrames[0]} Transcribing", console.Output);
        Assert.Equal("#D3E2AF", SpectreTranscribeRenderer.TranscribingColorHex);
        // The legacy Braille spinner glyph must NOT appear — pulse only.
        Assert.DoesNotContain("⠋", console.Output);
    }

    [Fact]
    public void PulseFrames_ContainExpectedThreeSizesGrowingThenShrinking()
    {
        // Document the public contract of the pulse animation:
        // six frames forming · → • → ● → ● → • → · (grow then shrink).
        Assert.Equal(6, SpectreTranscribeRenderer.PulseFrames.Length);
        Assert.Equal("\u00B7", SpectreTranscribeRenderer.PulseFrames[0]);
        Assert.Equal("\u2022", SpectreTranscribeRenderer.PulseFrames[1]);
        Assert.Equal("\u25CF", SpectreTranscribeRenderer.PulseFrames[2]);
        Assert.Equal("\u25CF", SpectreTranscribeRenderer.PulseFrames[3]);
        Assert.Equal("\u2022", SpectreTranscribeRenderer.PulseFrames[4]);
        Assert.Equal("\u00B7", SpectreTranscribeRenderer.PulseFrames[5]);
    }

    // -----------------------------------------------------------------
    // Coherent-token tests for the streaming-ASR state model.
    //   visible = committedFinals + currentInterim
    //   final   → APPEND text to committedFinals, clear interim
    //   interim → REPLACE currentInterim
    // After OnRecordingStopped the renderer reprints the final visible
    // string in default colour and drops to a fresh line, so we assert
    // on the post-stop output for unambiguous end-state checks.
    // -----------------------------------------------------------------

    [Fact]
    public void RenderTranscriptEvent_SingleFinal_DisplaysText()
    {
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.RenderTranscriptEvent("Hello", isFinal: true);
        renderer.OnRecordingStopped();

        Assert.Contains("Hello", console.Output);
    }

    [Fact]
    public void RenderTranscriptEvent_TwoConsecutiveFinals_AppendCommittedText()
    {
        // Two final events must concatenate, not duplicate. "Hello" then
        // " world" → visible "Hello world" (NOT "Hello world Hello world",
        // NOT just " world").
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.RenderTranscriptEvent("Hello", isFinal: true);
        renderer.RenderTranscriptEvent(" world", isFinal: true);
        renderer.OnRecordingStopped();

        var output = console.Output;
        Assert.Contains("Hello world", output);
        Assert.DoesNotContain("Hello world Hello world", output);
        // " world" alone (without leading "Hello") would mean we lost
        // the first final. Use the post-stop reprint to check.
        Assert.True(
            output.IndexOf("Hello world", StringComparison.Ordinal) >= 0,
            "Expected committed text 'Hello world' in output.");
    }

    [Fact]
    public void RenderTranscriptEvent_CumulativeFinals_NoDuplication()
    {
        // Streaming nemotron-style models emit CUMULATIVE finals — each
        // event contains the entire transcript so far. The renderer must
        // detect the prefix-match and REPLACE committed (not append),
        // otherwise the text duplicates with each event.
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.RenderTranscriptEvent("Hello", isFinal: true);
        renderer.RenderTranscriptEvent("Hello world", isFinal: true);
        renderer.RenderTranscriptEvent("Hello world how are you", isFinal: true);
        renderer.OnRecordingStopped();

        var output = console.Output;
        Assert.Contains("Hello world how are you", output);
        // The killer regressions — APPEND semantics would produce these
        // duplicated prefixes:
        Assert.DoesNotContain("HelloHello", output);
        Assert.DoesNotContain("Hello worldHello", output);
        Assert.DoesNotContain("Hello worldHello world", output);
    }

    [Fact]
    public void RenderTranscriptEvent_InterimThenInterim_AppendsIncrementalDeltas()
    {
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.RenderTranscriptEvent("Hi", isFinal: false);
        renderer.RenderTranscriptEvent("Hello", isFinal: false);
        renderer.OnRecordingStopped();

        var output = console.Output;
        Assert.Contains("HiHello", output);
        Assert.DoesNotContain("Hi Hello", output);
    }

    [Fact]
    public void RenderTranscriptEvent_InterimThenFinal_PromotesInterimToCommitted()
    {
        // An interim followed by a final wipes the interim entirely and
        // commits the final text. Visible after the final = "Hello".
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.RenderTranscriptEvent("Hi", isFinal: false);
        renderer.RenderTranscriptEvent("Hello", isFinal: true);
        renderer.OnRecordingStopped();

        var output = console.Output;
        Assert.Contains("Hello", output);
        Assert.DoesNotContain("HiHello", output);
        Assert.DoesNotContain("Hi Hello", output);
    }

    [Fact]
    public void RenderTranscriptEvent_FinalThenInterim_PreservesFinalAndAppendsInterim()
    {
        // A final commits "Hello"; the next interim " wo" is appended
        // to the visible string but NOT to the committed buffer. Visible
        // after the interim = "Hello wo".
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.RenderTranscriptEvent("Hello", isFinal: true);
        renderer.RenderTranscriptEvent(" wo", isFinal: false);
        renderer.OnRecordingStopped();

        Assert.Contains("Hello wo", console.Output);
    }

    [Fact]
    public void RenderTranscriptEvent_FinalInterimFinal_CommittedOrderIsPreserved()
    {
        // "Hello" (final) → commit "Hello"
        // " wo"   (interim) → visible "Hello wo"
        // " world" (final) → wipe interim, commit " world" → visible "Hello world"
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.RenderTranscriptEvent("Hello", isFinal: true);
        renderer.RenderTranscriptEvent(" wo", isFinal: false);
        renderer.RenderTranscriptEvent(" world", isFinal: true);
        renderer.OnRecordingStopped();

        var output = console.Output;
        Assert.Contains("Hello world", output);
        // The interim must not leak through into the committed buffer.
        Assert.DoesNotContain("Hello wo world", output);
        Assert.DoesNotContain("Hello world world", output);
    }

    [Fact]
    public void OnRecordingStarted_ResetsStreamingState_SecondRecordingStartsEmpty()
    {
        // First recording commits "Hello world"; second recording should
        // not inherit any of that committed text — a fresh start clears
        // both committedFinals and currentInterim.
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);

        renderer.OnRecordingStarted();
        renderer.RenderTranscriptEvent("Hello", isFinal: true);
        renderer.RenderTranscriptEvent(" world", isFinal: true);
        renderer.OnRecordingStopped();

        renderer.RenderPromptBar(spaceHoldSupported: true);
        var beforeSecond = console.Output.Length;

        renderer.OnRecordingStarted();
        renderer.RenderTranscriptEvent("Goodbye", isFinal: true);
        renderer.OnRecordingStopped();

        var secondTurn = console.Output[beforeSecond..];
        Assert.Contains("Goodbye", secondTurn);
        // The second turn must not re-emit the prior committed text.
        Assert.DoesNotContain("Hello world", secondTurn);
        Assert.DoesNotContain("Hello worldGoodbye", secondTurn);
        Assert.DoesNotContain("Hello world Goodbye", secondTurn);
    }

    [Fact]
    public void RenderTranscriptEvent_AfterIndicator_StopsIndicatorAndPaintsTranscript()
    {
        var (renderer, console) = NewRenderer();
        renderer.RenderPromptBar(spaceHoldSupported: true);
        renderer.OnRecordingStarted();

        renderer.StartIndicator(TranscribeIndicator.Recording);
        renderer.RenderTranscriptEvent("hello world", isFinal: false);

        // The transcript replaces the indicator in the in-place slot.
        Assert.Contains("hello world", console.Output);
    }

    /// <summary>
    /// TestConsole shim that records every Show(bool) call so we can
    /// assert cursor hide/restore behaviour without involving a real TTY.
    /// </summary>
    private sealed class RecordingCursorTestConsole : IAnsiConsole
    {
        private readonly TestConsole _inner = new();
        private readonly RecordingCursor _cursor;

        public RecordingCursorTestConsole(List<bool> calls)
        {
            _inner.Profile.Capabilities.Ansi = true;
            _inner.Profile.Width = 100;
            _cursor = new RecordingCursor(_inner.Cursor, calls);
        }

        public Profile Profile => _inner.Profile;
        public IAnsiConsoleCursor Cursor => _cursor;
        public IAnsiConsoleInput Input => _inner.Input;
        public IExclusivityMode ExclusivityMode => _inner.ExclusivityMode;
        public RenderPipeline Pipeline => _inner.Pipeline;
        public void Clear(bool home) => _inner.Clear(home);
        public void Write(IRenderable renderable) => _inner.Write(renderable);

        private sealed class RecordingCursor : IAnsiConsoleCursor
        {
            private readonly IAnsiConsoleCursor _inner;
            private readonly List<bool> _calls;
            public RecordingCursor(IAnsiConsoleCursor inner, List<bool> calls)
            {
                _inner = inner;
                _calls = calls;
            }
            public void Move(CursorDirection direction, int steps) => _inner.Move(direction, steps);
            public void SetPosition(int column, int line) => _inner.SetPosition(column, line);
            public void Show(bool show)
            {
                _calls.Add(show);
                _inner.Show(show);
            }
        }
    }

    private static (SpectreTranscribeRenderer renderer, TestConsole console) NewRenderer()
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Width = 100;
        // Use the 0-debounce test ctor so every RenderTranscriptUpdate
        // reaches the console immediately. Production callers rely on
        // the default 80 ms coalescing window — see the dedicated
        // debounce tests below.
        return (new SpectreTranscribeRenderer(console, debounceMs: 0), console);
    }
}
