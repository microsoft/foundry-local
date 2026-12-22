// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Foundry.Cli.Commands.Transcribe.Input;

/// <summary>
/// Discriminator for <see cref="TranscribeKey"/>. Distinguishes Space-down
/// from Space-up so the recording controller can implement true Space-hold
/// when the underlying terminal supports key-up events; falls back to a
/// printable <see cref="Char"/> otherwise.
/// </summary>
[SuppressMessage("Naming", "CA1720:Identifier contains type name",
    Justification = "Char names the keyboard discriminator value, not the System.Char type; renaming would churn every key-event call site for no semantic gain.")]
public enum TranscribeKeyKind
{
    /// <summary>A printable character — used to assemble typed slash commands.</summary>
    Char,

    /// <summary>Enter / Return.</summary>
    Enter,

    /// <summary>Backspace.</summary>
    Backspace,

    /// <summary>Space pressed (and not yet released). Only ever produced by
    /// readers that report key-up.</summary>
    SpaceDown,

    /// <summary>Space released. Only ever produced by readers that report
    /// key-up.</summary>
    SpaceUp,

    /// <summary>Escape — global cancel.</summary>
    Escape,

    /// <summary>Ctrl+C — global cancel / EOF.</summary>
    Cancel,

    /// <summary>Stdin closed / Ctrl+D / Ctrl+Z.</summary>
    Eof,
}

/// <summary>
/// One key event surfaced to the recording UX. <see cref="KeyChar"/> is only
/// meaningful when <see cref="Kind"/> is <see cref="TranscribeKeyKind.Char"/>.
/// </summary>
public readonly record struct TranscribeKey(TranscribeKeyKind Kind, char KeyChar = '\0')
{
    public static readonly TranscribeKey Enter = new(TranscribeKeyKind.Enter);
    public static readonly TranscribeKey Backspace = new(TranscribeKeyKind.Backspace);
    public static readonly TranscribeKey SpaceDown = new(TranscribeKeyKind.SpaceDown);
    public static readonly TranscribeKey SpaceUp = new(TranscribeKeyKind.SpaceUp);
    public static readonly TranscribeKey Escape = new(TranscribeKeyKind.Escape);
    public static readonly TranscribeKey Cancel = new(TranscribeKeyKind.Cancel);
    public static readonly TranscribeKey Eof = new(TranscribeKeyKind.Eof);

    [SuppressMessage("Naming", "CA1720:Identifier contains type name",
        Justification = "Mirrors the Char enum value; renaming would churn every call site for no semantic gain.")]
    public static TranscribeKey Char(char c) => new(TranscribeKeyKind.Char, c);
}
