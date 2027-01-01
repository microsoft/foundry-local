// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Transcribe.Input;

/// <summary>
/// Cross-platform fallback <see cref="IKeyEventReader"/> built on
/// <see cref="System.Console.ReadKey(bool)"/>. <see cref="SupportsKeyUp"/> is
/// always <see langword="false"/> — the standard console API never reports
/// key-up — so the recording controller advertises the typed
/// <c>/record</c> + <c>/stop</c> fallback instead of Space-hold.
/// </summary>
internal sealed class ConsoleReadKeyEventReader : IKeyEventReader
{
    public bool SupportsKeyUp => false;

    public Task<TranscribeKey> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Console.ReadKey is not interruptible. Cancel the wait so an idle
        // session can exit even while the background read is still pending.
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConsoleKeyInfo info;
            try
            {
                info = Console.ReadKey(intercept: true);
            }
            catch (InvalidOperationException)
            {
                return TranscribeKey.Eof;
            }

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
                _ => default,
            };
        }, cancellationToken).WaitAsync(cancellationToken);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
