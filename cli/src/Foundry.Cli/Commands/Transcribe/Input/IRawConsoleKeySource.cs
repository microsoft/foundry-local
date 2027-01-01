// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Transcribe.Input;

/// <summary>
/// Test seam over <see cref="System.Console.KeyAvailable"/> +
/// <see cref="System.Console.ReadKey(bool)"/>. Exists so
/// <see cref="AutorepeatKeyEventReader"/> can be unit-tested without a
/// real terminal — production wires the default
/// <see cref="SystemConsoleKeySource"/>.
/// </summary>
internal interface IRawConsoleKeySource
{
    /// <summary>Mirror of <see cref="System.Console.KeyAvailable"/>.</summary>
    bool KeyAvailable { get; }

    /// <summary>
    /// Blocking read; only called when <see cref="KeyAvailable"/> just
    /// returned true.
    /// </summary>
    ConsoleKeyInfo Read();
}

internal sealed class SystemConsoleKeySource : IRawConsoleKeySource
{
    public static readonly SystemConsoleKeySource Instance = new();

    private SystemConsoleKeySource()
    {
    }

    public bool KeyAvailable => Console.KeyAvailable;

    public ConsoleKeyInfo Read() => Console.ReadKey(intercept: true);
}
