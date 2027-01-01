// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Transcribe.Input;

/// <summary>
/// Abstraction over the per-key console input pipeline used by the
/// transcribe REPL. Two implementations exist:
/// <list type="bullet">
///   <item><see cref="WindowsRawConsoleKeyEventReader"/> — uses
///     <c>ReadConsoleInput</c> on a real Windows console to deliver true
///     <see cref="TranscribeKeyKind.SpaceDown"/> /
///     <see cref="TranscribeKeyKind.SpaceUp"/> events so press-and-hold can
///     drive recording.</item>
///   <item><see cref="ConsoleReadKeyEventReader"/> — falls back to
///     <see cref="System.Console.ReadKey(bool)"/>. Cannot report key-up so
///     <see cref="SupportsKeyUp"/> is false and the recording controller
///     advertises the typed <c>/record</c> + <c>/stop</c> fallback instead.</item>
/// </list>
/// </summary>
internal interface IKeyEventReader : IAsyncDisposable
{
    /// <summary>
    /// True when this reader can deliver
    /// <see cref="TranscribeKeyKind.SpaceUp"/> events. Drives the control
    /// hint shown to the user and which slash commands are advertised.
    /// </summary>
    bool SupportsKeyUp { get; }

    /// <summary>
    /// Returns the next key event. The reader translates platform-specific
    /// scan codes into the small, ordered <see cref="TranscribeKey"/>
    /// enum so the controller and tests stay agnostic to the host.
    /// </summary>
    Task<TranscribeKey> ReadAsync(CancellationToken cancellationToken);
}
