// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Transcribe.Input;

/// <summary>
/// macOS-targeted <see cref="IKeyEventReader"/> that infers
/// <see cref="TranscribeKeyKind.SpaceUp"/> from OS-level key-autorepeat
/// silence. POSIX terminals don't deliver true key-up events, so this is
/// the only portable way to drive press-and-hold recording without
/// requiring elevated permissions (IOKit, Accessibility, event taps).
/// </summary>
/// <remarks>
/// <para>
/// The reader always emits a <see cref="TranscribeKeyKind.SpaceDown"/>
/// for every Space byte (no suppression). The recording controller is
/// idempotent on repeated <c>OnSpaceDown</c> calls, and
/// <see cref="TranscribeSession"/> needs every Space to honour typed
/// spaces inside slash-command arguments (e.g. <c>/ask refine grammar</c>).
/// </para>
/// <para>
/// <see cref="TranscribeKeyKind.SpaceUp"/> is synthesized when the
/// silence after the last Space byte exceeds an adaptive threshold:
/// <list type="bullet">
///   <item>Before autorepeat is observed: a long window
///     (<c>silenceWithoutConfirmedMs</c>) that spans the macOS "Long"
///     repeat-delay setting (~1000 ms), so a held key isn't mistaken
///     for a tap.</item>
///   <item>Once two consecutive Space bytes arrive within the
///     autorepeat-interval threshold: a much tighter window
///     (<c>silenceWithConfirmedMs</c>) so release detection is snappy.</item>
/// </list>
/// </para>
/// <para>
/// <c>Cancel</c> (Ctrl+C / Ctrl+D) and <c>Escape</c> arriving while a
/// hold is in flight bypass the <c>SpaceUp</c> step — otherwise the
/// controller would commit the in-flight recording before the cancel
/// intent is processed.
/// </para>
/// </remarks>
internal sealed class AutorepeatKeyEventReader : IKeyEventReader
{
    private const int DefaultPollIntervalMs = 10;
    private const int DefaultAutorepeatIntervalThresholdMs = 400;
    private const int DefaultSilenceWithoutConfirmedAutorepeatMs = 1200;
    private const int DefaultSilenceWithConfirmedAutorepeatMs = 250;

    private readonly IRawConsoleKeySource _source;
    private readonly Func<DateTime> _utcNow;
    private readonly int _pollIntervalMs;
    private readonly int _silenceWithoutConfirmedMs;
    private readonly int _silenceWithConfirmedMs;
    private readonly int _autorepeatIntervalThresholdMs;
    private readonly Queue<TranscribeKey> _pending = new();

    private bool _holding;
    private bool _autorepeatConfirmed;
    private DateTime _lastSpaceUtc;

    public AutorepeatKeyEventReader()
        : this(SystemConsoleKeySource.Instance, static () => DateTime.UtcNow)
    {
    }

    internal AutorepeatKeyEventReader(
        IRawConsoleKeySource source,
        Func<DateTime> utcNow,
        int pollIntervalMs = DefaultPollIntervalMs,
        int silenceWithoutConfirmedMs = DefaultSilenceWithoutConfirmedAutorepeatMs,
        int silenceWithConfirmedMs = DefaultSilenceWithConfirmedAutorepeatMs,
        int autorepeatIntervalThresholdMs = DefaultAutorepeatIntervalThresholdMs)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(utcNow);
        _source = source;
        _utcNow = utcNow;
        _pollIntervalMs = pollIntervalMs;
        _silenceWithoutConfirmedMs = silenceWithoutConfirmedMs;
        _silenceWithConfirmedMs = silenceWithConfirmedMs;
        _autorepeatIntervalThresholdMs = autorepeatIntervalThresholdMs;
    }

    public bool SupportsKeyUp => true;

    public async Task<TranscribeKey> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        while (!cancellationToken.IsCancellationRequested)
        {
            if (_pending.TryDequeue(out var queued))
            {
                return queued;
            }

            if (TryDrainSilenceTimeout(out var spaceUp))
            {
                return spaceUp;
            }

            bool available;
            try
            {
                available = _source.KeyAvailable;
            }
            catch (InvalidOperationException)
            {
                return TranscribeKey.Eof;
            }

            if (!available)
            {
                if (_pollIntervalMs > 0)
                {
                    await Task.Delay(_pollIntervalMs, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await Task.Yield();
                }
                continue;
            }

            ConsoleKeyInfo info;
            try
            {
                info = _source.Read();
            }
            catch (InvalidOperationException)
            {
                return TranscribeKey.Eof;
            }

            if (info.Key == ConsoleKey.Spacebar)
            {
                var nowUtc = _utcNow();
                if (_holding)
                {
                    var deltaMs = (nowUtc - _lastSpaceUtc).TotalMilliseconds;
                    if (deltaMs <= _autorepeatIntervalThresholdMs)
                    {
                        _autorepeatConfirmed = true;
                    }
                }
                _holding = true;
                _lastSpaceUtc = nowUtc;
                return TranscribeKey.SpaceDown;
            }

            var translated = Translate(info);
            if (translated is not { } key)
            {
                continue;
            }

            if (_holding)
            {
                // Cancel and Escape are priority intents — emitting a
                // SpaceUp first would let the controller commit (Stop)
                // the in-flight recording before the cancel ran.
                if (key.Kind == TranscribeKeyKind.Cancel ||
                    key.Kind == TranscribeKeyKind.Escape)
                {
                    ResetHold();
                    return key;
                }

                ResetHold();
                _pending.Enqueue(key);
                return TranscribeKey.SpaceUp;
            }

            return key;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return TranscribeKey.Eof;
    }

    private bool TryDrainSilenceTimeout(out TranscribeKey spaceUp)
    {
        if (!_holding)
        {
            spaceUp = default;
            return false;
        }

        var silenceMs = (_utcNow() - _lastSpaceUtc).TotalMilliseconds;
        var threshold = _autorepeatConfirmed
            ? _silenceWithConfirmedMs
            : _silenceWithoutConfirmedMs;

        if (silenceMs >= threshold)
        {
            ResetHold();
            spaceUp = TranscribeKey.SpaceUp;
            return true;
        }

        spaceUp = default;
        return false;
    }

    private void ResetHold()
    {
        _holding = false;
        _autorepeatConfirmed = false;
    }

    private static TranscribeKey? Translate(ConsoleKeyInfo info)
    {
        if ((info.Modifiers & ConsoleModifiers.Control) != 0 &&
            (info.Key == ConsoleKey.C || info.Key == ConsoleKey.D))
        {
            return TranscribeKey.Cancel;
        }

        return info.Key switch
        {
            ConsoleKey.Enter => TranscribeKey.Enter,
            ConsoleKey.Backspace => TranscribeKey.Backspace,
            ConsoleKey.Escape => TranscribeKey.Escape,
            _ when !char.IsControl(info.KeyChar) => TranscribeKey.Char(info.KeyChar),
            _ => null,
        };
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
