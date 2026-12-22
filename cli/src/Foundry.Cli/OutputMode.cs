// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli;

/// <summary>
/// Output mode for all CLI commands. Selected via the global <c>--output</c>/<c>-o</c> flag.
/// </summary>
public enum OutputMode
{
    /// <summary>Human-readable, coloured terminal output (default).</summary>
    Text,

    /// <summary>Machine-readable JSON — no ANSI codes, stable schema.</summary>
    Json,
}
